import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import type { LexicalEditor } from 'lexical';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Locale } from '@backroom/i18n';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Forward, type Message, type MessagingApi } from './api';
import { preloadWorkspaceModules } from './preload-for-tests';
import { RealtimeContext } from './realtime-context';
import type { Block } from './rich-text/blocks';
import { $writeBlocks } from './rich-text/lexical-blocks';
import { forgetSeqs } from './seq-memory';
import { Workspace } from './workspace';

// Forwarding (Phase 2, step 16): the action, the dialog, the copy in the list and its live updates, against a fake cell.

const flags = vi.hoisted(() => ({ forwarding: true, readState: false, threads: false, pins: false }));
/** How many times each message body was drawn, by its text (a row drawn again draws its body again). */
const drawn = vi.hoisted(() => new Map<string, number>());

vi.mock('./rich-text/message-blocks', async (importOriginal) => {
  const original = await importOriginal<typeof import('./rich-text/message-blocks')>();
  return {
    ...original,
    MessageBody: (props: Parameters<typeof original.MessageBody>[0]) => {
      drawn.set(props.text, (drawn.get(props.text) ?? 0) + 1);
      return original.MessageBody(props);
    },
  };
});

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      richTextEnabled: true,
      messageEditEnabled: true,
      dmsEnabled: true,
      get forwardingEnabled() {
        return flags.forwarding;
      },
      get readStateEnabled() {
        return flags.readState;
      },
      get threadsEnabled() {
        return flags.threads;
      },
      get messagePinsEnabled() {
        return flags.pins;
      },
    },
  };
});

const ORG = 'org-1';
const OWN_ID = '00000000-0000-4000-8000-000000000001';
const VELI_ID = '00000000-0000-4000-8000-000000000002';
const CAN_ID = '00000000-0000-4000-8000-000000000004';
const GENERAL = {
  id: 'c-general',
  name: 'general',
  createdAt: '2026-11-20T09:00:00Z',
  kind: 'public_channel' as const,
};
const RANDOM = {
  id: 'c-random',
  name: 'random',
  createdAt: '2026-11-20T09:05:00Z',
  kind: 'public_channel' as const,
};
const ANNOUNCE = {
  id: 'c-ann',
  name: 'duyurular',
  createdAt: '2026-11-20T09:06:00Z',
  kind: 'public_channel' as const,
};
const DM = {
  id: 'c-veli',
  name: '',
  createdAt: '2026-11-20T09:07:00Z',
  kind: 'dm' as const,
  participantAccountIds: [VELI_ID],
};
const ORIGINAL_ID = '11111111-1111-4111-8111-111111111111';

type WithEditor = HTMLElement & { __lexicalEditor?: LexicalEditor };

const paragraph = (text: string): Block[] => [{ type: 'paragraph', children: [{ type: 'text', text }] }];

/** Odd seqs are Veli's, even ones the signed-in person's. */
const message = (seq: number, extra: Partial<Message> = {}): Message => {
  const text = `message ${String(seq)}`;
  return {
    id: `m-${String(seq)}`,
    seq,
    versionSeq: seq,
    clientMessageId: `client-${String(seq)}`,
    authorAccountId: seq % 2 === 0 ? OWN_ID : VELI_ID,
    text,
    blocks: paragraph(text),
    createdAt: '2026-11-22T10:00:00Z',
    kind: 'text',
    ...extra,
  };
};

const LINK = { originalMessageId: ORIGINAL_ID, originalConversationId: RANDOM.id };

/** A copy: its own text is the note (empty without one), the original's content is in `forward`. */
const copy = (seq: number, forward: Partial<Forward> = {}, extra: Partial<Message> = {}): Message =>
  message(seq, {
    text: '',
    blocks: [],
    forward: {
      source: { kind: 'public_channel', name: 'random' },
      authorAccountId: VELI_ID,
      blocks: paragraph('Release is ready.'),
      text: 'Release is ready.',
      deleted: false,
      createdAt: '2026-11-21T10:15:00Z',
      ...LINK,
      ...forward,
    },
    ...extra,
  });

function fakeRealtime() {
  const listeners = new Map<RealtimeEventName, ((payload: never) => void)[]>();
  const client = {
    start: vi.fn(),
    stop: vi.fn(() => Promise.resolve()),
    subscribeOrganization: vi.fn(),
    unsubscribeOrganization: vi.fn(),
    subscribeConversation: vi.fn(),
    unsubscribeConversation: vi.fn(),
    watchPresence: vi.fn(),
    reportActivity: vi.fn(),
    typing: vi.fn(),
    on: (event: RealtimeEventName, listener: (payload: never) => void) => {
      listeners.set(event, [...(listeners.get(event) ?? []), listener]);
      return () => undefined;
    },
    onStatus: () => () => undefined,
    status: (): ConnectionStatus => 'connected',
  };
  return {
    client: client as unknown as RealtimeClient,
    emit: <K extends RealtimeEventName>(event: K, payload: RealtimeEvents[K]) => {
      act(() => {
        for (const listener of listeners.get(event) ?? []) listener(payload as never);
      });
    },
  };
}

