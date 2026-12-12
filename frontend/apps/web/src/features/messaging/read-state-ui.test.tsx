import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { formatMessageTime } from '@backroom/i18n';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import {
  MessagingApiContext,
  type Channel,
  type ConversationKind,
  type Message,
  type MessageCursor,
  type MessagingApi,
  type ReadState,
} from './api';
import { preloadWorkspaceModules } from './preload-for-tests';
import { readStateOf } from './read-state';
import { RealtimeContext } from './realtime-context';
import { forgetSeqs } from './seq-memory';
import { REPORT_DELAY_MS } from './use-read-reporting';
import { Workspace } from './workspace';

const flags = vi.hoisted(() => ({ readState: true, reply: false, attachments: false }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get readStateEnabled() {
        return flags.readState;
      },
      get messageReplyEnabled() {
        return flags.reply;
      },
      get attachmentsEnabled() {
        return flags.attachments;
      },
      messageReactionsEnabled: false,
      messagePinsEnabled: false,
    },
  };
});

const ORG = 'org-1';
const OWN_ID = '00000000-0000-4000-8000-000000000001';
const OTHER_ID = '00000000-0000-4000-8000-000000000002';
const THIRD_ID = '00000000-0000-4000-8000-000000000003';
const EPOCH = 'e1';
const CREATED_AT = new Date().toISOString();

const read = (lastReadSeq: number, unreadCount: number, version = 3): ReadState => ({
  lastReadSeq,
  version,
  unreadCount,
});
const GENERAL: Channel = {
  id: 'c-general',
  name: 'general',
  createdAt: '2026-11-20T09:00:00Z',
  readState: read(2, 1),
};
const RANDOM: Channel = {
  id: 'c-random',
  name: 'random',
  createdAt: '2026-11-20T09:05:00Z',
  readState: read(0, 3, 1),
};
const BUSY: Channel = {
  id: 'c-busy',
  name: 'busy',
  createdAt: '2026-11-20T09:10:00Z',
  readState: read(0, 100, 1),
};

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
    createdAt: CREATED_AT,
    ...extra,
  };
};
const FOUR = [message(1), message(2), message(3), message(4)];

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
    emit: <K extends RealtimeEventName>(event: K, payload: RealtimeEvents[K]) => {
      act(() => {
        for (const listener of listeners.get(event) ?? []) listener(payload as never);
      });
    },
  };
}

type FakeOptions = {
  conversations?: Channel[];
  /** Answers of the conversation list, one per read (the last one repeats). */
  lists?: Channel[][];
  kind?: ConversationKind;
  extra?: Partial<MessagingApi>;
};

function fakeApi(messages: Message[], options: FakeOptions = {}) {
  const lists = options.lists ?? [options.conversations ?? [GENERAL, RANDOM, BUSY]];
  let reads = 0;
  const listConversations = vi.fn(() => {
    const items = lists[Math.min(reads, lists.length - 1)] ?? [];
    reads += 1;
    return Promise.resolve({ conversations: items, next: null, epoch: EPOCH });
  });
  const putReadState = vi.fn(
    (_org: string, _id: string, change: { mode: string; lastReadSeq: number; version?: number }) =>
      // An automatic read keeps the version; an explicit change bumps it.
      Promise.resolve({
        lastReadSeq: change.lastReadSeq,
        version: change.mode === 'explicit' ? 4 : (change.version ?? 3),
        epoch: EPOCH,
      }),
  );
  const api: MessagingApi = {
    listConversations,
    browseChannels: () => Promise.resolve({ channels: [GENERAL, RANDOM], next: null }),
    joinConversation: vi.fn(),
    leaveConversation: vi.fn(),
    createChannel: vi.fn(),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: options.kind ?? ('public_channel' as const),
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
    putReadState,
    markAllRead: vi.fn(() => Promise.resolve()),
    getSeen: vi.fn(() => Promise.resolve({ count: 24 })),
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
          { accountId: THIRD_ID, displayName: 'Mert Sahin', email: null },
        ],
        next: null,
      }),
    ...options.extra,
  };
  return api;
}

/** A stand-in for IntersectionObserver the test drives by hand: it says which watched rows are in view. */
class FakeIntersectionObserver {
  static instances: FakeIntersectionObserver[] = [];
  readonly watched = new Set<Element>();
  constructor(
    private readonly callback: IntersectionObserverCallback,
    readonly options: IntersectionObserverInit,
  ) {
    FakeIntersectionObserver.instances.push(this);
  }

  observe(element: Element) {
    this.watched.add(element);
  }

  unobserve(element: Element) {
    this.watched.delete(element);
  }

  disconnect() {
    this.watched.clear();
  }

  takeRecords() {
    return [];
  }

