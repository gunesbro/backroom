import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Message, type MessagingApi } from './api';
import { RealtimeContext } from './realtime-context';
import { forgetSeqs } from './seq-memory';
import { Workspace } from './workspace';

const flags = vi.hoisted(() => ({ reactions: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      messageReplyEnabled: false,
      get messageReactionsEnabled() {
        return flags.reactions;
      },
    },
  };
});

const UP = '\u{1F44D}';
const PARTY = '\u{1F389}';
/** A skin tone family: longer than the 32 bytes a reaction may have. */
const LONG = '\u{1F468}\u{1F3FB}‍\u{1F469}\u{1F3FB}‍\u{1F467}\u{1F3FB}‍\u{1F466}\u{1F3FB}';

vi.mock('@/features/emoji', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/emoji')>();
  // The real picker loads its data and panel as chunks; this one offers two emoji and one that is too long.
  const EmojiPicker = ({
    onPick,
    accept,
  }: {
    onPick: (emoji: string) => void;
    accept?: (emoji: string) => boolean;
  }) => (
    <div>
      {[UP, PARTY, LONG]
        .filter((emoji) => accept?.(emoji) ?? true)
        .map((emoji) => (
          <button
            key={emoji}
            type="button"
            onClick={() => {
              onPick(emoji);
            }}
          >
            {`pick ${emoji}`}
          </button>
        ))}
    </div>
  );
  return { ...original, EmojiPicker };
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

beforeAll(() => {
  // jsdom has no layout: the log is 400 px tall, a row 40 px, and scrollTop can be set.
  const tops = new WeakMap<Element, number>();
  const isLog = (element: Element) => element.getAttribute('role') === 'feed';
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
        return isLog(this) ? Number.parseInt(this.querySelector('ol')?.style.height ?? '0', 10) : 0;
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

beforeEach(() => {
  flags.reactions = true;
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

const reaction = (emoji: string, count: number, reactedByMe = false, sample: string[] = [OTHER_ID]) => ({
  emoji,
  count,
  reactedByMe,
  sample,
});
/** Four messages; message 3 carries `entries`, message 4 none. */
const withReactions = (...entries: ReturnType<typeof reaction>[]) => [
  message(1, { reactions: [] }),
  message(2, { reactions: [] }),
  message(3, { reactions: entries }),
  message(4, { reactions: [] }),
];
const chips = (log: HTMLElement, text: string) => within(rowOf(log, text));
/** A matcher for the chip's name: the emoji and the count, then the first reactors' names after a colon, if any. */
const chipName = (emoji: string, count: number) => (name: string) => {
  const start = `Reaction ${emoji}, ${String(count)}`;
  return name === start || name.startsWith(`${start}:`);
};
const changed = (
  versionSeq: number,
  reactions: { emoji: string; count: number; sample: string[] }[],
): RealtimeEvents['ReactionsChanged'] => ({
  orgId: ORG,
  conversationId: GENERAL.id,
  messageId: 'm-3',
  versionSeq,
  changeSeq: versionSeq,
  reactions,
  epoch: 'e1',
});

const NO_CONTRAST = { 'color-contrast': { enabled: false }, region: { enabled: false } };

describe('Chips', () => {
  it('Chip_ShowsTheCountThePressedStateAndTheNames', async () => {
    renderWorkspace(
      fakeApi(
        {},
        withReactions(reaction(UP, 3, false, [OTHER_ID, OWN_ID]), reaction(PARTY, 1, true, [OWN_ID])),
      ),
    );
    const log = await openLog();

    const up = chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) });
    const party = chips(log, 'message 3').getByRole('button', { name: chipName(PARTY, 1) });

    expect(up).toHaveAttribute('aria-pressed', 'false');
    expect(party).toHaveAttribute('aria-pressed', 'true');
    expect(up).toHaveAttribute('title', 'Veli Yilmaz, Alice Example and 1 more');
    expect(up).toHaveAccessibleName(`Reaction ${UP}, 3: Veli Yilmaz, Alice Example and 1 more`);
    expect(party).toHaveAttribute('title', 'Alice Example');
  });

  it('Chips_WhenTheServerSendsNoReactions_AreNotDrawnAndAddingStaysPassive', async () => {
    renderWorkspace(fakeApi({}, [message(1), message(2), message(3), message(4)]));
    const log = await openLog();

    expect(within(log).queryByRole('group', { name: 'Reactions' })).toBeNull();
    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Add reaction' }));
    expect(screen.queryByRole('dialog', { name: 'Add reaction' })).toBeNull();
  });

  it('Chips_WithTheFlagOff_AreReadOnlyAndThereIsNoPicker', async () => {
    flags.reactions = false;
    const api = fakeApi({}, withReactions(reaction(UP, 1)));
    renderWorkspace(api);
    const log = await openLog();

    const chip = chips(log, 'message 3').getByRole('button', { name: chipName(UP, 1) });
    fireEvent.click(chip);
    await settle();

    expect(chip).toHaveAttribute('aria-disabled', 'true');
    expect(api.addReaction).not.toHaveBeenCalled();
    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Add reaction' }));
    expect(screen.queryByRole('dialog', { name: 'Add reaction' })).toBeNull();
  });
});

describe('Toggling', () => {
  it('Chip_WhenPressed_AddsTheReactionAtOnceAndAsksTheServer', async () => {
    let finish = () => {};
    const api = fakeApi(
      {
        addReaction: vi.fn(
          () =>
            new Promise<void>((resolve) => {
              finish = resolve;
            }),
        ),
      },
      withReactions(reaction(UP, 3)),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) }));

    const chip = await chips(log, 'message 3').findByRole('button', { name: chipName(UP, 4) });
    expect(chip).toHaveAttribute('aria-pressed', 'true');
    expect(api.addReaction).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3', UP);
    finish();
    await settle();
  });

  it('Chip_WhenPressedOnTheOwnLastReaction_TakesItBackAndDropsTheChip', async () => {
    const api = fakeApi({}, withReactions(reaction(UP, 1, true, [OWN_ID])));
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 1) }));

    await waitFor(() => {
      expect(chips(log, 'message 3').queryByRole('button', { name: /Reaction/ })).toBeNull();
    });
    expect(api.removeReaction).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3', UP);
  });

  it('Chip_WhenTheServerRefuses_PutsTheChipBackAndSaysWhy', async () => {
    const api = fakeApi(
      { addReaction: vi.fn(() => Promise.reject(new ApiError(409, 'messaging.reaction_limit'))) },
      withReactions(reaction(UP, 3)),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) }));

    expect(await screen.findByText('No more reactions can be added to this message.')).toBeInTheDocument();
    const chip = chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) });
    expect(chip).toHaveAttribute('aria-pressed', 'false');
  });

  it('Chip_WhenARefusedFirstReaction_DisappearsAgain', async () => {
    const api = fakeApi(
      { addReaction: vi.fn(() => Promise.reject(new ApiError(500, 'server.error'))) },
      withReactions(),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 4')).findByRole('button', { name: 'Add reaction' }));
    fireEvent.click(
      within(await screen.findByRole('dialog', { name: 'Add reaction' })).getByRole('button', {
        name: `pick ${UP}`,
      }),
    );

    await waitFor(() => {
      expect(api.addReaction).toHaveBeenCalledTimes(1);
    });
    await settle();
    expect(chips(log, 'message 4').queryByRole('button', { name: /Reaction/ })).toBeNull();
  });

  it('Chip_WhenPressedAndUndoneWhileTheFirstRequestIsOnItsWay_EndsUndone', async () => {
    const finishes: (() => void)[] = [];
    const api = fakeApi(
      {
        addReaction: vi.fn(
          () =>
            new Promise<void>((resolve) => {
              finishes.push(resolve);
            }),
        ),
      },
      withReactions(reaction(UP, 3)),
    );
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) }));
    fireEvent.click(await chips(log, 'message 3').findByRole('button', { name: chipName(UP, 4) }));

    expect(api.addReaction).toHaveBeenCalledTimes(1);
    expect(api.removeReaction).not.toHaveBeenCalled();
    finishes[0]?.();
    await waitFor(() => {
      expect(api.removeReaction).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3', UP);
    });
    expect(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) })).toHaveAttribute(
      'aria-pressed',
      'false',
    );
  });

  it('ReactionsChanged_WhileMyRequestIsOnItsWay_KeepsMyReactionAndTheNewCount', async () => {
    const realtime = fakeRealtime();
    let finish = () => {};
    const api = fakeApi(
      {
        addReaction: vi.fn(
          () =>
            new Promise<void>((resolve) => {
              finish = resolve;
            }),
        ),
      },
      withReactions(reaction(UP, 1)),
    );
    renderWorkspace(api, realtime.client);
    const log = await openLog();

    fireEvent.click(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 1) }));
    await chips(log, 'message 3').findByRole('button', { name: chipName(UP, 2) });
    realtime.emit(
      'ReactionsChanged',
      changed(9, [{ emoji: UP, count: 3, sample: [OTHER_ID, '3rd', OWN_ID] }]),
    );
    finish();
    await settle();

    const chip = chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) });
    expect(chip).toHaveAttribute('aria-pressed', 'true');
    expect(api.removeReaction).not.toHaveBeenCalled();
  });

  it('Chip_WhenTheRequestGetsNoAnswer_ReadsTheMessagesAgainInsteadOfRollingBack', async () => {
    const api = fakeApi(
      { addReaction: vi.fn(() => Promise.reject(new TypeError('network'))) },
      withReactions(reaction(UP, 3)),
    );
    renderWorkspace(api);
    const log = await openLog();
    const reads = vi.mocked(api.listMessages).mock.calls.length;

    fireEvent.click(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 3) }));

    await waitFor(() => {
      expect(vi.mocked(api.listMessages).mock.calls.length).toBeGreaterThan(reads);
    });
  });

  it('Chip_AfterTheReactionWasMadeOnAnotherDevice_TakesItBack', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi({}, withReactions(reaction(UP, 1)));
    renderWorkspace(api, realtime.client);
    const log = await openLog();

    realtime.emit('ReactionsChanged', changed(9, [{ emoji: UP, count: 2, sample: [OTHER_ID, OWN_ID] }]));
    const chip = await chips(log, 'message 3').findByRole('button', { name: chipName(UP, 2) });
    expect(chip).toHaveAttribute('aria-pressed', 'true');
    fireEvent.click(chip);

    await waitFor(() => {
      expect(api.removeReaction).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3', UP);
    });
    expect(api.addReaction).not.toHaveBeenCalled();
  });
});