const MEMBERS = [
  { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
  { accountId: VELI_ID, displayName: 'Veli Yilmaz', email: null },
  { accountId: CAN_ID, displayName: 'Can Ozturk', email: null },
];

/** The general channel holds `messages` (oldest first); every other conversation holds two plain ones. */
function fakeApi(
  extra: Partial<MessagingApi> = {},
  messages: Message[] = [1, 2, 3, 4].map((n) => message(n)),
  members: typeof MEMBERS = MEMBERS,
) {
  const api: MessagingApi = {
    listConversations: () =>
      Promise.resolve({
        conversations: [GENERAL, RANDOM, ANNOUNCE, DM].map((conversation) =>
          flags.readState
            ? { ...conversation, readState: { lastReadSeq: 0, version: 0, unreadCount: 0 } }
            : conversation,
        ),
        next: null,
        ...(flags.readState ? { epoch: 'e1' } : {}),
      }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL, RANDOM], next: null }),
    joinConversation: vi.fn(),
    leaveConversation: vi.fn(),
    createChannel: vi.fn(),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: conversationId === DM.id ? ('dm' as const) : ('public_channel' as const),
        name: [GENERAL, RANDOM, ANNOUNCE].find((c) => c.id === conversationId)?.name ?? null,
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 120,
        ownerAccountId: null,
        role: 'member' as const,
      }),
    updateConversation: vi.fn(),
    openDm: vi.fn(),
    convertToPrivateChannel: vi.fn(),
    archiveConversation: vi.fn(),
    unarchiveConversation: vi.fn(),
    listConversationMembers: () => Promise.resolve({ members: [], next: null }),
    addConversationMembers: vi.fn(),
    transferOwnership: vi.fn(),
    putReadState: vi.fn(),
    markAllRead: vi.fn(),
    getSeen: vi.fn(),
    listMyPermissions: () => Promise.resolve([]),
    listMessages: vi.fn((_org: string, conversationId: string) =>
      Promise.resolve({
        messages: conversationId === GENERAL.id ? messages.toReversed() : [message(2), message(1)],
        next: null,
      }),
    ),
    sendMessage: vi.fn(),
    reply: vi.fn(),
    followThread: vi.fn(),
    unfollowThread: vi.fn(),
    listFollowedThreads: vi.fn(),
    editMessage: vi.fn(),
    deleteMessage: vi.fn(() => Promise.resolve()),
    addReaction: vi.fn(() => Promise.resolve()),
    removeReaction: vi.fn(() => Promise.resolve()),
    pinMessage: vi.fn(() => Promise.resolve()),
    unpinMessage: vi.fn(() => Promise.resolve()),
    forwardMessage: vi.fn((_org: string, _id: string, request: { targets: readonly unknown[] }) =>
      Promise.resolve({
        copies: request.targets.map((_target, index) => ({
          conversationId: `c-target-${String(index)}`,
          messageId: `m-copy-${String(index)}`,
          seq: 1,
          epoch: 'e1',
        })),
        created: true,
      }),
    ),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    ...noSyncApi,
    listMembers: () => Promise.resolve({ members, next: null }),
    ...extra,
  };
  return api;
}

beforeAll(async () => {
  // jsdom has no layout: the log is 400 px tall, a row 40 px, and scrollTop can be set.
  const tops = new WeakMap<Element, number>();
  const isLog = (element: Element) =>
    element.getAttribute('role') === 'feed' || element.classList.contains('bm-pins__scroll');
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return isLog(this) ? 400 : 40;
      },
    },
    offsetWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return isLog(this) ? 400 : 0;
      },
    },
    scrollHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return isLog(this)
          ? Number.parseInt(this.querySelector<HTMLElement>('ol, ul')?.style.height ?? '0', 10)
          : 0;
      },
    },
    scrollTop: {
      configurable: true,
      get: function (this: HTMLElement) {
        return tops.get(this) ?? 0;
      },
      set: function (this: HTMLElement, value: number) {
        tops.set(this, value);
      },
    },
  });
  await preloadWorkspaceModules();
});

beforeEach(() => {
  flags.forwarding = true;
  flags.readState = false;
  flags.threads = false;
  flags.pins = false;
  drawn.clear();
});

afterEach(() => {
  forgetSeqs();
});

function renderWorkspace(
  api: MessagingApi,
  realtime: RealtimeClient = fakeRealtime().client,
  locale: Locale = 'en',
) {
  forgetSeqs();
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <MessagingApiContext.Provider value={() => api}>
            <RealtimeContext.Provider value={() => realtime}>
              <Workspace
                organization={{ id: ORG, name: 'Acme', cell: { id: 'a', url: 'https://cell.example.test' } }}
              />
            </RealtimeContext.Provider>
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
}

async function openLog(channel = 'general') {
  const log = await screen.findByRole('feed', { name: `Messages in #${channel}` });
  await waitFor(() => {
    expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
  });
  await screen.findByRole('textbox', { name: `Message #${channel}` });
  fireEvent.scroll(log);
  return log;
}

const articleOf = (element: HTMLElement) => element.closest<HTMLElement>('[role="article"]') as HTMLElement;

