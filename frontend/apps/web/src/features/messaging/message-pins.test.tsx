import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { formatDateTime } from '@backroom/i18n';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Message, type MessageCursor, type MessagingApi } from './api';
import { preloadWorkspaceModules } from './preload-for-tests';
import { RealtimeContext } from './realtime-context';
import { forgetSeqs } from './seq-memory';
import { Workspace } from './workspace';

const flags = vi.hoisted(() => ({ pins: true, reply: false }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get messageReplyEnabled() {
        return flags.reply;
      },
      messageReactionsEnabled: false,
      get messagePinsEnabled() {
        return flags.pins;
      },
    },
  };
});

const ORG = 'org-1';
const OWN_ID = '00000000-0000-4000-8000-000000000001';
const OTHER_ID = '00000000-0000-4000-8000-000000000002';
const GENERAL = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const RANDOM = { id: 'c-random', name: 'random', createdAt: '2026-11-20T09:05:00Z' };

/** Odd seqs are Veli's, even ones the signed-in person's. */
const message = (seq: number, extra: Partial<Message> = {}): Message => {
  const own = seq % 2 === 0;
  const text = `message ${String(seq)}`;
  return {
    id: `m-${String(seq)}`,
    seq,
    versionSeq: seq,
    clientMessageId: `client-${String(seq)}`,
    authorAccountId: own ? OWN_ID : OTHER_ID,
    text,
    blocks: [{ type: 'paragraph', children: [{ type: 'text', text }] }],
    createdAt: '2026-11-22T10:00:00Z',
    ...extra,
  };
};

function fakeRealtime() {
  const statusListeners: ((status: ConnectionStatus, reconnected: boolean) => void)[] = [];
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
    onStatus: (listener: (status: ConnectionStatus, reconnected: boolean) => void) => {
      statusListeners.push(listener);
      return () => undefined;
    },
    status: (): ConnectionStatus => 'connected',
  };
  return {
    client: client as unknown as RealtimeClient,
    /** The connection came back after a loss. */
    reconnect: () => {
      act(() => {
        for (const listener of statusListeners) listener('connected', true);
      });
    },
    emit: <K extends RealtimeEventName>(event: K, payload: RealtimeEvents[K]) => {
      act(() => {
        for (const listener of listeners.get(event) ?? []) listener(payload as never);
      });
    },
  };
}

function fakeApi(extra: Partial<MessagingApi>, messages: Message[]) {
  const api: MessagingApi = {
    listConversations: () => Promise.resolve({ conversations: [GENERAL, RANDOM], next: null }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL, RANDOM], next: null }),
    joinConversation: vi.fn(),
    leaveConversation: vi.fn(),
    createChannel: vi.fn(),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: 'public_channel' as const,
        name: GENERAL.name,
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 2,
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
    listMessages: vi.fn(() => Promise.resolve({ messages: messages.toReversed(), next: null })),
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
    forwardMessage: vi.fn(() => Promise.resolve({ copies: [], created: true })),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    ...noSyncApi,
    listMembers: () =>
      Promise.resolve({
        members: [
          { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
          { accountId: OTHER_ID, displayName: 'Veli Yilmaz', email: null },
        ],
        next: null,
      }),
    ...extra,
  };
  return api;
}

beforeAll(async () => {
  await preloadWorkspaceModules();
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
});

afterEach(() => {
  // Unmount first: the workspace must not outlive the fakes it reads.
  cleanup();
});

beforeEach(() => {
  flags.pins = true;
  flags.reply = false;
});

function renderWorkspace(api: MessagingApi, realtime: RealtimeClient = fakeRealtime().client) {
  forgetSeqs();
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <LocaleProvider locale="en">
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

async function openLog() {
  const log = await screen.findByRole('feed', { name: 'Messages in #general' });
  await waitFor(() => {
    expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
  });
  await screen.findByRole('textbox', { name: 'Message #general' });
  fireEvent.scroll(log);
  return log;
}

const rowOf = (log: HTMLElement, text: string) =>
  within(log).getByText(text).closest<HTMLElement>('[role="article"]') as HTMLElement;

/** Puts the pointer over a row and returns queries within it (its action bar is then built). */
function hover(row: HTMLElement) {
  fireEvent.pointerEnter(row, { pointerType: 'mouse' });
  return within(row);
}

/** Lets what an event or a request started finish, so a negative check cannot pass just because it ran early. */
const settle = () =>
  act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
  });