  /** The rows with these seqs are on screen (half or more in view); the other watched rows are not. */
  show(...seqs: number[]) {
    const entries = [...this.watched].map((element) => {
      const shown = seqs.includes(Number((element as HTMLElement).dataset['seq']));
      return {
        target: element,
        isIntersecting: shown,
        intersectionRatio: shown ? 1 : 0,
        intersectionRect: { height: shown ? 40 : 0 },
        rootBounds: { height: 400 },
      } as unknown as IntersectionObserverEntry;
    });
    act(() => {
      this.callback(entries, this as unknown as IntersectionObserver);
    });
  }

  static current() {
    const log = document.querySelector('[role="feed"]');
    return (
      [...FakeIntersectionObserver.instances].reverse().find((instance) => instance.options.root === log) ??
      FakeIntersectionObserver.instances.at(-1)
    );
  }
}

let documentVisible = true;
let documentFocused = true;

beforeAll(async () => {
  await preloadWorkspaceModules();
  vi.stubGlobal('IntersectionObserver', FakeIntersectionObserver);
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
  vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() =>
    documentVisible ? 'visible' : 'hidden',
  );
  vi.spyOn(document, 'hasFocus').mockImplementation(() => documentFocused);
});

afterEach(() => {
  // Unmount first: the workspace must not outlive the fakes it reads.
  cleanup();
  vi.useRealTimers();
});

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  flags.readState = true;
  flags.reply = false;
  flags.attachments = false;
  documentVisible = true;
  documentFocused = true;
  FakeIntersectionObserver.instances = [];
});

let lastClient: QueryClient | undefined;

function renderWorkspace(api: MessagingApi, realtime: RealtimeClient = fakeRealtime().client) {
  forgetSeqs();
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  lastClient = queryClient;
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

async function openLog({ observed = true }: { observed?: boolean } = {}) {
  const log = await screen.findByRole('feed', { name: 'Messages in #general' });
  await waitFor(() => {
    expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
  });
  await screen.findByRole('textbox', { name: 'Message #general' });
  fireEvent.scroll(log);
  if (!observed) return log;
  // The observer watches the rows once the page has them.
  await waitFor(() => {
    expect(FakeIntersectionObserver.current()?.watched.size).toBeGreaterThan(0);
  });
  return log;
}

const rowOf = (log: HTMLElement, text: string) =>
  within(log).getByText(text).closest<HTMLElement>('[role="article"]') as HTMLElement;

/** Lets what an event or a request started finish, so a negative check cannot pass just because it ran early. */
const settle = (ms = 20) =>
  act(async () => {
    // Fake timers (they also follow the real clock): the wait is exact, not a guess of how long a machine needs.
    await vi.advanceTimersByTimeAsync(ms);
  });

/** Past the wait that gathers a scroll's changes into one automatic read. */
const pastReportDelay = () => settle(REPORT_DELAY_MS + 100);

const sidebarItem = (name: string) =>
  within(screen.getByRole('navigation', { name: 'Acme' })).getByRole('button', {
    name: (accessibleName) => accessibleName.startsWith(name),
  });

const NO_CONTRAST = { 'color-contrast': { enabled: false }, region: { enabled: false } };

describe('Sidebar unread counts', () => {
  it('Badge_ForAnUnreadChannel_ShowsItsCountAndMakesTheChannelBold', async () => {
    renderWorkspace(fakeApi(FOUR));
    await openLog();

    const random = sidebarItem('random');
    expect(random).toHaveClass('bm-item--unread');
    expect(within(random).getByText('3', { selector: '[aria-hidden="true"]' })).toBeInTheDocument();
    expect(within(random).getByText('3 unread messages')).toBeInTheDocument();
    expect(sidebarItem('general')).not.toHaveClass('bm-item--unread');
  });

  it('Badge_ForHundredUnreadMessages_ShowsNinetyNinePlus', async () => {
    renderWorkspace(fakeApi(FOUR));
    await openLog();

    const busy = sidebarItem('busy');
    expect(within(busy).getByText('99+')).toBeInTheDocument();
    expect(within(busy).getByText('More than 99 unread messages')).toBeInTheDocument();
  });

  it('Badge_ForTheOpenChannel_IsNotShownEvenWithUnreadMessages', async () => {
    renderWorkspace(fakeApi(FOUR));
    await openLog();

    expect(within(sidebarItem('general')).queryByText('1', { selector: '[aria-hidden="true"]' })).toBeNull();
  });

  it('Badge_WhenTheServerSendsNoReadState_IsNotShownAndTheActivityDotStillWorks', async () => {
    const plain = [
      { id: GENERAL.id, name: GENERAL.name, createdAt: GENERAL.createdAt },
      { id: RANDOM.id, name: RANDOM.name, createdAt: RANDOM.createdAt },
    ];
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(FOUR, { conversations: plain }), realtime.client);
    await openLog({ observed: false });

    expect(sidebarItem('random')).not.toHaveClass('bm-item--unread');
    expect(screen.queryByText('Mark as read')).toBeNull();
    realtime.emit('MessagePosted.v2', {
      orgId: ORG,
      conversationId: RANDOM.id,
      changeSeq: 0,
      epoch: 'e1',
      message: {
        id: 'm-9',
        seq: 9,
        clientMessageId: 'c-9',
        authorAccountId: OTHER_ID,
        text: 'hi',
        createdAt: CREATED_AT,
      },
    });
    expect(sidebarItem('random')).toHaveClass('bm-item--unread');
    expect(within(sidebarItem('random')).getByText('new messages')).toBeInTheDocument();
  });

  it('Badge_WithTheFlagOff_IsNotShownWhateverTheServerSends', async () => {
    flags.readState = false;
    renderWorkspace(fakeApi(FOUR));
    await openLog({ observed: false });

    expect(sidebarItem('random')).not.toHaveClass('bm-item--unread');
    expect(screen.queryByText('99+')).toBeNull();
    expect(screen.queryByText('Mark as read')).toBeNull();
    expect(FakeIntersectionObserver.instances).toHaveLength(0);
  });

  it('Badge_WhenAnotherPersonPostsInAnotherChannel_CountsOneMore', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(FOUR), realtime.client);
    await openLog();

    realtime.emit('MessagePosted.v2', {
      orgId: ORG,
      conversationId: RANDOM.id,
      changeSeq: 0,
      epoch: 'e1',
      message: {
        id: 'm-9',
        seq: 9,
        clientMessageId: 'c-9',
        authorAccountId: OTHER_ID,
        text: 'hi',
        createdAt: CREATED_AT,
      },
    });
    expect(within(sidebarItem('random')).getByText('4 unread messages')).toBeInTheDocument();
  });

  it('Badge_WhenTheCountWasNinetyNine_StopsAtTheCap', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(FOUR), realtime.client);
    await openLog();

    realtime.emit('MessagePosted.v2', {
      orgId: ORG,
      conversationId: BUSY.id,
      changeSeq: 0,
      epoch: 'e1',
      message: {
        id: 'm-9',
        seq: 9,
        clientMessageId: 'c-9',
        authorAccountId: OTHER_ID,
        text: 'hi',
        createdAt: CREATED_AT,
      },
    });
    expect(within(sidebarItem('busy')).getByText('99+')).toBeInTheDocument();
  });
});