/** The row whose message says `text`. */
const rowOf = (log: HTMLElement, text: string) => articleOf(within(log).getAllByText(text)[0] as HTMLElement);

/** Puts the pointer over a row and returns queries within it (its action bar is then built). */
function hover(row: HTMLElement) {
  fireEvent.pointerEnter(row, { pointerType: 'mouse' });
  return within(row);
}

async function openDialog(log: HTMLElement, text = 'message 1', title = 'Forward message') {
  fireEvent.click(await hover(rowOf(log, text)).findByRole('button', { name: 'Forward' }));
  return screen.findByRole('dialog', { name: title });
}

const pick = (dialog: HTMLElement, name: string | RegExp) => {
  fireEvent.click(within(dialog).getByRole('checkbox', { name }));
};

const settle = () =>
  act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
  });

const submit = async (dialog: HTMLElement) => {
  fireEvent.click(within(dialog).getByRole('button', { name: 'Forward' }));
  await settle();
};

const NO_CONTRAST = { 'color-contrast': { enabled: false }, region: { enabled: false } };

const forwardCalls = (api: MessagingApi) => vi.mocked(api.forwardMessage).mock.calls;

describe('Forward action', () => {
  it('ForwardAction_OnAPlainMessage_IsOffered', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();

    expect(
      await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Forward' }),
    ).toBeInTheDocument();
  });

  it('ForwardAction_WhenFlagIsOff_IsNotOfferedButCopiesStillShow', async () => {
    flags.forwarding = false;
    renderWorkspace(fakeApi({}, [message(1), copy(2)]));
    const log = await openLog();

    const row = hover(rowOf(log, 'Release is ready.'));
    await row.findByRole('button', { name: 'Add reaction' });
    expect(row.queryByRole('button', { name: 'Forward' })).not.toBeInTheDocument();
    expect(within(log).getByText('Release is ready.')).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('ForwardAction_OnAPollOrAKindTheServerRefuses_IsNotOffered', async () => {
    renderWorkspace(fakeApi({}, [message(1), message(2, { kind: 'poll' })]));
    const log = await openLog();

    const row = hover(rowOf(log, 'message 2'));
    await row.findByRole('button', { name: 'Add reaction' });
    expect(row.queryByRole('button', { name: 'Forward' })).not.toBeInTheDocument();
  });

  it('ForwardAction_OnACopyWhoseOriginalIsDeleted_IsNotOffered', async () => {
    renderWorkspace(fakeApi({}, [message(1), copy(2, { deleted: true })]));
    const log = await openLog();

    const row = hover(rowOf(log, 'The forwarded message was deleted by its owner.'));
    await row.findByRole('button', { name: 'Add reaction' });
    expect(row.queryByRole('button', { name: 'Forward' })).not.toBeInTheDocument();
  });

  it('ForwardAction_OnACopy_ForwardsItAndPreviewsTheOriginal', async () => {
    renderWorkspace(fakeApi({}, [message(1), copy(2)]));
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'Release is ready.')).findByRole('button', { name: 'Forward' }));
    const dialog = await screen.findByRole('dialog', { name: 'Forward message' });

    const preview = within(dialog).getByRole('group', { name: 'Message to forward' });
    expect(within(preview).getByText('Release is ready.')).toBeInTheDocument();
  });
});