const PIN_AT = '2026-11-25T12:00:00Z';
const pinnedBy = (by: string, at = PIN_AT) => ({ by, at });
/** Four messages the server has pins on for; message 3 is pinned by Veli. */
const withPins = (pinned: ReturnType<typeof pinnedBy> | null = pinnedBy(OTHER_ID)) => [
  message(1, { pinned: null }),
  message(2, { pinned: null }),
  message(3, { pinned }),
  message(4, { pinned: null }),
];
const CAN_PIN = { listMyPermissions: () => Promise.resolve(['messages.pin']) };
const markOf = (log: HTMLElement, text: string) => within(rowOf(log, text)).queryByText('Pinned');
const dateOf = (at: string) => formatDateTime(new Date(at), 'en');
const changed = (
  versionSeq: number,
  pinned: { by: string; at: string } | null,
  messageId = 'm-3',
): RealtimeEvents['PinChanged'] => ({
  orgId: ORG,
  conversationId: GENERAL.id,
  messageId,
  versionSeq,
  changeSeq: versionSeq,
  pinned,
  epoch: 'e1',
});
const pinButton = (log: HTMLElement, text: string, name: 'Pin' | 'Unpin') =>
  hover(rowOf(log, text)).findByRole('button', { name });

const NO_CONTRAST = { 'color-contrast': { enabled: false }, region: { enabled: false } };

describe('Pin mark', () => {
  it('Mark_WhenAMessageIsPinned_SaysWhoPinnedItAndWhen', async () => {
    renderWorkspace(fakeApi({}, withPins()));
    const log = await openLog();

    const mark = markOf(log, 'message 3');
    expect(mark).toBeInTheDocument();
    const detail = `Veli Yilmaz pinned this · ${dateOf(PIN_AT)}`;
    expect(mark?.closest('p')).toHaveAttribute('title', detail);
    expect(within(rowOf(log, 'message 3')).getByText(`· ${detail}`)).toBeInTheDocument();
    expect(markOf(log, 'message 1')).toBeNull();
  });

  it('Mark_WhenThePinnerIsNotKnown_NamesAMember', async () => {
    renderWorkspace(fakeApi({}, withPins(pinnedBy('00000000-0000-4000-8000-0000000000ff'))));
    const log = await openLog();

    expect(markOf(log, 'message 3')?.closest('p')).toHaveAttribute(
      'title',
      `Member pinned this · ${dateOf(PIN_AT)}`,
    );
  });

  it('Mark_WhenTheServerSendsNoPinned_NothingIsDrawn', async () => {
    renderWorkspace(fakeApi(CAN_PIN, [message(1), message(2), message(3), message(4)]));
    const log = await openLog();

    expect(within(log).queryByText('Pinned')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Pinned' })).toBeNull();
    await settle();
    await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'More' });
    expect(within(rowOf(log, 'message 3')).queryByRole('button', { name: 'Pin' })).toBeNull();
  });

  it('Mark_WithTheFlagOff_IsDrawnButThereIsNoButtonAndNoPanel', async () => {
    flags.pins = false;
    const listMyPermissions = vi.fn(() => Promise.resolve(['messages.pin']));
    const api = fakeApi({ listMyPermissions }, withPins());
    renderWorkspace(api);
    const log = await openLog();

    expect(markOf(log, 'message 3')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Pinned' })).toBeNull();
    await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'More' });
    expect(within(rowOf(log, 'message 3')).queryByRole('button', { name: 'Unpin' })).toBeNull();
    expect(listMyPermissions).not.toHaveBeenCalled();
  });
});