describe('Adding', () => {
  it('AddReaction_PicksAnEmojiAndOffersNoneThatIsTooLong', async () => {
    const api = fakeApi({}, withReactions(reaction(UP, 3)));
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Add reaction' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add reaction' });

    expect(within(dialog).queryByRole('button', { name: `pick ${LONG}` })).toBeNull();
    fireEvent.click(within(dialog).getByRole('button', { name: `pick ${PARTY}` }));

    const chip = await chips(log, 'message 3').findByRole('button', { name: chipName(PARTY, 1) });
    expect(chip).toHaveAttribute('aria-pressed', 'true');
    expect(api.addReaction).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3', PARTY);
    expect(screen.queryByRole('dialog', { name: 'Add reaction' })).toBeNull();
  });

  it('AddReaction_WithAnEmojiTheMessageAlreadyHasOfMine_TakesItBack', async () => {
    const api = fakeApi({}, withReactions(reaction(UP, 2, true, [OTHER_ID, OWN_ID])));
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Add reaction' }));
    fireEvent.click(
      within(await screen.findByRole('dialog', { name: 'Add reaction' })).getByRole('button', {
        name: `pick ${UP}`,
      }),
    );

    expect(await chips(log, 'message 3').findByRole('button', { name: chipName(UP, 1) })).toBeInTheDocument();
    expect(api.removeReaction).toHaveBeenCalledExactlyOnceWith(ORG, 'm-3', UP);
  });
});