describe('Banner and "New" line', () => {
  it('Banner_WhenTheChannelHasUnreadMessages_CountsThemFromTheFirstOne', async () => {
    renderWorkspace(fakeApi(FOUR));
    await openLog();

    const time = formatMessageTime(new Date(CREATED_AT), 'en', new Date());
    expect(await screen.findByText(`1 new message · since ${time}`)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Mark as read' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Go to first unread' })).toBeInTheDocument();
  });

  it('NewLine_IsDrawnAboveTheFirstUnreadMessageOnly', async () => {
    renderWorkspace(fakeApi(FOUR));
    const log = await openLog();

    const lines = within(log).getAllByText('New');
    expect(lines).toHaveLength(1);
    const line = lines[0]?.closest('li');
    expect(line).toContainElement(rowOf(log, 'message 3'));
  });

  it('BannerAndLine_WhenTheChannelHasNothingUnread_AreNotDrawn', async () => {
    const quiet = { ...GENERAL, readState: read(4, 0) };
    renderWorkspace(fakeApi(FOUR, { conversations: [quiet, RANDOM] }));
    const log = await openLog();

    expect(screen.queryByText('Mark as read')).toBeNull();
    expect(within(log).queryByText('New')).toBeNull();
  });

  it('BannerAndLine_AfterAnAutomaticRead_StayWhereTheyWere', async () => {
    renderWorkspace(fakeApi(FOUR));
    const log = await openLog();

    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    await pastReportDelay();

    await waitFor(() => {
      expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)?.unreadCount).toBe(0);
    });
    expect(screen.getByText(/^1 new message/u)).toBeInTheDocument();
    expect(within(log).getByText('New').closest('li')).toContainElement(rowOf(log, 'message 3'));
  });

  it('Banner_WhenMarkReadIsPressed_MarksTheChannelReadAndGoesAway', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await screen.findByRole('button', { name: 'Mark as read' }));

    await waitFor(() => {
      expect(screen.queryByText('Mark as read')).toBeNull();
    });
    expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
      mode: 'explicit',
      epoch: EPOCH,
      lastReadSeq: 4,
    });
    expect(within(log).queryByText('New')).toBeNull();
  });

  it('Banner_WhenGoToFirstUnreadIsPressed_MovesTheFocusToThatMessage', async () => {
    renderWorkspace(fakeApi(FOUR));
    const log = await openLog();

    fireEvent.click(await screen.findByRole('button', { name: 'Go to first unread' }));

    await waitFor(() => {
      expect(rowOf(log, 'message 3')).toHaveFocus();
    });
  });

  it('Banner_WhenMoreThanAPageIsUnread_ReadsWhereTheUnreadMessagesStartAndGoesThere', async () => {
    const many = Array.from({ length: 5 }, (_, index) => message(index + 11));
    const first = message(3, { createdAt: CREATED_AT });
    const listMessages = vi.fn((_org: string, _id: string, cursor?: MessageCursor) =>
      Promise.resolve(
        !cursor || !('after' in cursor)
          ? { messages: many.toReversed(), next: 10 }
          : { messages: [message(5), first].toReversed(), next: null },
      ),
    );
    const heavy = { ...GENERAL, readState: read(2, 80) };
    renderWorkspace(fakeApi(many, { conversations: [heavy], extra: { listMessages } }));
    await screen.findByRole('feed', { name: 'Messages in #general' });

    await screen.findByText(/^80 new messages · since/u);
    expect(listMessages).toHaveBeenCalledWith(ORG, GENERAL.id, { after: 2, epoch: EPOCH }, expect.anything());
  });

  it('Banner_WithNinetyNineOrMore_ShowsNinetyNinePlus', async () => {
    const heavy = { ...GENERAL, readState: read(2, 100) };
    renderWorkspace(fakeApi(FOUR, { conversations: [heavy] }));
    await openLog();

    expect(await screen.findByText(/^99\+ new messages/u)).toBeInTheDocument();
  });

  it('Banner_HasNoAccessibilityViolations', async () => {
    const { container } = renderWorkspace(fakeApi(FOUR));
    await openLog();
    await screen.findByText(/new message/u);

    const results = await axe.run(container, { rules: NO_CONTRAST });
    expect(results.violations).toEqual([]);
  });
});