describe('Pin and unpin', () => {
  it('Pin_WithoutThePermission_IsNotOffered', async () => {
    const api = fakeApi(
      { listMyPermissions: vi.fn(() => Promise.resolve(['messages.read'])) },
      withPins(null),
    );
    renderWorkspace(api);
    const log = await openLog();

    await waitFor(() => {
      expect(api.listMyPermissions).toHaveBeenCalled();
    });
    await settle();
    await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'More' });
    expect(within(rowOf(log, 'message 3')).queryByRole('button', { name: 'Pin' })).toBeNull();
  });

  it('Pin_WhenPressed_ShowsTheMarkAtOnceAndAsksTheServer', async () => {
    let finish = () => {};
    const api = fakeApi(
      {
        ...CAN_PIN,
        pinMessage: vi.fn(
          () =>
            new Promise<void>((resolve) => {
              finish = resolve;
            }),
        ),
      },
      withPins(null),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await pinButton(log, 'message 3', 'Pin'));

    await waitFor(() => {
      expect(markOf(log, 'message 3')).toBeInTheDocument();
    });
    // The pinner is the signed-in person.
    expect(markOf(log, 'message 3')?.closest('p')?.getAttribute('title')).toMatch(
      /^Alice Example pinned this/,
    );
    expect(api.pinMessage).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3');
    // Pressed again while the request is on its way: nothing more is sent.
    fireEvent.click(await pinButton(log, 'message 3', 'Unpin'));
    finish();
    await settle();
    expect(api.pinMessage).toHaveBeenCalledTimes(1);
    expect(api.unpinMessage).not.toHaveBeenCalled();
  });

  it('Unpin_WhenPressed_RemovesTheMarkAtOnceAndAsksTheServer', async () => {
    const api = fakeApi(CAN_PIN, withPins());
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await pinButton(log, 'message 3', 'Unpin'));

    await waitFor(() => {
      expect(markOf(log, 'message 3')).toBeNull();
    });
    expect(api.unpinMessage).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3');
  });

  it('Pin_WhenTheServerRefusesTheLimit_TakesTheMarkBackAndSaysWhy', async () => {
    const api = fakeApi(
      { ...CAN_PIN, pinMessage: vi.fn(() => Promise.reject(new ApiError(409, 'messaging.pin_limit'))) },
      withPins(null),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await pinButton(log, 'message 3', 'Pin'));

    expect(
      await screen.findByText('This channel already has 100 pinned messages. Unpin one to pin another.'),
    ).toBeInTheDocument();
    expect(markOf(log, 'message 3')).toBeNull();
  });

  it('Pin_WhenTheServerSaysForbidden_TakesTheMarkBackAndSaysSo', async () => {
    const api = fakeApi(
      { ...CAN_PIN, pinMessage: vi.fn(() => Promise.reject(new ApiError(403, 'permissions.forbidden'))) },
      withPins(null),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await pinButton(log, 'message 3', 'Pin'));

    expect(await screen.findByText('You are not allowed to do this.')).toBeInTheDocument();
    expect(markOf(log, 'message 3')).toBeNull();
  });

  it('Unpin_WhenTheServerRefuses_PutsTheMarkBack', async () => {
    const api = fakeApi(
      { ...CAN_PIN, unpinMessage: vi.fn(() => Promise.reject(new ApiError(429, 'messaging.rate_limited'))) },
      withPins(),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await pinButton(log, 'message 3', 'Unpin'));

    expect(await screen.findByText(/too often/)).toBeInTheDocument();
    expect(markOf(log, 'message 3')).toBeInTheDocument();
  });
});

describe('Live pin changes', () => {
  it('PinChanged_WhenNewer_ShowsAndRemovesTheMark', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, withPins(null)), realtime.client);
    const log = await openLog();

    realtime.emit('PinChanged', changed(10, pinnedBy(OTHER_ID)));
    await waitFor(() => {
      expect(markOf(log, 'message 3')).toBeInTheDocument();
    });

    realtime.emit('PinChanged', changed(11, null));
    await waitFor(() => {
      expect(markOf(log, 'message 3')).toBeNull();
    });
  });

  it('PinChanged_WhenNotNewerThanTheCache_IsIgnored', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, withPins()), realtime.client);
    const log = await openLog();

    // Message 3 is at version 3: an unpin numbered 3 (or below) is old news.
    realtime.emit('PinChanged', changed(3, null));
    await settle();

    expect(markOf(log, 'message 3')).toBeInTheDocument();
  });
});