describe('Forward dialog', () => {
  it('Open_ShowsThePreviewAndPutsTheFocusOnTheSearch', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();

    const dialog = await openDialog(log, 'message 3');

    const preview = within(dialog).getByRole('group', { name: 'Message to forward' });
    expect(within(preview).getByText('message 3')).toBeInTheDocument();
    expect(
      within(dialog).getByRole('searchbox', { name: 'Search for a person, group or channel…' }),
    ).toHaveFocus();
    expect(within(dialog).getByRole('button', { name: 'Forward' })).toBeDisabled();
  });

  it('Pick_ChannelsDmsAndPeople_ListsWhereThePersonCanPostAndPeopleWithoutADm', async () => {
    renderWorkspace(fakeApi());
    const dialog = await openDialog(await openLog());

    expect(within(dialog).getByRole('checkbox', { name: /^random/ })).toBeInTheDocument();
    // The person has a DM with Veli: it is listed once, as that conversation, not again as a person.
    expect(within(dialog).getAllByRole('checkbox', { name: /Veli Yilmaz/ })).toHaveLength(1);
    expect(within(dialog).getByRole('checkbox', { name: /Can Ozturk/ })).toBeInTheDocument();
    // The person themself is not offered.
    expect(within(dialog).queryByRole('checkbox', { name: /Alice Example/ })).not.toBeInTheDocument();
  });

  it('Search_NarrowsTheListByName', async () => {
    renderWorkspace(fakeApi());
    const dialog = await openDialog(await openLog());

    fireEvent.change(within(dialog).getByRole('searchbox'), { target: { value: 'can' } });

    expect(within(dialog).getByRole('checkbox', { name: /Can Ozturk/ })).toBeInTheDocument();
    expect(within(dialog).queryByRole('checkbox', { name: /random/ })).not.toBeInTheDocument();
  });

  it('Submit_WithAChannelAndAPerson_SendsConversationIdAndAccountIdsAndSaysSo', async () => {
    const api = fakeApi();
    renderWorkspace(api);
    const dialog = await openDialog(await openLog(), 'message 3');

    pick(dialog, /^random/);
    pick(dialog, /Can Ozturk/);
    await submit(dialog);

    expect(forwardCalls(api)).toHaveLength(1);
    const [org, id, body] = forwardCalls(api)[0] ?? [];
    expect(org).toBe(ORG);
    expect(id).toBe('m-3');
    expect(body?.targets).toEqual([{ conversationId: RANDOM.id }, { accountIds: [CAN_ID] }]);
    expect(body?.note).toBeUndefined();
    expect(body?.clientRequestId).toMatch(/^[0-9a-f-]{36}$/u);
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });
    expect(screen.getByText(/Message forwarded to 2 places\./u)).toBeInTheDocument();
  });

  it('Submit_WithOneTarget_OffersToOpenIt', async () => {
    const api = fakeApi({
      forwardMessage: vi.fn(() =>
        Promise.resolve({
          copies: [{ conversationId: RANDOM.id, messageId: 'm-copy', seq: 1, epoch: 'e1' }],
          created: true,
        }),
      ),
    });
    renderWorkspace(api);
    const dialog = await openDialog(await openLog());

    pick(dialog, /^random/);
    await submit(dialog);

    await screen.findByText(/Message forwarded: random/u);
    fireEvent.click(screen.getByRole('button', { name: 'Show' }));
    await screen.findByRole('feed', { name: 'Messages in #random' });
  });

  it('Pick_BeyondTenTargets_IsRefused', async () => {
    const many = Array.from({ length: 12 }, (_, n) => ({
      accountId: `00000000-0000-4000-8000-0000000001${String(n).padStart(2, '0')}`,
      displayName: `Person ${String(n).padStart(2, '0')}`,
      email: null,
    }));
    renderWorkspace(fakeApi({}, undefined, [...MEMBERS, ...many]));
    const dialog = await openDialog(await openLog());

    for (const person of many.slice(0, 10)) pick(dialog, new RegExp(person.displayName, 'u'));

    expect(within(dialog).getByRole('checkbox', { name: /Person 10/ })).toBeDisabled();
    expect(within(dialog).getByText('You can forward to up to 10 places at a time.')).toBeInTheDocument();
  });

  it('Pick_TheSamePlaceTwice_IsOneTarget', async () => {
    const api = fakeApi();
    renderWorkspace(api);
    const dialog = await openDialog(await openLog());

    pick(dialog, /^random/);
    pick(dialog, /^random/);
    pick(dialog, /^random/);
    await submit(dialog);

    expect(forwardCalls(api)[0]?.[2].targets).toEqual([{ conversationId: RANDOM.id }]);
  });

  it('Confirmation_NamesHowManyPeopleWillSeeIt', async () => {
    renderWorkspace(fakeApi());
    const dialog = await openDialog(await openLog());

    pick(dialog, /^random/);
    pick(dialog, /Can Ozturk/);

    expect(
      await within(dialog).findByText('120 people in # random will see this message.'),
    ).toBeInTheDocument();
    expect(within(dialog).getByText('Can Ozturk will see this message.')).toBeInTheDocument();
  });

  it('Confirmation_InTurkish_FollowsTheDesignText', async () => {
    renderWorkspace(fakeApi(), undefined, 'tr');
    const log = await screen.findByRole('feed', { name: '#general kanalındaki mesajlar' });
    await waitFor(() => {
      expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
    });
    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'İlet' }));
    const dialog = await screen.findByRole('dialog', { name: 'Mesajı ilet' });

    pick(dialog, /^duyurular/);

    expect(
      await within(dialog).findByText("# duyurular'daki 120 kişi bu mesajı görecek."),
    ).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Vazgeç' })).toBeInTheDocument();
    expect(within(dialog).getByPlaceholderText('Kişi, grup veya kanal ara…')).toBeInTheDocument();
  });

  it('Search_AnnouncesHowManyPlacesMatch', async () => {
    renderWorkspace(fakeApi());
    const dialog = await openDialog(await openLog());

    fireEvent.change(within(dialog).getByRole('searchbox'), { target: { value: 'can' } });
    expect(within(dialog).getByRole('status', { name: '' })).toBeDefined();
    expect(await within(dialog).findByText('1 match')).toBeInTheDocument();

    fireEvent.change(within(dialog).getByRole('searchbox'), { target: { value: 'o' } });
    expect(await within(dialog).findByText('2 matches')).toBeInTheDocument();
  });

  it('Confirmation_ForAChannelOfOnePerson_UsesTheSingular', async () => {
    renderWorkspace(
      fakeApi({
        getConversation: (_org: string, id: string) =>
          Promise.resolve({
            id,
            kind: 'public_channel' as const,
            name: id === RANDOM.id ? 'random' : 'general',
            description: null,
            createdAt: GENERAL.createdAt,
            archivedAt: null,
            memberCount: id === RANDOM.id ? 1 : 120,
            ownerAccountId: null,
            role: 'member' as const,
          }),
      }),
    );
    const dialog = await openDialog(await openLog());

    pick(dialog, /^random/);

    expect(
      await within(dialog).findByText('1 person in # random will see this message.'),
    ).toBeInTheDocument();
  });

  it('ForwardAction_OnACopyWithoutALink_IsNotOffered', async () => {
    renderWorkspace(
      fakeApi({}, [
        message(1),
        copy(2, {
          source: { kind: 'private_channel' },
          originalMessageId: undefined,
          originalConversationId: undefined,
        }),
      ]),
    );
    const log = await openLog();

    const row = hover(rowOf(log, 'Release is ready.'));
    await row.findByRole('button', { name: 'Add reaction' });
    expect(row.queryByRole('button', { name: 'Forward' })).not.toBeInTheDocument();
  });

  it('Note_IsSentAsBlocks_AndOverTheLimitDisablesTheButton', async () => {
    const api = fakeApi();
    renderWorkspace(api);
    const dialog = await openDialog(await openLog());
    pick(dialog, /^random/);
    const field = within(dialog).getByRole<WithEditor>('textbox', { name: 'Note (optional)' });
    const editor = field.__lexicalEditor as LexicalEditor;

    act(() => {
      editor.update(
        () => {
          $writeBlocks(paragraph('x'.repeat(1001)));
        },
        { discrete: true },
      );
    });
    await waitFor(() => {
      expect(within(dialog).getByText(/1 characters over the limit/u)).toBeInTheDocument();
    });
    expect(within(dialog).getByRole('button', { name: 'Forward' })).toBeDisabled();

    act(() => {
      editor.update(
        () => {
          $writeBlocks(paragraph('Please have a look'));
        },
        { discrete: true },
      );
    });
    await waitFor(() => {
      expect(within(dialog).getByRole('button', { name: 'Forward' })).toBeEnabled();
    });
    await submit(dialog);

    expect(forwardCalls(api)[0]?.[2].note).toEqual(paragraph('Please have a look'));
  });

  it('Retry_OfTheSameSubmit_KeepsTheClientRequestId_AndAChangeGetsANewOne', async () => {
    const forwardMessage = vi
      .fn<MessagingApi['forwardMessage']>()
      .mockRejectedValueOnce(new ApiError(500, 'internal'))
      .mockRejectedValueOnce(new ApiError(500, 'internal'))
      .mockResolvedValue({ copies: [], created: true });
    const api = fakeApi({ forwardMessage });
    renderWorkspace(api);
    const dialog = await openDialog(await openLog());

    pick(dialog, /^random/);
    await submit(dialog);
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Something went wrong');
    await submit(dialog);
    pick(dialog, /Can Ozturk/);
    await submit(dialog);

    const ids = forwardMessage.mock.calls.map((call) => call[2].clientRequestId);
    expect(ids).toHaveLength(3);
    expect(ids[1]).toBe(ids[0]);
    expect(ids[2]).not.toBe(ids[0]);
  });

  async function failWith(error: ApiError, pickAlso = false) {
    const api = fakeApi({ forwardMessage: vi.fn(() => Promise.reject(error)) });
    renderWorkspace(api);
    const dialog = await openDialog(await openLog());
    pick(dialog, /^random/);
    if (pickAlso) pick(dialog, /Can Ozturk/);
    await submit(dialog);
    return dialog;
  }

  it('Error_TargetNotFound_NamesTheTargetByItsIndex', async () => {
    const dialog = await failWith(
      new ApiError(404, 'messaging.conversation_not_found', undefined, undefined, { target: 1 }),
      true,
    );

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'Can Ozturk: you cannot post there any more. Remove it and try again.',
    );
  });

  it('Error_DmInvalidWithATarget_NamesTheTargetAndTheReason', async () => {
    const dialog = await failWith(
      new ApiError(400, 'messaging.dm_invalid', undefined, 'member', { target: 0 }),
    );

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'random: One of the people you chose cannot be messaged.',
    );
  });

  it('Error_ForwardLimit_SaysHowManyMoreAreAllowed', async () => {
    const dialog = await failWith(
      new ApiError(409, 'messaging.forward_limit', undefined, undefined, { remaining: 3 }),
    );

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'This message can be forwarded 3 more times. Choose fewer places and try again.',
    );
  });

  it('Error_ForwardLimitWithNoneLeft_SaysItCannotBeForwardedAnyMore', async () => {
    const dialog = await failWith(
      new ApiError(409, 'messaging.forward_limit', undefined, undefined, { remaining: 0 }),
    );

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('cannot be forwarded any more');
  });

  it('Error_RateLimited_SaysWhenToTryAgain', async () => {
    const dialog = await failWith(new ApiError(429, 'messaging.rate_limited', 30));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Try again in');
  });

  it('Error_ForwardUnavailable_SaysSo', async () => {
    const dialog = await failWith(new ApiError(404, 'messaging.forward_unavailable'));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'Forwarding is not available right now.',
    );
  });

  it('Error_TheOriginalVanished_SaysItCannotBeForwarded', async () => {
    const dialog = await failWith(new ApiError(404, 'messaging.message_not_found'));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'This message is not available any more, so it cannot be forwarded.',
    );
  });

  it('Dialog_HasNoAccessibilityViolations', async () => {
    renderWorkspace(fakeApi());
    const dialog = await openDialog(await openLog());
    pick(dialog, /^random/);
    await within(dialog).findByText('120 people in # random will see this message.');

    const results = await axe.run(dialog, { rules: NO_CONTRAST });

    expect(results.violations.map((violation) => violation.id)).toEqual([]);
  });

  it('Close_ReturnsTheFocusToTheMessage', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();
    const dialog = await openDialog(log, 'message 3');

    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(rowOf(log, 'message 3')).toHaveFocus();
    });
  });
});