describe('Automatic reads', () => {
  it('Read_WhenMessagesAreOnScreen_IsSentOnceWithTheHighestOneAndTheVersion', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();
    expect(api.putReadState).not.toHaveBeenCalled();

    // A scroll: several changes of what is on screen make one request.
    const observer = FakeIntersectionObserver.current();
    observer?.show(1, 2);
    observer?.show(1, 2, 3);
    observer?.show(2, 3, 4);
    await settle(50);
    expect(api.putReadState).not.toHaveBeenCalled();
    await pastReportDelay();

    expect(api.putReadState).toHaveBeenCalledTimes(1);
    expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
      mode: 'auto',
      epoch: EPOCH,
      lastReadSeq: 4,
      version: 3,
    });
  });

  it('Read_WhenNoMessageIsOnScreen_IsNotSent', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();

    FakeIntersectionObserver.current()?.show();
    await pastReportDelay();

    expect(api.putReadState).not.toHaveBeenCalled();
  });

  it('Read_WhileTheTabIsHidden_IsNotSentUntilItComesBack', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();
    documentVisible = false;

    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    await pastReportDelay();
    expect(api.putReadState).not.toHaveBeenCalled();

    documentVisible = true;
    act(() => {
      document.dispatchEvent(new Event('visibilitychange'));
    });
    await pastReportDelay();

    expect(api.putReadState).toHaveBeenCalledTimes(1);
  });

  it('Read_WhileTheWindowHasNoFocus_IsNotSentUntilItGetsFocus', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();
    documentFocused = false;

    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    await pastReportDelay();
    expect(api.putReadState).not.toHaveBeenCalled();

    documentFocused = true;
    act(() => {
      window.dispatchEvent(new Event('focus'));
    });
    await pastReportDelay();

    expect(api.putReadState).toHaveBeenCalledTimes(1);
  });

  it('Read_WhenTheViewMovesBackToEarlierMessages_IsNotSentAgain', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();

    const observer = FakeIntersectionObserver.current();
    observer?.show(3, 4);
    await pastReportDelay();
    observer?.show(1, 2);
    await pastReportDelay();
    observer?.show(3);
    await pastReportDelay();

    expect(api.putReadState).toHaveBeenCalledTimes(1);
  });

  it('Read_WhenTheViewMovesOn_IsSentAgainWithTheHigherMessage', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();

    const observer = FakeIntersectionObserver.current();
    observer?.show(1, 2);
    await pastReportDelay();
    observer?.show(3, 4);
    await pastReportDelay();

    expect(api.putReadState).toHaveBeenCalledTimes(2);
    expect(api.putReadState).toHaveBeenLastCalledWith(ORG, GENERAL.id, {
      mode: 'auto',
      epoch: EPOCH,
      lastReadSeq: 4,
      version: 3,
    });
  });

  it('Read_WhenTheAnswerIsStale_AdoptsTheStateItCarriesAndDoesNotSendAgain', async () => {
    const putReadState = vi.fn(() =>
      Promise.reject(
        new ApiError(409, 'messaging.read_state_stale', undefined, undefined, {
          lastReadSeq: 10,
          version: 7,
          epoch: EPOCH,
        }),
      ),
    );
    const api = fakeApi(FOUR, { extra: { putReadState } });
    renderWorkspace(api);
    await openLog();

    const observer = FakeIntersectionObserver.current();
    observer?.show(1, 2, 3, 4);
    await pastReportDelay();

    await waitFor(() => {
      expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)).toMatchObject({
        lastReadSeq: 10,
        version: 7,
      });
    });
    observer?.show(1, 2, 3, 4);
    await pastReportDelay();
    expect(putReadState).toHaveBeenCalledTimes(1);
  });

  it('Read_WhenTheAnswerComesFromAnotherDeviceWithTheSameVersion_KeepsTheHighestPosition', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(FOUR), realtime.client);
    await openLog();

    realtime.emit('ReadStateChanged', {
      orgId: ORG,
      conversationId: GENERAL.id,
      accountId: OWN_ID,
      lastReadSeq: 4,
      version: 3,
      epoch: EPOCH,
    });
    realtime.emit('ReadStateChanged', {
      orgId: ORG,
      conversationId: GENERAL.id,
      accountId: OWN_ID,
      lastReadSeq: 3,
      version: 3,
      epoch: EPOCH,
    });

    expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)).toMatchObject({
      lastReadSeq: 4,
      version: 3,
      unreadCount: 0,
    });
  });

  it('Read_WhenTheFlagIsOff_IsNeverSent', async () => {
    flags.readState = false;
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog({ observed: false });

    expect(FakeIntersectionObserver.instances).toHaveLength(0);
    await pastReportDelay();
    expect(api.putReadState).not.toHaveBeenCalled();
  });

  it('Read_WhenTheServerSendsNoReadState_IsNeverSent', async () => {
    const plain = [{ id: GENERAL.id, name: GENERAL.name, createdAt: GENERAL.createdAt }];
    const api = fakeApi(FOUR, { conversations: plain });
    renderWorkspace(api);
    await openLog({ observed: false });

    expect(FakeIntersectionObserver.instances).toHaveLength(0);
    await pastReportDelay();
    expect(api.putReadState).not.toHaveBeenCalled();
  });
});