describe('Picker placement', () => {
  it('Picker_NearTheEndOfTheList_OpensAboveTheBarWhereThereIsMoreRoom', async () => {
    const box = (top: number, bottom: number) =>
      ({ top, bottom, left: 0, right: 0, width: 0, height: bottom - top }) as DOMRect;
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
      if (this.getAttribute('role') === 'feed') return box(0, 400);
      if (this.classList.contains('bm-react-picker')) return box(330, 650);
      if (this.classList.contains('bm-actions')) return box(300, 330);
      return box(0, 0);
    });
    renderWorkspace(fakeApi({}, withReactions()));
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 4')).findByRole('button', { name: 'Add reaction' }));

    const dialog = await screen.findByRole('dialog', { name: 'Add reaction' });
    expect(dialog).toHaveClass('bm-react-picker--above');
    vi.restoreAllMocks();
  });
});

describe('Live events', () => {
  it('ReactionsChanged_ReplacesTheChipsAndKeepsTheOwnPressedState', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, withReactions(reaction(UP, 1, true, [OWN_ID]))), realtime.client);
    const log = await openLog();

    realtime.emit(
      'ReactionsChanged',
      changed(9, [
        { emoji: UP, count: 2, sample: [OWN_ID, OTHER_ID] },
        { emoji: PARTY, count: 1, sample: [OTHER_ID] },
      ]),
    );

    const up = await chips(log, 'message 3').findByRole('button', { name: chipName(UP, 2) });
    expect(up).toHaveAttribute('aria-pressed', 'true');
    expect(chips(log, 'message 3').getByRole('button', { name: chipName(PARTY, 1) })).toHaveAttribute(
      'aria-pressed',
      'false',
    );
  });

  it('ReactionsChanged_NotNewerThanTheCache_IsIgnored', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, withReactions(reaction(UP, 1))), realtime.client);
    const log = await openLog();

    realtime.emit('ReactionsChanged', changed(3, [{ emoji: UP, count: 5, sample: [OTHER_ID] }]));
    await settle();

    expect(chips(log, 'message 3').getByRole('button', { name: chipName(UP, 1) })).toBeInTheDocument();
  });

  it('ReactionsChanged_AfterTheMessageWasDeleted_IsIgnored', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, withReactions(reaction(UP, 1))), realtime.client);
    const log = await openLog();

    realtime.emit('MessageDeleted', {
      orgId: ORG,
      conversationId: GENERAL.id,
      messageId: 'm-3',
      versionSeq: 8,
      changeSeq: 8,
      epoch: 'e1',
    });
    realtime.emit('ReactionsChanged', changed(9, [{ emoji: UP, count: 5, sample: [OTHER_ID] }]));
    await settle();

    expect(within(log).queryByRole('button', { name: /Reaction/ })).toBeNull();
  });
});

describe('Accessibility', () => {
  it('ChipsAndPicker_HaveNoAccessibilityViolations', async () => {
    renderWorkspace(fakeApi({}, withReactions(reaction(UP, 3), reaction(PARTY, 1, true))));
    const log = await openLog();
    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Add reaction' }));
    await screen.findByRole('dialog', { name: 'Add reaction' });

    const results = await axe.run(log, { rules: NO_CONTRAST });

    expect(results.violations.map((violation) => `${violation.id}: ${violation.help}`)).toEqual([]);
  });
});