describe('Quotes of messages that are not loaded', () => {
  const replyTo = { messageId: 'm-old', deleted: false, authorAccountId: OTHER_ID, text: 'old original' };
  const withQuote = () => [
    message(1, { pinned: null }),
    message(2, { pinned: null, replyTo }),
    message(3, { pinned: null }),
    message(4, { pinned: null }),
  ];

  it('Quote_WithPinsOnAndRepliesOff_DoesNotGoToAnOriginalThatIsNotLoaded', async () => {
    flags.reply = false;
    renderWorkspace(fakeApi({}, withQuote()));
    const log = await openLog();

    expect(within(rowOf(log, 'message 2')).getByText('old original')).toBeInTheDocument();
    expect(within(rowOf(log, 'message 2')).queryByRole('button', { name: /old original/ })).toBeNull();
  });

  it('Quote_WithRepliesOn_StillGoesToAnOriginalThatIsNotLoaded', async () => {
    flags.reply = true;
    renderWorkspace(fakeApi({}, withQuote()));
    const log = await openLog();

    expect(within(rowOf(log, 'message 2')).getByRole('button', { name: /old original/ })).toBeInTheDocument();
  });
});

describe('Pinned panel', () => {
  const pinsOf = (...items: Message[]) =>
    vi.fn((_org: string, _conversation: string, after: string | undefined) =>
      Promise.resolve({ messages: items, next: after === undefined ? null : null }),
    );
  const openPanel = async () => {
    fireEvent.click(await screen.findByRole('button', { name: 'Pinned' }));
    return screen.findByRole('complementary', { name: 'Pinned messages' });
  };

  it('Panel_WhenOpened_ListsThePinsWithWhoAndWhenNewestFirst', async () => {
    const newer = message(3, { pinned: pinnedBy(OWN_ID, '2026-11-26T09:30:00Z') });
    const older = message(1, { pinned: pinnedBy(OTHER_ID, PIN_AT) });
    const api = fakeApi({ listPins: pinsOf(newer, older) }, withPins());
    renderWorkspace(api);
    await openLog();

    const panel = await openPanel();

    const items = await within(panel).findAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(items[0]).toHaveTextContent(`Alice Example pinned this · ${dateOf('2026-11-26T09:30:00Z')}`);
    expect(items[0]).toHaveTextContent('message 3');
    expect(items[1]).toHaveTextContent(`Veli Yilmaz pinned this · ${dateOf(PIN_AT)}`);
    expect(api.listPins).toHaveBeenCalledExactlyOnceWith(ORG, GENERAL.id, undefined, expect.anything());
  });

  it('Panel_WhenNothingIsPinned_SaysSo', async () => {
    renderWorkspace(fakeApi({ listPins: pinsOf() }, withPins(null)));
    await openLog();

    const panel = await openPanel();

    expect(await within(panel).findByText('Nothing is pinned in this channel yet.')).toBeInTheDocument();
  });

  it('Panel_WhenAPinIsPressed_GoesToTheMessageAndCloses', async () => {
    renderWorkspace(fakeApi({ listPins: pinsOf(message(3, { pinned: pinnedBy(OTHER_ID) })) }, withPins()));
    const log = await openLog();
    const panel = await openPanel();

    fireEvent.click(
      await within(panel).findByRole('button', { name: 'Go to the message from Veli Yilmaz: message 3' }),
    );

    expect(screen.queryByRole('complementary', { name: 'Pinned messages' })).toBeNull();
    await waitFor(() => {
      expect(rowOf(log, 'message 3')).toHaveFocus();
    });
  });

  it('Panel_WhenClosedFromTheKeyboard_ReturnsTheFocusToItsButton', async () => {
    renderWorkspace(fakeApi({ listPins: pinsOf() }, withPins()));
    await openLog();
    const panel = await openPanel();
    await waitFor(() => {
      expect(within(panel).getByRole('button', { name: 'Close' })).toHaveFocus();
    });

    fireEvent.keyDown(within(panel).getByRole('button', { name: 'Close' }), { key: 'Escape' });

    expect(screen.queryByRole('complementary', { name: 'Pinned messages' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Pinned' })).toHaveFocus();
  });

  it('Panel_WhenThereAreMorePages_ReadsTheNextOneNearTheEnd', async () => {
    const page = (from: number, count: number) =>
      Array.from({ length: count }, (_, index) =>
        message(1, {
          id: `p-${String(from + index)}`,
          text: `pinned ${String(from + index)}`,
          pinned: pinnedBy(OTHER_ID, `2026-11-25T12:${String(59 - from - index).padStart(2, '0')}:00Z`),
        }),
      );
    const listPins = vi.fn((_org: string, _conversation: string, after: string | undefined) =>
      Promise.resolve(
        after === undefined
          ? { messages: page(0, 20), next: 'cursor-2' }
          : { messages: page(20, 5), next: null },
      ),
    );
    renderWorkspace(fakeApi({ listPins }, withPins()));
    await openLog();
    const panel = await openPanel();
    await within(panel).findByText('pinned 0');
    expect(listPins).toHaveBeenCalledTimes(1);
    // Only the items in view are drawn.
    expect(within(panel).queryByText('pinned 19')).toBeNull();

    const scroller = panel.querySelector<HTMLElement>('.bm-pins__scroll') as HTMLElement;
    scroller.scrollTop = 20 * 112;
    fireEvent.scroll(scroller);

    await waitFor(() => {
      expect(listPins).toHaveBeenCalledTimes(2);
    });
    expect(listPins).toHaveBeenLastCalledWith(ORG, GENERAL.id, 'cursor-2', expect.anything());
  });

  it('Panel_WhenThePinsAreOffOnTheServer_SaysItIsNotAvailable', async () => {
    const listPins = vi.fn(() => Promise.reject(new ApiError(404, 'messaging.pins_unavailable')));
    renderWorkspace(fakeApi({ listPins }, withPins()));
    await openLog();
    const panel = await openPanel();

    expect(await within(panel).findByText('This is not available yet.')).toBeInTheDocument();
  });

  it('Panel_WhenAnotherPersonPinsOrUnpins_FollowsTheLiveEvent', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(
      fakeApi({ listPins: pinsOf(message(1, { pinned: pinnedBy(OTHER_ID, '2026-11-24T08:00:00Z') })) }, [
        message(1, { pinned: pinnedBy(OTHER_ID, '2026-11-24T08:00:00Z') }),
        message(2, { pinned: null }),
        message(3, { pinned: null }),
        message(4, { pinned: null }),
      ]),
      realtime.client,
    );
    await openLog();
    const panel = await openPanel();
    await within(panel).findByText('message 1');

    realtime.emit('PinChanged', changed(10, pinnedBy(OWN_ID, '2026-11-26T09:30:00Z')));

    await waitFor(() => {
      expect(within(panel).getAllByRole('listitem')).toHaveLength(2);
    });
    expect(within(panel).getAllByRole('listitem')[0]).toHaveTextContent('message 3');

    realtime.emit('PinChanged', changed(11, null, 'm-1'));
    await waitFor(() => {
      expect(within(panel).getAllByRole('listitem')).toHaveLength(1);
    });
  });

  it('PanelUnpin_WhenPressed_RemovesTheItemAtOnceAndAsksTheServer', async () => {
    // The server's list no longer holds the message once it is unpinned.
    let unpinned = false;
    const api = fakeApi(
      {
        ...CAN_PIN,
        listPins: vi.fn(() =>
          Promise.resolve({
            messages: unpinned ? [] : [message(3, { pinned: pinnedBy(OTHER_ID) })],
            next: null,
          }),
        ),
        unpinMessage: vi.fn(() => {
          unpinned = true;
          return Promise.resolve();
        }),
      },
      withPins(),
    );
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openPanel();

    fireEvent.click(await within(panel).findByRole('button', { name: /^Unpin the message from/ }));

    await waitFor(() => {
      expect(within(panel).queryAllByRole('listitem')).toHaveLength(0);
    });
    expect(api.unpinMessage).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3');
    expect(markOf(log, 'message 3')).toBeNull();
  });

  it('PanelUnpin_WhenTheServerRefuses_PutsTheItemAndTheMarkBackAndSaysWhy', async () => {
    const api = fakeApi(
      {
        ...CAN_PIN,
        listPins: pinsOf(message(3, { pinned: pinnedBy(OTHER_ID) })),
        unpinMessage: vi.fn(() => Promise.reject(new ApiError(403, 'permissions.forbidden'))),
      },
      withPins(),
    );
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openPanel();

    fireEvent.click(await within(panel).findByRole('button', { name: /^Unpin the message from/ }));

    expect(await screen.findByText('You are not allowed to do this.')).toBeInTheDocument();
    await waitFor(() => {
      expect(within(panel).getAllByRole('listitem')).toHaveLength(1);
    });
    expect(markOf(log, 'message 3')).toBeInTheDocument();
  });

  it('PanelUnpin_WithoutThePermission_HasNoButton', async () => {
    renderWorkspace(fakeApi({ listPins: pinsOf(message(3, { pinned: pinnedBy(OTHER_ID) })) }, withPins()));
    await openLog();
    const panel = await openPanel();
    await within(panel).findByText('message 3');
    await settle();

    expect(within(panel).queryByRole('button', { name: /^Unpin the message from/ })).toBeNull();
  });

  it('Panel_WhenAPinIsLive_PutsItInOrderOfItsParsedTimeNotItsText', async () => {
    const realtime = fakeRealtime();
    // As text, "…:00.25Z" sorts before "…:00Z" ('.' < 'Z'), but as a time it is after it.
    const first = message(1, { pinned: pinnedBy(OTHER_ID, '2026-11-25T12:00:00.5Z') });
    const last = message(2, { pinned: pinnedBy(OTHER_ID, '2026-11-25T12:00:00Z') });
    renderWorkspace(
      fakeApi({ listPins: pinsOf(first, last) }, [first, last, message(3, { pinned: null }), message(4)]),
      realtime.client,
    );
    await openLog();
    const panel = await openPanel();
    await within(panel).findByText('message 2');

    realtime.emit('PinChanged', changed(10, pinnedBy(OWN_ID, '2026-11-25T12:00:00.25Z')));

    await waitFor(() => {
      expect(within(panel).getAllByRole('listitem')).toHaveLength(3);
    });
    const texts = within(panel)
      .getAllByRole('listitem')
      .map((item) => /message [0-9]/.exec(item.textContent)?.[0]);
    expect(texts).toEqual(['message 1', 'message 3', 'message 2']);
  });

  it('Panel_WithALongMessage_CutsTheButtonNameAndNamesTheAuthorOnUnpin', async () => {
    const long = 'x'.repeat(300);
    renderWorkspace(
      fakeApi(
        { ...CAN_PIN, listPins: pinsOf(message(3, { text: long, pinned: pinnedBy(OTHER_ID) })) },
        withPins(),
      ),
    );
    await openLog();
    const panel = await openPanel();

    const open = await within(panel).findByRole('button', { name: /^Go to the message from Veli Yilmaz/ });
    expect(open.getAttribute('aria-label')).toBe(`Go to the message from Veli Yilmaz: ${'x'.repeat(100)}…`);
    expect(open).toHaveTextContent(long);
    expect(
      within(panel).getByRole('button', { name: 'Unpin the message from Veli Yilmaz' }),
    ).toBeInTheDocument();
  });

  it('Panel_AfterAReconnect_ReadsThePinsAgain', async () => {
    const realtime = fakeRealtime();
    const listPins = pinsOf(message(3, { pinned: pinnedBy(OTHER_ID) }));
    renderWorkspace(fakeApi({ listPins }, withPins()), realtime.client);
    await openLog();
    const panel = await openPanel();
    await within(panel).findByText('message 3');
    expect(listPins).toHaveBeenCalledTimes(1);

    realtime.reconnect();

    await waitFor(() => {
      expect(listPins).toHaveBeenCalledTimes(2);
    });
  });

  it('Panel_WhenRepliesAreOff_StillGoesToAMessageThatIsNotLoaded', async () => {
    const far = message(1, { id: 'm-far', text: 'far away', pinned: pinnedBy(OTHER_ID) });
    const listMessages = vi.fn((_org: string, _conversation: string, cursor: MessageCursor) =>
      Promise.resolve(
        cursor && 'around' in cursor
          ? { messages: [message(4), far], next: null, epoch: 'e1', newest: true }
          : { messages: withPins().toReversed(), next: null },
      ),
    );
    renderWorkspace(fakeApi({ listPins: pinsOf(far), listMessages }, withPins()));
    await openLog();
    const panel = await openPanel();

    fireEvent.click(await within(panel).findByRole('button', { name: /^Go to the message from/ }));

    await waitFor(() => {
      expect(listMessages).toHaveBeenCalledWith(ORG, GENERAL.id, { around: 'm-far' }, expect.anything());
    });
  });

  it('Panel_HasNoAccessibilityViolations', async () => {
    renderWorkspace(fakeApi({ listPins: pinsOf(message(3, { pinned: pinnedBy(OTHER_ID) })) }, withPins()));
    const log = await openLog();
    const panel = await openPanel();
    await within(panel).findByText('message 3');

    const results = await axe.run(panel, { rules: NO_CONTRAST });
    const header = await axe.run(log, { rules: NO_CONTRAST });

    expect(results.violations).toEqual([]);
    expect(header.violations).toEqual([]);
  });
});