describe('Leaving a channel', () => {
  it('Read_WhenTheChannelIsLeftBeforeTheSettleDelay_IsStillSentIfThePageIsInFront', async () => {
    const api = fakeApi(FOUR);
    const view = renderWorkspace(api);
    await openLog();

    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    expect(api.putReadState).not.toHaveBeenCalled();
    view.unmount();

    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
        mode: 'auto',
        epoch: EPOCH,
        lastReadSeq: 4,
        version: 3,
      });
    });
  });

  it('Read_WhenTheChannelIsLeftWhileTheTabIsHidden_IsNotSent', async () => {
    const api = fakeApi(FOUR);
    const view = renderWorkspace(api);
    await openLog();
    documentVisible = false;

    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    view.unmount();
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
  });
});

describe('Marking by hand', () => {
  const press = (init: KeyboardEventInit, target: Element = document.body) => {
    act(() => {
      fireEvent.keyDown(target, { key: 'Escape', ...init });
    });
  };

  it('Escape_WhenNothingElseUsesIt_MarksTheChannelReadWithAnExplicitChange', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();

    press({});

    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
        mode: 'explicit',
        epoch: EPOCH,
        lastReadSeq: 4,
      });
    });
    expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)).toMatchObject({
      lastReadSeq: 4,
      unreadCount: 0,
    });
  });

  it('Escape_WhenTheChannelHasNothingUnread_AsksNothing', async () => {
    const quiet = { ...GENERAL, readState: read(4, 0) };
    const api = fakeApi(FOUR, { conversations: [quiet] });
    renderWorkspace(api);
    await openLog();

    press({});
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
  });

  it('Escape_WhenTheServerRefuses_PutsTheStateBack', async () => {
    const putReadState = vi.fn(() => Promise.reject(new ApiError(500, 'http.500')));
    renderWorkspace(fakeApi(FOUR, { extra: { putReadState } }));
    await openLog();

    press({});

    await waitFor(() => {
      expect(putReadState).toHaveBeenCalled();
    });
    await waitFor(() => {
      expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)).toMatchObject({
        lastReadSeq: 2,
        version: 3,
        unreadCount: 1,
      });
    });
  });

  it('Escape_WhenAMenuIsOpen_ClosesTheMenuAndMarksNothing', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.pointerEnter(rowOf(log, 'message 3'), { pointerType: 'mouse' });
    const more = await within(rowOf(log, 'message 3')).findByRole('button', { name: 'More' });
    fireEvent.click(more);
    const item = await screen.findByRole('menuitem', { name: 'Mark as unread' });
    press({}, item);

    await waitFor(() => {
      expect(screen.queryByRole('menu')).toBeNull();
    });
    await settle();
    expect(api.putReadState).not.toHaveBeenCalled();
  });

  it('Escape_WhenAnInnerControlHandledIt_MarksNothing', async () => {
    flags.reply = true;
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.pointerEnter(rowOf(log, 'message 3'), { pointerType: 'mouse' });
    fireEvent.click(await within(rowOf(log, 'message 3')).findByRole('button', { name: 'Reply' }));
    const field = await screen.findByRole('textbox', { name: 'Message #general' });
    // The composer cancels the reply with Escape and says so with preventDefault.
    press({}, field);
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
    expect(screen.queryByText(/Replying to/u)).toBeNull();
  });

  it('Escape_ThatClosesTheActionBarOfATap_MarksNothing', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();
    const row = rowOf(log, 'message 3');

    // A tap shows the bar; Escape on the row closes it and is used up by that.
    fireEvent.pointerUp(row, { pointerType: 'touch' });
    await within(row).findByRole('button', { name: 'More' });
    press({}, row);
    await settle();

    expect(within(row).queryByRole('button', { name: 'More' })).toBeNull();
    expect(api.putReadState).not.toHaveBeenCalled();
    // The next Escape is nobody's and marks the channel read.
    press({}, row);
    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalled();
    });
  });

  it('Escape_WithAModifier_IsLeftAlone', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();

    press({ ctrlKey: true });
    press({ metaKey: true });
    press({ altKey: true });
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
    expect(api.markAllRead).not.toHaveBeenCalled();
  });

  it('ShiftEscape_MarksEveryConversationRead', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog();

    press({ shiftKey: true });

    await waitFor(() => {
      expect(api.markAllRead).toHaveBeenCalledWith(ORG);
    });
    await waitFor(() => {
      expect(sidebarItem('random')).not.toHaveClass('bm-item--unread');
    });
    expect(screen.queryByText('99+')).toBeNull();
  });

  it('ShiftEscape_WithTheEchoOfTheServer_ReadsTheListOnce', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi(FOUR);
    renderWorkspace(api, realtime.client);
    await openLog();

    press({ shiftKey: true });
    await waitFor(() => {
      expect(api.markAllRead).toHaveBeenCalled();
    });
    realtime.emit('ReadStatesReset', { orgId: ORG, accountId: OWN_ID, epoch: EPOCH });
    await settle(1500);

    expect(api.listConversations).toHaveBeenCalledTimes(2);
  });

  it('ShiftEscape_WhenTheServerRefuses_ChangesNothing', async () => {
    const markAllRead = vi.fn(() => Promise.reject(new ApiError(429, 'http.429', 30)));
    renderWorkspace(fakeApi(FOUR, { extra: { markAllRead } }));
    await openLog();

    press({ shiftKey: true });
    await settle();

    expect(markAllRead).toHaveBeenCalled();
    expect(within(sidebarItem('random')).getByText('3 unread messages')).toBeInTheDocument();
  });

  it('Shortcuts_WithTheFlagOff_DoNothing', async () => {
    flags.readState = false;
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog({ observed: false });

    press({});
    press({ shiftKey: true });
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
    expect(api.markAllRead).not.toHaveBeenCalled();
  });

  it('AltClick_OnAMessage_MarksTheChannelUnreadFromThereAndMovesTheLine', async () => {
    const quiet = { ...GENERAL, readState: read(4, 0) };
    const api = fakeApi(FOUR, { conversations: [quiet] });
    renderWorkspace(api);
    const log = await openLog();
    expect(within(log).queryByText('New')).toBeNull();

    fireEvent.click(rowOf(log, 'message 3'), { altKey: true });

    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
        mode: 'explicit',
        epoch: EPOCH,
        lastReadSeq: 2,
      });
    });
    // The line and the banner are drawn from the new position.
    expect(await screen.findByText(/^1 new message/u)).toBeInTheDocument();
    expect(within(log).getByText('New').closest('li')).toContainElement(rowOf(log, 'message 3'));
  });

  it('AltClick_WithoutTheModifier_DoesNothing', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(rowOf(log, 'message 3'));
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
  });

  it('MessageMenu_MarkAsUnread_MarksFromThatMessageAndShowsTheShortcut', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.pointerEnter(rowOf(log, 'message 1'), { pointerType: 'mouse' });
    fireEvent.click(await within(rowOf(log, 'message 1')).findByRole('button', { name: 'More' }));
    const item = await screen.findByRole('menuitem', { name: 'Mark as unread' });
    expect(within(item).getByText('Alt+click')).toBeInTheDocument();
    fireEvent.click(item);

    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
        mode: 'explicit',
        epoch: EPOCH,
        lastReadSeq: 0,
      });
    });
  });

  it('MarkUnread_WithTheFlagOff_IsNotOffered', async () => {
    flags.readState = false;
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog({ observed: false });

    fireEvent.click(rowOf(log, 'message 3'), { altKey: true });
    await settle();

    expect(api.putReadState).not.toHaveBeenCalled();
  });
});