describe('Forwarded copy', () => {
  it('Copy_FromAPublicChannel_ShowsNameAuthorContentAndALink', async () => {
    renderWorkspace(
      fakeApi({}, [message(1), copy(2, {}, { text: 'Look at this', noteBlocks: paragraph('Look at this') })]),
    );
    const log = await openLog();

    const row = rowOf(log, 'Look at this');
    const box = within(row).getByRole('group', { name: /Forwarded/u });
    expect(within(box).getByText('Veli Yilmaz')).toBeInTheDocument();
    expect(within(box).getByText(/# random/u)).toBeInTheDocument();
    expect(within(box).getByText('Release is ready.')).toBeInTheDocument();
    expect(within(box).getByRole('button', { name: 'Go to original message' })).toBeInTheDocument();
    // The note comes above the box.
    expect(
      within(row).getByText('Look at this').compareDocumentPosition(box) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
  });

  it('Copy_FromAPrivateChannelWithoutALink_ShowsOnlyTheLabel', async () => {
    renderWorkspace(
      fakeApi({}, [
        message(1),
        copy(2, {
          source: { kind: 'private_channel' },
          originalMessageId: undefined,
          originalConversationId: undefined,
        }),
      ]),
    );
    const log = await openLog();

    const box = within(log).getByRole('group', { name: /Forwarded/u });
    expect(within(box).getByText(/Private channel/u)).toBeInTheDocument();
    expect(within(box).queryByText(/# random/u)).not.toBeInTheDocument();
    expect(within(box).queryByRole('button', { name: 'Go to original message' })).not.toBeInTheDocument();
  });

  it('Copy_FromADm_ShowsDirectMessageWithoutAName', async () => {
    renderWorkspace(
      fakeApi({}, [
        message(1),
        copy(2, { source: { kind: 'dm' }, originalMessageId: undefined, originalConversationId: undefined }),
      ]),
    );
    const log = await openLog();

    const box = within(log).getByRole('group', { name: /Forwarded/u });
    expect(within(box).getByText(/Direct message/u)).toBeInTheDocument();
    expect(within(box).queryByRole('button', { name: 'Go to original message' })).not.toBeInTheDocument();
  });

  it('Copy_WhoseOriginalWasDeleted_ShowsTheDeletedText', async () => {
    renderWorkspace(
      fakeApi({}, [
        message(1),
        copy(2, { deleted: true, blocks: undefined, text: undefined, authorAccountId: undefined }),
      ]),
    );
    const log = await openLog();

    expect(within(log).getByText('The forwarded message was deleted by its owner.')).toBeInTheDocument();
    expect(within(log).queryByText('Release is ready.')).not.toBeInTheDocument();
  });

  it('Copy_InTurkish_UsesTheDesignTexts', async () => {
    renderWorkspace(
      fakeApi({}, [message(1), copy(2), copy(3, { deleted: true, blocks: undefined, text: undefined })]),
      undefined,
      'tr',
    );
    const log = await screen.findByRole('feed', { name: '#general kanalındaki mesajlar' });
    await waitFor(() => {
      expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
    });

    expect(within(log).getByText('İletildi')).toBeInTheDocument();
    expect(within(log).getByRole('button', { name: 'Orijinal mesaja git' })).toBeInTheDocument();
    expect(within(log).getByText('İletilen mesaj, sahibi tarafından silindi.')).toBeInTheDocument();
  });

  it('Copy_GoToOriginal_InTheSameConversation_ScrollsToIt', async () => {
    renderWorkspace(
      fakeApi({}, [message(1, { id: ORIGINAL_ID }), copy(2, { originalConversationId: GENERAL.id })]),
    );
    const log = await openLog();

    fireEvent.click(within(log).getByRole('button', { name: 'Go to original message' }));

    await waitFor(() => {
      expect(rowOf(log, 'message 1')).toHaveClass('bm-message--flash');
    });
  });

  it('Copy_GoToOriginal_InAnotherConversation_OpensIt', async () => {
    renderWorkspace(fakeApi({}, [message(1), copy(2)]));
    const log = await openLog();

    fireEvent.click(within(log).getByRole('button', { name: 'Go to original message' }));

    await screen.findByRole('feed', { name: 'Messages in #random' });
  });

  it('Copy_OfOwnAuthor_HasNoEditButHasDelete', async () => {
    renderWorkspace(fakeApi({}, [message(1), copy(2), message(4)]));
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'Release is ready.')).findByRole('button', { name: 'More' }));
    expect(await screen.findByRole('menuitem', { name: 'Delete message' })).toBeInTheDocument();
    expect(screen.queryByRole('menuitem', { name: 'Edit message' })).not.toBeInTheDocument();
    fireEvent.keyDown(screen.getByRole('menu'), { key: 'Escape' });

    fireEvent.click(await hover(rowOf(log, 'message 4')).findByRole('button', { name: 'More' }));
    expect(await screen.findByRole('menuitem', { name: 'Edit message' })).toBeInTheDocument();
  });

  it('Copy_HasNoAccessibilityViolations', async () => {
    renderWorkspace(fakeApi({}, [message(1), copy(2), copy(3, { deleted: true })]));
    const log = await openLog();

    const results = await axe.run(log, { rules: NO_CONTRAST });

    expect(results.violations.map((violation) => violation.id)).toEqual([]);
  });
});

describe('Copies in the thread and pins panels', () => {
  const summary = { threadId: 't-1', replyCount: 1, lastReplyAt: '2026-11-22T10:30:00Z' };
  const reply = message(5, { id: 'r-5', seq: 1, text: 'the reply', blocks: paragraph('the reply') });

  it('ThreadRoot_WhichIsACopy_ShowsTheForwardedContentAndNoEditedLabel', async () => {
    flags.threads = true;
    renderWorkspace(
      fakeApi({}, [
        message(1),
        copy(
          2,
          {},
          {
            thread: summary,
            editedAt: '2026-11-22T10:20:00Z',
            text: 'Look at this',
            noteBlocks: paragraph('Look at this'),
          },
        ),
      ]),
    );
    const log = await openLog();

    fireEvent.click(await within(log).findByRole('button', { name: /1 reply/u }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });

    const root = panel.querySelector<HTMLElement>('.bm-thread__root') as HTMLElement;
    expect(within(root).getByText('Look at this')).toBeInTheDocument();
    expect(within(root).getByRole('group', { name: /Forwarded/u })).toBeInTheDocument();
    expect(within(root).getByText('Release is ready.')).toBeInTheDocument();
    expect(within(root).queryByText(/edited/iu)).not.toBeInTheDocument();
  });

  it('PinsPanel_WithCopies_ShowsTheNoteAndTheOriginalTextOrTheDeletedText', async () => {
    flags.pins = true;
    const pinned = { by: VELI_ID, at: '2026-11-22T10:40:00Z' };
    const noted = copy(2, {}, { pinned, text: 'Look at this' });
    const gone = copy(4, { deleted: true, blocks: undefined, text: undefined }, { pinned });
    renderWorkspace(
      fakeApi({ listPins: vi.fn(() => Promise.resolve({ messages: [noted, gone], next: null })) }, [
        message(1),
        noted,
        message(3, { pinned: null }),
        gone,
      ]),
    );
    await openLog();

    fireEvent.click(await screen.findByRole('button', { name: 'Pinned' }));
    const panel = await screen.findByRole('complementary', { name: 'Pinned messages' });

    await waitFor(() => {
      expect(panel.textContent).toContain('Look at this · Release is ready.');
    });
    expect(panel.textContent).toContain('The forwarded message was deleted by its owner.');
  });

  it('GoToOriginal_OfAReplyInAThread_OpensThePanelAndMarksTheReply', async () => {
    flags.threads = true;
    const root = message(1, { thread: summary });
    const link = {
      originalMessageId: 'r-5',
      originalConversationId: GENERAL.id,
      threadId: 't-1',
      rootMessageId: 'm-1',
    };
    const api = fakeApi(
      {
        listMessages: vi.fn((_org: string, conversationId: string) =>
          Promise.resolve({
            messages: conversationId === 't-1' ? [reply] : [copy(2, link), root].reverse(),
            next: null,
          }),
        ),
      },
      [],
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(within(log).getByRole('button', { name: 'Go to original message' }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });

    await waitFor(() => {
      expect(within(panel).getByText('the reply').closest('[role="article"]')).toHaveClass(
        'bm-message--flash',
      );
    });
  });
});

describe('Rows', () => {
  it('Rows_WhenAMessageArrivesAndTheListChanges_AreNotDrawnAgain', async () => {
    flags.readState = true;
    const realtime = fakeRealtime();
    const api = fakeApi({
      putReadState: vi.fn(() => Promise.resolve({ lastReadSeq: 0, version: 0, epoch: 'e1' })),
    });
    renderWorkspace(api, realtime.client);
    const log = await openLog();
    await settle();
    const post = async (seq: number) => {
      realtime.emit('MessagePosted.v2', {
        orgId: ORG,
        conversationId: GENERAL.id,
        changeSeq: seq,
        epoch: 'e1',
        message: {
          id: `m-${String(seq)}`,
          seq,
          clientMessageId: `client-${String(seq)}`,
          authorAccountId: VELI_ID,
          text: `new ${String(seq)}`,
          blocks: paragraph(`new ${String(seq)}`),
          createdAt: '2026-11-22T10:05:00Z',
          kind: 'text',
        },
      });
      await within(log).findByText(`new ${String(seq)}`);
      await settle();
    };
    // The first arrival settles what the list keeps (the row keys).
    await post(9);
    const before = drawn.get('message 3');
    expect(before).toBeGreaterThan(0);

    await post(10);

    // One draw per arrival comes from the row object itself (it is new once the list changes); a changed list or view
    // that rewrote `forwarding` drew every row a second time.
    expect(drawn.get('message 3')).toBeLessThanOrEqual((before ?? 0) + 1);
  });
});

describe('Forwarded copy, live', () => {
  const posted = (forward: Forward, seq = 9): RealtimeEvents['MessagePosted.v2'] => ({
    orgId: ORG,
    conversationId: GENERAL.id,
    changeSeq: seq,
    epoch: 'e1',
    message: {
      id: `m-${String(seq)}`,
      seq,
      clientMessageId: `client-${String(seq)}`,
      authorAccountId: VELI_ID,
      text: '',
      blocks: [],
      createdAt: '2026-11-22T10:05:00Z',
      kind: 'text',
      forward,
    },
  });
  const aroundCalls = (api: MessagingApi) =>
    vi.mocked(api.listMessages).mock.calls.filter((call) => call[2] && 'around' in call[2]);

  it('Posted_FromAPrivateSource_ReadsTheMessageOnceForItsLink', async () => {
    const realtime = fakeRealtime();
    const withLink = copy(9, { source: { kind: 'private_channel' } }, { id: 'm-9' });
    const api = fakeApi({
      listMessages: vi.fn((_org: string, _conversationId: string, cursor: unknown) =>
        Promise.resolve(
          cursor && typeof cursor === 'object' && 'around' in cursor
            ? { messages: [withLink], next: null, epoch: 'e1', newest: true }
            : { messages: [message(2), message(1)], next: null },
        ),
      ),
    });
    renderWorkspace(api, realtime.client);
    const log = await openLog();

    const event = posted({
      source: { kind: 'private_channel' },
      authorAccountId: VELI_ID,
      blocks: paragraph('Release is ready.'),
      text: 'Release is ready.',
      deleted: false,
      createdAt: '2026-11-21T10:15:00Z',
    });
    realtime.emit('MessagePosted.v2', event);
    realtime.emit('MessagePosted.v2', event);

    expect(await within(log).findByRole('button', { name: 'Go to original message' })).toBeInTheDocument();
    await settle();
    expect(aroundCalls(api)).toHaveLength(1);
  });

  it('Posted_FromAPublicSourceWithALink_NeedsNoRead', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi();
    renderWorkspace(api, realtime.client);
    const log = await openLog();

    realtime.emit(
      'MessagePosted.v2',
      posted({
        ...LINK,
        source: { kind: 'public_channel', name: 'random' },
        authorAccountId: VELI_ID,
        blocks: paragraph('Release is ready.'),
        text: 'Release is ready.',
        deleted: false,
        createdAt: '2026-11-21T10:15:00Z',
      }),
    );

    expect(await within(log).findByRole('button', { name: 'Go to original message' })).toBeInTheDocument();
    await settle();
    expect(aroundCalls(api)).toHaveLength(0);
  });

  it('Edited_OriginalChanged_UpdatesTheCopyAndKeepsItsLink', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(
      fakeApi({}, [message(1), copy(2, { source: { kind: 'private_channel' } })]),
      realtime.client,
    );
    const log = await openLog();
    await within(log).findByText('Release is ready.');

    realtime.emit('MessageEdited', {
      orgId: ORG,
      conversationId: GENERAL.id,
      messageId: 'm-2',
      versionSeq: 20,
      changeSeq: 20,
      blocks: [],
      text: '',
      editedAt: '2026-11-22T11:00:00Z',
      epoch: 'e1',
      forward: {
        source: { kind: 'private_channel' },
        authorAccountId: VELI_ID,
        blocks: paragraph('Release moved to Friday.'),
        text: 'Release moved to Friday.',
        deleted: false,
        createdAt: '2026-11-21T10:15:00Z',
      },
    });

    expect(await within(log).findByText('Release moved to Friday.')).toBeInTheDocument();
    expect(within(log).getByRole('button', { name: 'Go to original message' })).toBeInTheDocument();
    expect(within(log).queryByText(/edited/iu)).not.toBeInTheDocument();
  });

  it('Edited_OriginalDeleted_ShowsTheDeletedTextAndDropsTheLink', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, [message(1), copy(2)]), realtime.client);
    const log = await openLog();
    await within(log).findByText('Release is ready.');

    realtime.emit('MessageEdited', {
      orgId: ORG,
      conversationId: GENERAL.id,
      messageId: 'm-2',
      versionSeq: 20,
      changeSeq: 20,
      blocks: [],
      text: '',
      editedAt: '2026-11-22T11:00:00Z',
      epoch: 'e1',
      forward: { source: { kind: 'public_channel', name: 'random' }, deleted: true },
    });

    expect(
      await within(log).findByText('The forwarded message was deleted by its owner.'),
    ).toBeInTheDocument();
    expect(within(log).queryByRole('button', { name: 'Go to original message' })).not.toBeInTheDocument();
  });
});