describe('Live read state', () => {
  it('ReadStateChanged_ForAnotherChannel_ReadsTheListAgainForItsCount', async () => {
    const realtime = fakeRealtime();
    const moved = [GENERAL, { ...RANDOM, readState: read(9, 0, 1) }, BUSY];
    const api = fakeApi(FOUR, { lists: [[GENERAL, RANDOM, BUSY], moved] });
    renderWorkspace(api, realtime.client);
    await openLog();

    realtime.emit('ReadStateChanged', {
      orgId: ORG,
      conversationId: RANDOM.id,
      accountId: OWN_ID,
      lastReadSeq: 9,
      version: 1,
      epoch: EPOCH,
    });

    await waitFor(
      () => {
        expect(sidebarItem('random')).not.toHaveClass('bm-item--unread');
      },
      { timeout: 3000 },
    );
    expect(api.listConversations).toHaveBeenCalledTimes(2);
  });

  it('ReadStateChanged_ForTheOpenChannel_AdoptsTheHigherVersionAndDrawsTheBannerAgain', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(FOUR), realtime.client);
    await openLog();
    expect(await screen.findByText(/^1 new message/u)).toBeInTheDocument();

    // Another device marked the channel read (an explicit change: a higher version).
    realtime.emit('ReadStateChanged', {
      orgId: ORG,
      conversationId: GENERAL.id,
      accountId: OWN_ID,
      lastReadSeq: 4,
      version: 4,
      epoch: EPOCH,
    });

    await waitFor(() => {
      expect(screen.queryByText(/new message/u)).toBeNull();
    });
  });

  it('ReadStateChanged_WithAnOlderVersion_IsIgnored', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(FOUR), realtime.client);
    await openLog();

    realtime.emit('ReadStateChanged', {
      orgId: ORG,
      conversationId: GENERAL.id,
      accountId: OWN_ID,
      lastReadSeq: 0,
      version: 2,
      epoch: EPOCH,
    });

    expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)).toMatchObject({
      lastReadSeq: 2,
      version: 3,
    });
  });

  it('ReadStatesReset_ReadsTheConversationListAgain', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi(FOUR, {
      lists: [
        [GENERAL, RANDOM, BUSY],
        [GENERAL, { ...RANDOM, readState: read(9, 0, 2) }, BUSY],
      ],
    });
    renderWorkspace(api, realtime.client);
    await openLog();
    expect(api.listConversations).toHaveBeenCalledTimes(1);

    realtime.emit('ReadStatesReset', { orgId: ORG, accountId: OWN_ID, epoch: EPOCH });
    await settle(1100);

    await waitFor(() => {
      expect(api.listConversations).toHaveBeenCalledTimes(2);
    });
    await waitFor(() => {
      expect(sidebarItem('random')).not.toHaveClass('bm-item--unread');
    });
  });

  it('Events_OfAnotherOrganization_AreIgnored', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi(FOUR);
    renderWorkspace(api, realtime.client);
    await openLog();

    realtime.emit('ReadStatesReset', { orgId: 'org-2', accountId: OWN_ID, epoch: EPOCH });
    realtime.emit('ReadStateChanged', {
      orgId: 'org-2',
      conversationId: RANDOM.id,
      accountId: OWN_ID,
      lastReadSeq: 9,
      version: 9,
      epoch: EPOCH,
    });
    await settle();

    expect(api.listConversations).toHaveBeenCalledTimes(1);
    expect(readStateOf(lastClient as QueryClient, ORG, RANDOM.id)?.version).toBe(1);
  });

  it('Send_MovesTheOwnPositionForwardWithoutChangingTheVersion', async () => {
    const sent = message(6, { authorAccountId: OWN_ID });
    const sendMessage = vi.fn(() => Promise.resolve(sent));
    renderWorkspace(fakeApi(FOUR, { extra: { sendMessage } }));
    await openLog();

    const field = await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.change(field, { target: { value: 'hello' } });
    fireEvent.keyDown(field, { key: 'Enter' });

    await waitFor(() => {
      expect(readStateOf(lastClient as QueryClient, ORG, GENERAL.id)).toMatchObject({
        lastReadSeq: 6,
        version: 3,
      });
    });
  });
});

describe('Seen', () => {
  it('Seen_InAChannel_ShowsTheCountUnderTheOwnNewestMessage', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();

    expect(await within(log).findByText('Seen · 24')).toBeInTheDocument();
    expect(within(rowOf(log, 'message 4')).getByText('Seen · 24')).toBeInTheDocument();
    expect(api.getSeen).toHaveBeenCalledTimes(1);
    expect(api.getSeen).toHaveBeenCalledWith(ORG, 'm-4', expect.anything());
  });

  it('Seen_InAGroupDm_NamesWhoHasSeenIt', async () => {
    const getSeen = vi.fn(() => Promise.resolve({ accounts: [OTHER_ID, THIRD_ID] }));
    renderWorkspace(fakeApi(FOUR, { kind: 'group_dm', extra: { getSeen } }));
    const log = await openLog();

    expect(await within(log).findByText('Seen · Veli Yilmaz, Mert Sahin')).toBeInTheDocument();
  });

  it('Seen_InADm_SaysSeenWhenTheOtherPersonHas', async () => {
    const getSeen = vi.fn(() => Promise.resolve({ accounts: [OTHER_ID] }));
    renderWorkspace(fakeApi(FOUR, { kind: 'dm', extra: { getSeen } }));
    const log = await openLog();

    expect(await within(log).findByText('Seen')).toBeInTheDocument();
  });

  it('Seen_InAChannel_IsReadAgainEveryHalfMinuteOnlyWhileTheMessageIsOnScreen', async () => {
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    const log = await openLog();
    await within(log).findByText('Seen · 24');
    expect(api.getSeen).toHaveBeenCalledTimes(1);

    // Scrolled away from the message: no poll.
    FakeIntersectionObserver.current()?.show(1, 2);
    await settle(65_000);
    expect(api.getSeen).toHaveBeenCalledTimes(1);

    // The message is in view: the count is read again every 30 seconds.
    FakeIntersectionObserver.current()?.show(3, 4);
    await settle(31_000);
    expect(api.getSeen).toHaveBeenCalledTimes(2);
  });

  it('Seen_WhenNobodyHas_ShowsNothing', async () => {
    const getSeen = vi.fn(() => Promise.resolve({ count: 0 }));
    renderWorkspace(fakeApi(FOUR, { extra: { getSeen } }));
    const log = await openLog();

    await waitFor(() => {
      expect(getSeen).toHaveBeenCalled();
    });
    expect(within(log).queryByText(/^Seen/u)).toBeNull();
  });

  it('Seen_WhenTheChannelHasNoOwnMessage_AsksNothing', async () => {
    const api = fakeApi([message(1), message(3)]);
    renderWorkspace(api);
    await openLog();
    await settle();

    expect(api.getSeen).not.toHaveBeenCalled();
  });

  it('Seen_WhenTheServerRefuses_ShowsNothingAndDoesNotRetry', async () => {
    const getSeen = vi.fn(() => Promise.reject(new ApiError(404, 'messaging.read_state_unavailable')));
    renderWorkspace(fakeApi(FOUR, { extra: { getSeen } }));
    const log = await openLog();
    await settle(100);

    expect(within(log).queryByText(/^Seen/u)).toBeNull();
    expect(getSeen).toHaveBeenCalledTimes(1);
  });

  it('SeenChanged_ReadsWhoHasSeenTheMessageAgain', async () => {
    const realtime = fakeRealtime();
    const getSeen = vi
      .fn()
      .mockResolvedValueOnce({ accounts: [OTHER_ID] })
      .mockResolvedValue({ accounts: [OTHER_ID, THIRD_ID] });
    renderWorkspace(fakeApi(FOUR, { kind: 'group_dm', extra: { getSeen } }), realtime.client);
    const log = await openLog();
    expect(await within(log).findByText('Seen · Veli Yilmaz')).toBeInTheDocument();

    realtime.emit('SeenChanged', {
      orgId: ORG,
      conversationId: GENERAL.id,
      accountId: THIRD_ID,
      seenUpToSeq: 4,
      epoch: EPOCH,
    });

    expect(await within(log).findByText('Seen · Veli Yilmaz, Mert Sahin')).toBeInTheDocument();
  });

  it('Seen_WithTheFlagOff_IsNeverAskedFor', async () => {
    flags.readState = false;
    const api = fakeApi(FOUR);
    renderWorkspace(api);
    await openLog({ observed: false });
    await settle();

    expect(api.getSeen).not.toHaveBeenCalled();
  });
});

describe('While another tab shows', () => {
  const tabs = {
    listFiles: () => Promise.resolve({ items: [], next: null }),
    listLinks: () => Promise.resolve({ items: [], next: null }),
  };
  const withTabs = () => {
    flags.attachments = true;
    return fakeApi(FOUR, { extra: { tabs } });
  };
  const press = () => {
    act(() => {
      fireEvent.keyDown(document.body, { key: 'Escape' });
    });
  };

  it('Escape_OnTheFilesTab_MarksNothingAndOnTheMessagesTabItDoes', async () => {
    const api = withTabs();
    renderWorkspace(api);
    await openLog();
    fireEvent.click(await screen.findByRole('tab', { name: 'Files' }));

    press();
    await settle();
    expect(api.putReadState).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('tab', { name: 'Messages' }));
    press();
    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalledWith(ORG, GENERAL.id, {
        mode: 'explicit',
        epoch: EPOCH,
        lastReadSeq: 4,
      });
    });
  });

  it('RowsReportedInView_WhileAway_AreNotReadAndAreOnceTheMessagesAreBack', async () => {
    const api = withTabs();
    renderWorkspace(api);
    await openLog();
    fireEvent.click(await screen.findByRole('tab', { name: 'Files' }));

    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    await pastReportDelay();
    expect(api.putReadState).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('tab', { name: 'Messages' }));
    FakeIntersectionObserver.current()?.show(1, 2, 3, 4);
    await pastReportDelay();
    await waitFor(() => {
      expect(api.putReadState).toHaveBeenCalled();
    });
  });
});
