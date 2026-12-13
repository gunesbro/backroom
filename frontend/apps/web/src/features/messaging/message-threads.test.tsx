import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import type { LexicalEditor } from 'lexical';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { ApiError } from '@/shared/http';
import {
  MessagingApiContext,
  type FollowedThread,
  type FollowedThreadPage,
  type Message,
  type MessageCursor,
  type MessagePage,
  type MessagingApi,
  type SentReply,
} from './api';
import { THREADS_REFRESH_DELAY_MS } from './threads-list';
import { preloadWorkspaceModules } from './preload-for-tests';
import { RealtimeContext } from './realtime-context';
import type { Block } from './rich-text/blocks';
import { $writeBlocks } from './rich-text/lexical-blocks';
import { forgetSeqs } from './seq-memory';
import { Workspace } from './workspace';

/** The text of every message body drawn, in order: tells which rows were drawn again. */
const drawn = vi.hoisted(() => ({ bodies: [] as string[] }));

vi.mock('./rich-text/message-blocks', async (importOriginal) => {
  const original = await importOriginal<typeof import('./rich-text/message-blocks')>();
  const MessageBody = (props: Parameters<typeof original.MessageBody>[0]) => {
    drawn.bodies.push(props.text);
    return <original.MessageBody {...props} />;
  };
  return { ...original, MessageBody };
});

const flags = vi.hoisted(() => ({ threads: true, readState: false, actions: false, attachments: false }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      richTextEnabled: true,
      get messageReactionsEnabled() {
        return flags.actions;
      },
      get messagePinsEnabled() {
        return flags.actions;
      },
      get messageEditEnabled() {
        return flags.actions;
      },
      get threadsEnabled() {
        return flags.threads;
      },
      get readStateEnabled() {
        return flags.readState;
      },
      get attachmentsEnabled() {
        return flags.attachments;
      },
    },
  };
});

const ORG = 'org-1';
const OWN_ID = '00000000-0000-4000-8000-000000000001';
const OTHER_ID = '00000000-0000-4000-8000-000000000002';
const GENERAL = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const THREAD = 't-1';
const LAST_REPLY_AT = '2026-11-22T10:20:00Z';

const paragraph = (text: string): Block[] => [{ type: 'paragraph', children: [{ type: 'text', text }] }];

/** Odd seqs are Veli's, even ones the signed-in person's. */
const message = (seq: number, extra: Partial<Message> = {}): Message => {
  const text = `message ${String(seq)}`;
  return {
    id: `m-${String(seq)}`,
    seq,
    versionSeq: seq,
    clientMessageId: `client-${String(seq)}`,
    authorAccountId: seq % 2 === 0 ? OWN_ID : OTHER_ID,
    text,
    blocks: paragraph(text),
    createdAt: '2026-11-22T10:00:00Z',
    kind: 'text',
    ...extra,
  };
};

/** A reply in thread `t-1`, in the thread's own numbers: odd ones are Veli's. */
const reply = (seq: number, extra: Partial<Message> = {}): Message => {
  const text = `reply ${String(seq)}`;
  return message(seq, {
    id: `r-${String(seq)}`,
    clientMessageId: `rc-${String(seq)}`,
    text,
    blocks: paragraph(text),
    createdAt: '2026-11-22T10:18:00Z',
    ...extra,
  });
};

/** What a server with threads off sends: no `kind`. */
const withoutKind = (source: Message): Message => {
  const copy = { ...source };
  delete copy.kind;
  return copy;
};

const THREAD_SUMMARY = { threadId: THREAD, replyCount: 2, lastReplyAt: LAST_REPLY_AT };
/** Four messages; message 3 is the root of thread `t-1` with two replies. */
const channelMessages = (): Message[] => [
  message(1),
  message(2),
  message(3, { thread: THREAD_SUMMARY }),
  message(4),
];
const threadReplies = (): Message[] => [reply(1), reply(2)];

function fakeApi(
  extra: Partial<MessagingApi> = {},
  roots: Message[] = channelMessages(),
  replies: Message[] = threadReplies(),
  readState = false,
) {
  const api: MessagingApi = {
    listConversations: () =>
      Promise.resolve({
        conversations: [
          readState ? { ...GENERAL, readState: { lastReadSeq: 5, version: 2, unreadCount: 0 } } : GENERAL,
        ],
        next: null,
        ...(readState ? { epoch: 'e1' } : {}),
      }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL], next: null }),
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
    putReadState: vi.fn(() => Promise.resolve({ lastReadSeq: 2, version: 0, epoch: 'e1' })),
    markAllRead: vi.fn(),
    getSeen: vi.fn(() => Promise.resolve({})),
    listMyPermissions: () => Promise.resolve([]),
    listMessages: vi.fn((_org: string, conversationId: string) =>
      Promise.resolve({
        messages: (conversationId === THREAD ? replies : roots).toReversed(),
        next: null,
      }),
    ),
    sendMessage: vi.fn(),
    reply: vi.fn(),
    followThread: vi.fn(() => Promise.resolve()),
    unfollowThread: vi.fn(() => Promise.resolve()),
    listFollowedThreads: vi.fn(() => Promise.resolve({ threads: [], next: null })),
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
}

beforeAll(async () => {
  await preloadWorkspaceModules();
  vi.stubGlobal('IntersectionObserver', FakeIntersectionObserver);
  vi.spyOn(document, 'hasFocus').mockImplementation(() => true);
  // jsdom has no layout: the log is 400 px tall, a row 40 px, and scrollTop can be set.
  const tops = new WeakMap<Element, number>();
  const isLog = (element: Element) =>
    element.getAttribute('role') === 'feed' || element.classList.contains('bm-threads__scroll');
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
  flags.threads = true;
  flags.readState = false;
  flags.actions = false;
  flags.attachments = false;
  FakeIntersectionObserver.instances = [];
});

function renderWorkspace(
  api: MessagingApi,
  realtime: RealtimeClient = fakeRealtime().client,
  locale: 'en' | 'tr' = 'en',
) {
  forgetSeqs();
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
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

async function openLog(name = 'Messages in #general', composer = 'Message #general') {
  const log = await screen.findByRole('feed', { name });
  await waitFor(() => {
    expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
  });
  await screen.findByRole('textbox', { name: composer });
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

/** Opens the thread of message 3 from its summary and returns the panel. */
async function openThread(log: HTMLElement) {
  fireEvent.click(within(rowOf(log, 'message 3')).getByRole('button', { name: /2 replies/ }));
  const panel = await screen.findByRole('complementary', { name: 'Thread' });
  await within(panel).findByText('reply 2');
  return panel;
}

const threadLog = (panel: HTMLElement) => within(panel).getByRole('feed', { name: 'Replies in the thread' });

type WithEditor = HTMLElement & { __lexicalEditor?: LexicalEditor };

function typeIn(panel: HTMLElement, text: string) {
  const editor = within(panel).getByRole<WithEditor>('textbox', { name: 'Reply in the thread' })
    .__lexicalEditor as LexicalEditor;
  act(() => {
    editor.update(
      () => {
        $writeBlocks(paragraph(text));
      },
      { discrete: true },
    );
  });
}

const settle = () =>
  act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
  });

const sentReply = (id: string, seq: number, text: string, clientMessageId: string): SentReply => ({
  threadId: THREAD,
  created: true,
  message: reply(seq, { id, text, blocks: paragraph(text), clientMessageId, authorAccountId: OWN_ID }),
});

const live = {
  postedReply: (id: string, seq: number, text: string): RealtimeEvents['MessagePosted.v2'] => ({
    orgId: ORG,
    conversationId: GENERAL.id,
    threadId: THREAD,
    changeSeq: seq,
    epoch: 'e1',
    message: {
      id,
      seq,
      versionSeq: seq,
      kind: 'text',
      clientMessageId: `live-${id}`,
      authorAccountId: OTHER_ID,
      text,
      blocks: paragraph(text),
      createdAt: '2026-11-22T10:25:00Z',
    },
  }),
  summary: (replyCount: number, versionSeq: number): RealtimeEvents['ThreadSummaryChanged'] => ({
    orgId: ORG,
    conversationId: GENERAL.id,
    rootMessageId: 'm-3',
    threadId: THREAD,
    replyCount,
    lastReplyAt: '2026-11-22T10:25:00Z',
    versionSeq,
    changeSeq: versionSeq,
    epoch: 'e1',
  }),
};

describe('Thread summary', () => {
  it('Summary_ForARootWithAThread_ShowsTheReplyCountAndTheLastReply', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();

    const summary = within(rowOf(log, 'message 3')).getByRole('button', { name: /2 replies/ });
    expect(summary).toHaveTextContent(/Last reply/);
    expect(within(rowOf(log, 'message 1')).queryByRole('button', { name: /repl/ })).toBeNull();
  });

  it('Summary_WithOneReply_SaysOneReply', async () => {
    renderWorkspace(fakeApi({}, [message(1), message(3, { thread: { ...THREAD_SUMMARY, replyCount: 1 } })]));
    const log = await openLog();

    expect(within(rowOf(log, 'message 3')).getByRole('button', { name: /1 reply/ })).toBeInTheDocument();
  });

  it('Summary_WhenTheFlagIsOff_IsNotDrawn', async () => {
    flags.threads = false;
    renderWorkspace(fakeApi());
    const log = await openLog();

    expect(within(rowOf(log, 'message 3')).queryByRole('button', { name: /repl/ })).toBeNull();
  });

  it('Summary_OnADeletedRoot_StaysAndOpensTheThread', async () => {
    const roots = channelMessages();
    roots[2] = {
      id: 'm-3',
      seq: 3,
      versionSeq: 9,
      createdAt: '2026-11-22T10:00:00Z',
      deletedAt: '2026-11-22T10:30:00Z',
      clientMessageId: '',
      authorAccountId: '',
      text: '',
      thread: THREAD_SUMMARY,
    };
    renderWorkspace(fakeApi({}, roots));
    const log = await openLog();

    fireEvent.click(within(log).getByRole('button', { name: /2 replies/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });

    await within(panel).findByText('reply 2');
    expect(within(panel).getAllByText('This message was deleted').length).toBeGreaterThan(0);
  });
});

describe('Thread panel', () => {
  it('Panel_WhenTheSummaryIsPressed_ShowsTheRootAndItsReplies', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();

    const panel = await openThread(log);

    expect(within(panel).getByRole('heading', { name: 'Thread' })).toBeInTheDocument();
    expect(within(panel).getByText('# general')).toBeInTheDocument();
    expect(within(panel).getByText('message 3')).toBeInTheDocument();
    expect(within(panel).getByText('reply 1')).toBeInTheDocument();
    expect(within(panel).getByText('2 replies')).toBeInTheDocument();
    expect(within(panel).getByRole('textbox', { name: 'Reply in the thread' })).toBeInTheDocument();
  });

  it('Panel_UntilAThreadIsAsked_IsNotThere', async () => {
    const api = fakeApi();
    renderWorkspace(api);
    await openLog();
    await settle();

    expect(screen.queryByRole('complementary', { name: 'Thread' })).toBeNull();
    expect(api.listMessages).not.toHaveBeenCalledWith(ORG, THREAD, undefined, expect.anything());
  });

  it('Panel_OnEscape_ClosesAndGivesTheFocusBackToTheSummary', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();
    const panel = await openThread(log);
    const summary = within(rowOf(log, 'message 3')).getByRole('button', { name: /2 replies/ });

    fireEvent.keyDown(within(panel).getByRole('button', { name: 'Close thread' }), { key: 'Escape' });

    await waitFor(() => {
      expect(screen.queryByRole('complementary', { name: 'Thread' })).toBeNull();
    });
    expect(summary).toHaveFocus();
  });

  it('Panel_WhenCloseIsPressed_Closes', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(within(panel).getByRole('button', { name: 'Close thread' }));

    expect(screen.queryByRole('complementary', { name: 'Thread' })).toBeNull();
  });

  it('StartThread_OnAMessageWithoutAThread_OpensAnEmptyPanelWithAComposer', async () => {
    const api = fakeApi();
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 1')).findByRole('button', { name: 'Start thread' }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    expect(within(panel).getByText('message 1')).toBeInTheDocument();
    expect(within(panel).getByRole('textbox', { name: 'Reply in the thread' })).toBeInTheDocument();
    expect(within(panel).queryByRole('feed')).toBeNull();
    expect(api.listMessages).not.toHaveBeenCalledWith(ORG, '', undefined, expect.anything());
  });

  it('StartThread_OnAMessageWithAThread_IsCalledOpenThread', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'Open thread' }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findByText('reply 1');
  });

  it('StartThread_WhenTheServerSendsNoKind_DoesNothing', async () => {
    renderWorkspace(fakeApi({}, [message(1), message(2)].map(withoutKind)));
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 1')).findByRole('button', { name: 'Start thread' }));
    await settle();

    expect(screen.queryByRole('complementary', { name: 'Thread' })).toBeNull();
  });

  it('Composer_InThePanel_StartsWithTheFormattingToolbarClosed', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();
    const panel = await openThread(log);

    expect(within(panel).queryByRole('toolbar', { name: 'Formatting' })).toBeNull();
    fireEvent.click(within(panel).getByRole('button', { name: 'Show or hide formatting' }));

    expect(within(panel).getByRole('toolbar', { name: 'Formatting' })).toBeInTheDocument();
  });

  it('Composer_InTheChannel_KeepsItsToolbar', async () => {
    renderWorkspace(fakeApi());
    await openLog();

    expect(screen.getByRole('toolbar', { name: 'Formatting' })).toBeInTheDocument();
  });

  it('Panel_HasNoAccessibilityViolations', async () => {
    renderWorkspace(fakeApi());
    const log = await openLog();
    const panel = await openThread(log);

    const results = await axe.run(panel, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } },
    });

    expect(results.violations).toEqual([]);
  });
});

describe('Replying in a thread', () => {
  it('Reply_WithoutAlsoSend_PostsToTheRepliesRoute', async () => {
    const api = fakeApi({
      reply: vi.fn(() => Promise.resolve(sentReply('r-3', 3, 'my answer', 'x'))),
    });
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    typeIn(panel, 'my answer');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));

    await waitFor(() => {
      expect(api.reply).toHaveBeenCalledTimes(1);
    });
    const call = vi.mocked(api.reply).mock.calls[0];
    expect(call?.slice(0, 3)).toEqual([ORG, GENERAL.id, 'm-3']);
    expect(call?.[3]).toMatchObject({ text: 'my answer', blocks: paragraph('my answer') });
    expect(call?.[3]).not.toHaveProperty('alsoSendToChannel');
    expect(api.sendMessage).not.toHaveBeenCalled();
    expect(await within(threadLog(panel)).findByText('my answer')).toBeInTheDocument();
  });

  it('Reply_WithAlsoSendTicked_AsksForTheReferenceRowAndUnticks', async () => {
    const api = fakeApi({
      reply: vi.fn(() => Promise.resolve(sentReply('r-3', 3, 'for everyone', 'x'))),
    });
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(within(panel).getByRole('checkbox', { name: 'Also send to channel' }));
    typeIn(panel, 'for everyone');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));

    await waitFor(() => {
      expect(api.reply).toHaveBeenCalledTimes(1);
    });
    expect(vi.mocked(api.reply).mock.calls[0]?.[3]).toMatchObject({ alsoSendToChannel: true });
    expect(within(panel).getByRole('checkbox', { name: 'Also send to channel' })).not.toBeChecked();
  });

  it('Reply_WhenItFails_CanBeRetriedWithTheSameClientMessageId', async () => {
    const send = vi
      .fn<MessagingApi['reply']>()
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValue(sentReply('r-3', 3, 'try again', 'x'));
    renderWorkspace(fakeApi({ reply: send }));
    const log = await openLog();
    const panel = await openThread(log);

    typeIn(panel, 'try again');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));
    fireEvent.click(await within(panel).findByRole('button', { name: 'Try again' }));

    await waitFor(() => {
      expect(send).toHaveBeenCalledTimes(2);
    });
    expect(send.mock.calls[1]?.[3].clientMessageId).toBe(send.mock.calls[0]?.[3].clientMessageId);
    await waitFor(() => {
      expect(within(panel).queryByRole('button', { name: 'Try again' })).toBeNull();
    });
  });

  it('Reply_FirstReplyOfARoot_ShowsTheSummaryUnderTheRootAndTheReplyInThePanel', async () => {
    let sent = false;
    const api = fakeApi({
      reply: vi.fn(() => {
        sent = true;
        return Promise.resolve({
          threadId: 't-new',
          created: true,
          message: reply(1, {
            id: 'r-new',
            text: 'first',
            blocks: paragraph('first'),
            authorAccountId: OWN_ID,
          }),
        });
      }),
      listMessages: vi.fn((_org: string, conversationId: string) =>
        Promise.resolve({
          messages:
            conversationId === 't-new'
              ? sent
                ? [
                    reply(1, {
                      id: 'r-new',
                      text: 'first',
                      blocks: paragraph('first'),
                      authorAccountId: OWN_ID,
                    }),
                  ]
                : []
              : channelMessages().toReversed(),
          next: null,
        }),
      ),
    });
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(await hover(rowOf(log, 'message 1')).findByRole('button', { name: 'Start thread' }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    typeIn(panel, 'first');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));

    expect(
      await within(rowOf(log, 'message 1')).findByRole('button', { name: /1 reply/ }),
    ).toBeInTheDocument();
    expect(await within(panel).findByText('first')).toBeInTheDocument();
  });
});

describe('Live thread events', () => {
  it('MessagePostedV2_OfAReply_GoesToTheOpenThreadAndNotToTheChannel', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();
    const panel = await openThread(log);

    realtime.emit('MessagePosted.v2', live.postedReply('r-3', 3, 'a live reply'));

    expect(await within(threadLog(panel)).findByText('a live reply')).toBeInTheDocument();
    expect(within(log).queryByText('a live reply')).toBeNull();
  });

  it('ThreadSummaryChanged_UpdatesTheCountUnderTheRoot', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();

    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));

    expect(
      await within(rowOf(log, 'message 3')).findByRole('button', { name: /3 replies/ }),
    ).toBeInTheDocument();
    // An older event does not take the count back.
    realtime.emit('ThreadSummaryChanged', live.summary(2, 20));
    await settle();
    expect(within(rowOf(log, 'message 3')).getByRole('button', { name: /3 replies/ })).toBeInTheDocument();
  });

  it('MessagePostedV2_OfAPlainMessage_IsAddedOnceWhenItComesTwice', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();
    const message9 = {
      id: 'm-9',
      seq: 9,
      clientMessageId: 'client-9',
      authorAccountId: OTHER_ID,
      text: 'a live post',
      createdAt: '2026-11-22T10:30:00Z',
    };

    const event = {
      orgId: ORG,
      conversationId: GENERAL.id,
      changeSeq: 9,
      epoch: 'e1',
      message: { ...message9, versionSeq: 9, kind: 'text', blocks: paragraph('a live post') },
    };
    realtime.emit('MessagePosted.v2', event);
    realtime.emit('MessagePosted.v2', event);

    expect(await within(log).findAllByText('a live post')).toHaveLength(1);
  });

  it('MessageEdited_OfAReply_ChangesThePanelAndNotTheChannel', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();
    const panel = await openThread(log);

    realtime.emit('MessageEdited', {
      orgId: ORG,
      conversationId: GENERAL.id,
      threadId: THREAD,
      messageId: 'r-1',
      versionSeq: 20,
      changeSeq: 20,
      blocks: paragraph('edited reply'),
      text: 'edited reply',
      editedAt: '2026-11-22T10:40:00Z',
      epoch: 'e1',
    });

    expect(await within(threadLog(panel)).findByText('edited reply')).toBeInTheDocument();
    expect(within(log).queryByText('edited reply')).toBeNull();
  });

  it('MessageDeleted_OfAReply_TurnsItIntoATombstoneInThePanel', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();
    const panel = await openThread(log);

    realtime.emit('MessageDeleted', {
      orgId: ORG,
      conversationId: GENERAL.id,
      threadId: THREAD,
      messageId: 'r-1',
      versionSeq: 20,
      changeSeq: 20,
      epoch: 'e1',
    });

    await waitFor(() => {
      expect(within(threadLog(panel)).queryByText('reply 1')).toBeNull();
    });
    expect(within(threadLog(panel)).getByText('This message was deleted')).toBeInTheDocument();
    expect(within(log).getByText('message 3')).toBeInTheDocument();
  });
});

describe('Reference rows', () => {
  const withReference = () => [
    ...channelMessages(),
    message(5, {
      id: 'ref-1',
      text: 'reply 1',
      blocks: paragraph('reply 1'),
      kind: 'thread_broadcast',
      broadcastOf: { messageId: 'r-1', threadId: THREAD },
    }),
  ];

  it('ReferenceRow_ShowsTheReplyWithALabelThatOpensItsThread', async () => {
    renderWorkspace(fakeApi({}, withReference()));
    const log = await openLog();

    const row = within(log)
      .getAllByText('reply 1')[0]
      ?.closest<HTMLElement>('[role="article"]') as HTMLElement;
    fireEvent.click(within(row).getByRole('button', { name: 'Reply in a thread' }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    expect(await within(panel).findByText('reply 2')).toBeInTheDocument();
    // The root is among the loaded messages: it is shown and can be replied to.
    expect(within(panel).getByText('message 3')).toBeInTheDocument();
    expect(within(panel).getByRole('textbox', { name: 'Reply in the thread' })).toBeInTheDocument();
  });

  it('ReferenceRow_WhenItsRootIsNotLoaded_OffersNoComposer', async () => {
    renderWorkspace(
      fakeApi({}, [
        message(5, {
          id: 'ref-1',
          text: 'reply 1',
          blocks: paragraph('reply 1'),
          kind: 'thread_broadcast',
          broadcastOf: { messageId: 'r-1', threadId: THREAD },
        }),
      ]),
    );
    const log = await openLog();

    fireEvent.click(within(rowOf(log, 'reply 1')).getByRole('button', { name: 'Reply in a thread' }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findAllByText('reply 2');
    expect(within(panel).queryByRole('textbox', { name: 'Reply in the thread' })).toBeNull();
  });

  it('LiveReferenceRow_IsAddedToTheChannelWithItsLabel', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();

    realtime.emit('MessagePosted.v2', {
      orgId: ORG,
      conversationId: GENERAL.id,
      changeSeq: 9,
      epoch: 'e1',
      message: {
        id: 'ref-9',
        seq: 9,
        versionSeq: 9,
        kind: 'thread_broadcast',
        clientMessageId: 'ref-client',
        authorAccountId: OTHER_ID,
        text: 'also in the channel',
        blocks: paragraph('also in the channel'),
        createdAt: '2026-11-22T10:30:00Z',
        broadcastOf: { messageId: 'r-9', threadId: THREAD },
      },
    });

    const row = (await within(log).findByText('also in the channel')).closest<HTMLElement>(
      '[role="article"]',
    );
    expect(within(row as HTMLElement).getByRole('button', { name: 'Reply in a thread' })).toBeInTheDocument();
  });
});

describe('Following a thread', () => {
  it('Follow_ForAPersonWhoReplied_OffersUnfollowAndTheChoiceIsSent', async () => {
    const api = fakeApi();
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(within(panel).getByRole('button', { name: 'Unfollow thread' }));

    await waitFor(() => {
      expect(within(panel).getByRole('button', { name: 'Follow thread' })).toBeInTheDocument();
    });
    expect(api.unfollowThread).toHaveBeenCalledWith(ORG, THREAD);
    fireEvent.click(within(panel).getByRole('button', { name: 'Follow thread' }));
    await waitFor(() => {
      expect(api.followThread).toHaveBeenCalledWith(ORG, THREAD);
    });
  });

  it('Follow_WhenTheServerRefuses_PutsTheButtonBackAndSaysSo', async () => {
    const api = fakeApi({ unfollowThread: vi.fn(() => Promise.reject(new Error('no'))) });
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(within(panel).getByRole('button', { name: 'Unfollow thread' }));

    expect(
      await within(panel).findByText("Couldn't change whether you follow this thread."),
    ).toBeInTheDocument();
    expect(within(panel).getByRole('button', { name: 'Unfollow thread' })).toBeInTheDocument();
  });
});

describe('Thread read state', () => {
  it('Viewing_TheNewestReply_ReportsThePositionOfTheThread', async () => {
    flags.readState = true;
    const api = fakeApi({}, channelMessages(), threadReplies(), true);
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    const observer = FakeIntersectionObserver.instances.find(
      (instance) => instance.options.root === threadLog(panel),
    );
    expect(observer).toBeDefined();
    observer?.show(1, 2);

    await waitFor(
      () => {
        expect(api.putReadState).toHaveBeenCalledWith(ORG, THREAD, {
          mode: 'auto',
          epoch: 'e1',
          lastReadSeq: 2,
          version: 0,
        });
      },
      { timeout: 3000 },
    );
  });
});

describe('Thread read state while another tab shows', () => {
  it('Viewing_TheRepliesWhileTheFilesTabShows_ReportsNothing', async () => {
    flags.readState = true;
    flags.attachments = true;
    const tabs = {
      listFiles: () => Promise.resolve({ items: [], next: null }),
      listLinks: () => Promise.resolve({ items: [], next: null }),
    };
    const api = fakeApi({ tabs }, channelMessages(), threadReplies(), true);
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);
    const observer = FakeIntersectionObserver.instances.find(
      (instance) => instance.options.root === threadLog(panel),
    );

    fireEvent.click(await screen.findByRole('tab', { name: 'Files' }));
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    observer?.show(1, 2);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000);
    });
    vi.useRealTimers();

    expect(api.putReadState).not.toHaveBeenCalledWith(ORG, THREAD, expect.anything());
  });
});

describe('Turkish texts', () => {
  it('Panel_InTurkish_UsesTheDesignTexts', async () => {
    renderWorkspace(fakeApi(), fakeRealtime().client, 'tr');
    const log = await openLog('#general kanalındaki mesajlar', '#general kanalına mesaj yaz');

    const summary = within(rowOf(log, 'message 3')).getByRole('button', { name: /2 yanıt/ });
    fireEvent.click(summary);
    const panel = await screen.findByRole('complementary', { name: 'Thread' });

    expect(within(panel).getByText('# general')).toBeInTheDocument();
    expect(within(panel).getByRole('button', { name: "Thread'i kapat" })).toHaveTextContent('Kapat');
    expect(within(panel).getByRole('checkbox', { name: 'Kanala da gönder' })).toBeInTheDocument();
    expect(within(panel).getByText('Yanıtla…')).toBeInTheDocument();
    expect(within(panel).getByText('2 yanıt')).toBeInTheDocument();
  });

  it('StartThread_InTurkish_IsCalledThreadBaslat', async () => {
    renderWorkspace(fakeApi(), fakeRealtime().client, 'tr');
    const log = await openLog('#general kanalındaki mesajlar', '#general kanalına mesaj yaz');

    expect(await hover(rowOf(log, 'message 1')).findByRole('button', { name: 'Thread başlat' })).toBeTruthy();
  });
});

describe('Following from the summary', () => {
  const rootWith = (following: boolean): Message[] => [
    message(1),
    message(3, { thread: { ...THREAD_SUMMARY, following } }),
  ];

  it('Follow_WhenTheSummaryHasFollowing_ItWinsOverWhatTheClientGuesses', async () => {
    // The person replied in the thread (the guess would be "following"), but the server says they do not follow.
    renderWorkspace(fakeApi({}, rootWith(false)));
    const log = await openLog();
    const panel = await openThread(log);

    expect(within(panel).getByRole('button', { name: 'Follow thread' })).toBeInTheDocument();
    expect(within(panel).queryByRole('button', { name: 'Unfollow thread' })).toBeNull();
  });

  it('Follow_WhenPressed_ShowsAtOnceAndKeepsTheRootsSummaryInStep', async () => {
    const api = fakeApi({}, rootWith(false));
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(within(panel).getByRole('button', { name: 'Follow thread' }));

    await waitFor(() => {
      expect(api.followThread).toHaveBeenCalledWith(ORG, THREAD);
    });
    expect(await within(panel).findByRole('button', { name: 'Unfollow thread' })).toBeInTheDocument();
    // Closed and opened again: the cached root remembers it.
    fireEvent.click(within(panel).getByRole('button', { name: 'Close thread' }));
    const again = await openThread(log);
    expect(within(again).getByRole('button', { name: 'Unfollow thread' })).toBeInTheDocument();
  });

  it('Follow_WhenRefused_PutsTheSummaryBack', async () => {
    const api = fakeApi({ unfollowThread: vi.fn(() => Promise.reject(new Error('no'))) }, rootWith(true));
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(within(panel).getByRole('button', { name: 'Unfollow thread' }));

    expect(
      await within(panel).findByText("Couldn't change whether you follow this thread."),
    ).toBeInTheDocument();
    expect(within(panel).getByRole('button', { name: 'Unfollow thread' })).toBeInTheDocument();
  });

  it('ThreadSummaryChanged_KeepsWhatTheRootSaidAboutFollowing', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({}, rootWith(true)), realtime.client);
    const log = await openLog();

    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    await within(rowOf(log, 'message 3')).findByRole('button', { name: /3 replies/ });
    fireEvent.click(within(rowOf(log, 'message 3')).getByRole('button', { name: /3 replies/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });

    expect(within(panel).getByRole('button', { name: 'Unfollow thread' })).toBeInTheDocument();
  });
});

describe('Opening a thread from a reference row with the root named', () => {
  const reference = message(5, {
    id: 'ref-1',
    text: 'reply 1',
    blocks: paragraph('reply 1'),
    kind: 'thread_broadcast',
    broadcastOf: { messageId: 'r-1', threadId: THREAD, rootMessageId: 'm-3' },
  });
  const apiWithFarRoot = () =>
    fakeApi({
      listMessages: vi.fn((_org: string, conversationId: string, cursor: unknown) =>
        Promise.resolve({
          messages:
            conversationId === THREAD
              ? threadReplies().toReversed()
              : cursor !== undefined && typeof cursor === 'object' && cursor !== null && 'around' in cursor
                ? channelMessages().toReversed()
                : [reference],
          next: null,
        }),
      ),
    });

  it('ReferenceRow_WhenTheRootIsNotLoaded_ReadsItAroundItsIdAndOffersTheComposer', async () => {
    const api = apiWithFarRoot();
    renderWorkspace(api);
    const log = await openLog();

    fireEvent.click(within(rowOf(log, 'reply 1')).getByRole('button', { name: 'Reply in a thread' }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    expect(await within(panel).findByText('message 3')).toBeInTheDocument();
    expect(await within(panel).findByRole('textbox', { name: 'Reply in the thread' })).toBeInTheDocument();
    expect(api.listMessages).toHaveBeenCalledWith(ORG, GENERAL.id, { around: 'm-3' }, expect.anything());
  });
});

describe('A root read on its own', () => {
  it('ThreadSummaryChanged_ForARootOutsideTheChannelCache_UpdatesThePanelsCopy', async () => {
    const realtime = fakeRealtime();
    const reference = message(5, {
      id: 'ref-1',
      text: 'reply 1',
      blocks: paragraph('reply 1'),
      kind: 'thread_broadcast',
      broadcastOf: { messageId: 'r-1', threadId: THREAD, rootMessageId: 'm-3' },
    });
    const api = fakeApi({
      listMessages: vi.fn((_org: string, conversationId: string, cursor: unknown) =>
        Promise.resolve({
          messages:
            conversationId === THREAD
              ? threadReplies().toReversed()
              : typeof cursor === 'object' && cursor !== null && 'around' in cursor
                ? channelMessages().toReversed()
                : [reference],
          next: null,
        }),
      ),
    });
    renderWorkspace(api, realtime.client);
    const log = await openLog();
    fireEvent.click(within(rowOf(log, 'reply 1')).getByRole('button', { name: 'Reply in a thread' }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findByText('message 3');
    expect(within(panel).getByText('2 replies')).toBeInTheDocument();

    realtime.emit('ThreadSummaryChanged', live.summary(1234, 30));

    expect(await within(panel).findByText('1,234 replies')).toBeInTheDocument();
  });
});

describe('Rows of the channel are not drawn again by thread events', () => {
  it('ThreadSummaryChanged_OfOneRoot_DrawsOnlyThatRowAgain', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();
    await settle();
    drawn.bodies.length = 0;

    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    await within(rowOf(log, 'message 3')).findByRole('button', { name: /3 replies/ });
    await settle();

    expect(drawn.bodies).not.toContain('message 1');
    expect(drawn.bodies).not.toContain('message 4');
    expect(drawn.bodies).toContain('message 3');
  });

  it('MessageEdited_OfAReply_DrawsNoRowOfTheChannelAgain', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi(), realtime.client);
    const log = await openLog();
    const panel = await openThread(log);
    await settle();
    drawn.bodies.length = 0;

    realtime.emit('MessageEdited', {
      orgId: ORG,
      conversationId: GENERAL.id,
      threadId: THREAD,
      messageId: 'r-1',
      versionSeq: 20,
      changeSeq: 20,
      blocks: paragraph('edited reply'),
      text: 'edited reply',
      editedAt: '2026-11-22T10:40:00Z',
      epoch: 'e1',
    });
    await within(threadLog(panel)).findByText('edited reply');
    await settle();

    expect(drawn.bodies).not.toContain('message 1');
    expect(drawn.bodies).not.toContain('message 4');
  });
});

describe('Counting an own reply at once', () => {
  it('Reply_Created201_CountsOneMoreOnTheRootAndMovesTheLastReplyTime', async () => {
    const api = fakeApi({ reply: vi.fn(() => Promise.resolve(sentReply('r-3', 3, 'one more', 'x'))) });
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    typeIn(panel, 'one more');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));

    expect(
      await within(rowOf(log, 'message 3')).findByRole('button', { name: /3 replies/ }),
    ).toBeInTheDocument();
  });

  it('Reply_RepeatAnswered200_ChangesNothingOnTheRoot', async () => {
    const api = fakeApi({
      reply: vi.fn(() => Promise.resolve({ ...sentReply('r-3', 3, 'again', 'x'), created: false })),
    });
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    typeIn(panel, 'again');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));
    await waitFor(() => {
      expect(api.reply).toHaveBeenCalled();
    });
    await settle();

    expect(within(rowOf(log, 'message 3')).getByRole('button', { name: /2 replies/ })).toBeInTheDocument();
  });

  it('ThreadSummaryChanged_AfterTheOwnReplyWasCounted_SetsTheExactCountWithoutCountingTwice', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi({ reply: vi.fn(() => Promise.resolve(sentReply('r-3', 3, 'one more', 'x'))) });
    renderWorkspace(api, realtime.client);
    const log = await openLog();
    const panel = await openThread(log);

    typeIn(panel, 'one more');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));
    await within(rowOf(log, 'message 3')).findByRole('button', { name: /3 replies/ });
    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    await settle();

    expect(within(rowOf(log, 'message 3')).getByRole('button', { name: /3 replies/ })).toBeInTheDocument();
  });

  it('ThreadSummaryChanged_BeforeTheAnswer_IsNotCountedAgainByTheAnswer', async () => {
    const realtime = fakeRealtime();
    let answer: (value: SentReply) => void = () => undefined;
    const api = fakeApi({
      reply: vi.fn(
        () =>
          new Promise<SentReply>((resolve) => {
            answer = resolve;
          }),
      ),
    });
    renderWorkspace(api, realtime.client);
    const log = await openLog();
    const panel = await openThread(log);

    typeIn(panel, 'one more');
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));
    await waitFor(() => {
      expect(api.reply).toHaveBeenCalled();
    });
    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    await within(rowOf(log, 'message 3')).findByRole('button', { name: /3 replies/ });
    await act(async () => {
      answer(sentReply('r-3', 3, 'one more', 'x'));
      await Promise.resolve();
    });
    await settle();

    expect(within(rowOf(log, 'message 3')).getByRole('button', { name: /3 replies/ })).toBeInTheDocument();
  });
});

describe('Actions on replies', () => {
  const CAN_PIN = { listMyPermissions: () => Promise.resolve(['messages.pin']) };
  const withActions = (): Message[] => [
    reply(1, {
      pinned: null,
      reactions: [{ emoji: '👍', count: 1, reactedByMe: false, sample: [OTHER_ID] }],
    }),
    reply(2, { pinned: null, reactions: [] }),
  ];

  it('React_OnAReply_SendsTheReactionForTheReplyAndShowsItInThePanel', async () => {
    flags.actions = true;
    const api = fakeApi(CAN_PIN, channelMessages(), withActions());
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);

    fireEvent.click(await within(panel).findByRole('button', { name: /👍/ }));

    await waitFor(() => {
      expect(api.addReaction).toHaveBeenCalledWith(ORG, 'r-1', '👍');
    });
    expect(within(log).queryByRole('button', { name: /👍/ })).toBeNull();
  });

  it('Pin_OnAReply_PinsThatReplyAndMarksItInThePanel', async () => {
    flags.actions = true;
    const api = fakeApi(CAN_PIN, channelMessages(), withActions());
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);
    const row = within(panel).getByText('reply 1').closest<HTMLElement>('[role="article"]') as HTMLElement;

    fireEvent.click(await hover(row).findByRole('button', { name: 'Pin' }));

    await waitFor(() => {
      expect(api.pinMessage).toHaveBeenCalledWith(ORG, 'r-1');
    });
    expect(await within(row).findByText('Pinned')).toBeInTheDocument();
  });

  it('Delete_OnOwnReply_DeletesThatReplyAndLeavesATombstoneInThePanel', async () => {
    flags.actions = true;
    const api = fakeApi(CAN_PIN, channelMessages(), withActions());
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);
    const row = within(panel).getByText('reply 2').closest<HTMLElement>('[role="article"]') as HTMLElement;

    fireEvent.click(await hover(row).findByRole('button', { name: 'More' }));
    fireEvent.click(await within(row).findByRole('menuitem', { name: 'Delete message' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));

    await waitFor(() => {
      expect(api.deleteMessage).toHaveBeenCalledExactlyOnceWith(ORG, 'r-2');
    });
    await waitFor(() => {
      expect(within(threadLog(panel)).getByText('This message was deleted')).toBeInTheDocument();
    });
    expect(within(log).getByText('message 3')).toBeInTheDocument();
  });

  it('Edit_OnOwnReply_OffersTheEditorInThePanel', async () => {
    flags.actions = true;
    const api = fakeApi(CAN_PIN, channelMessages(), withActions());
    renderWorkspace(api);
    const log = await openLog();
    const panel = await openThread(log);
    const row = within(panel).getByText('reply 2').closest<HTMLElement>('[role="article"]') as HTMLElement;

    fireEvent.click(await hover(row).findByRole('button', { name: 'More' }));

    expect(await within(row).findByRole('menuitem', { name: 'Edit message' })).toBeInTheDocument();
  });
});

describe('Reference rows in the channel', () => {
  const own = (extra: Partial<Message> = {}): Message =>
    message(5, {
      id: 'ref-2',
      authorAccountId: OWN_ID,
      text: 'reply 2',
      blocks: paragraph('reply 2'),
      kind: 'thread_broadcast',
      broadcastOf: { messageId: 'r-2', threadId: THREAD },
      pinned: null,
      ...extra,
    });

  it('Edit_OfAReferenceRow_ShowsTheNewTextOnTheRowAndInTheThread', async () => {
    flags.actions = true;
    const editMessage = vi.fn((_org: string, _id: string, blocks: Block[]) =>
      Promise.resolve(
        reply(2, { text: 'better text', blocks, versionSeq: 20, editedAt: '2026-11-22T10:30:00Z' }),
      ),
    );
    const api = fakeApi({ editMessage }, [...channelMessages(), own()]);
    renderWorkspace(api);
    const log = await openLog();
    // The thread was open once, so its replies are cached.
    const panel = await openThread(log);
    fireEvent.click(within(panel).getByRole('button', { name: 'Close thread' }));

    const row = rowOf(log, 'reply 2');
    fireEvent.click(await hover(row).findByRole('button', { name: 'More' }));
    fireEvent.click(await within(row).findByRole('menuitem', { name: 'Edit message' }));
    const input = await screen.findByRole<WithEditor>('textbox', { name: 'Edit message' });
    act(() => {
      (input.__lexicalEditor as LexicalEditor).update(
        () => {
          $writeBlocks(paragraph('better text'));
        },
        { discrete: true },
      );
    });
    fireEvent.keyDown(input, { key: 'Enter' });

    await waitFor(() => {
      expect(editMessage).toHaveBeenCalledExactlyOnceWith(ORG, 'ref-2', paragraph('better text'));
    });
    expect(await within(log).findByText('better text')).toBeInTheDocument();
    fireEvent.click(within(rowOf(log, 'message 3')).getByRole('button', { name: /2 replies/ }));
    const again = await screen.findByRole('complementary', { name: 'Thread' });
    expect(await within(threadLog(again)).findByText('better text')).toBeInTheDocument();
  });

  it('PinChanged_OfAReferenceRow_MarksTheRowButNotTheChannelsPinsList', async () => {
    flags.actions = true;
    const realtime = fakeRealtime();
    const roots = [...channelMessages().map((item) => ({ ...item, pinned: null })), own()];
    const api = fakeApi({}, roots);
    renderWorkspace(api, realtime.client);
    const log = await openLog();
    fireEvent.click(screen.getByRole('button', { name: /Pinned/ }));
    await screen.findByText('Nothing is pinned in this channel yet.');
    const reads = vi.mocked(api.listPins).mock.calls.length;

    realtime.emit('PinChanged', {
      orgId: ORG,
      conversationId: GENERAL.id,
      messageId: 'ref-2',
      versionSeq: 40,
      changeSeq: 40,
      pinned: { by: OTHER_ID, at: '2026-11-25T12:00:00Z' },
      epoch: 'e1',
    });

    expect(await within(rowOf(log, 'reply 2')).findByText('Pinned')).toBeInTheDocument();
    await settle();
    expect(screen.getByText('Nothing is pinned in this channel yet.')).toBeInTheDocument();
    expect(vi.mocked(api.listPins).mock.calls.length).toBe(reads);
  });
});

describe('Escape inside the panel', () => {
  it('Escape_WhileTheEmojiPickerIsOpen_ClosesOnlyThePicker', async () => {
    flags.actions = true;
    renderWorkspace(
      fakeApi({}, channelMessages(), [reply(1, { reactions: [] }), reply(2, { reactions: [] })]),
    );
    const log = await openLog();
    const panel = await openThread(log);
    const row = within(panel).getByText('reply 1').closest<HTMLElement>('[role="article"]') as HTMLElement;

    fireEvent.click(await hover(row).findByRole('button', { name: 'Add reaction' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add reaction' });
    fireEvent.keyDown(await within(dialog).findByRole('group'), { key: 'Escape' });

    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'Add reaction' })).toBeNull();
    });
    expect(screen.getByRole('complementary', { name: 'Thread' })).toBeInTheDocument();
  });
});

describe('Followed threads', () => {
  const followed = (id: string, extra: Partial<FollowedThread> = {}, unreadCount = 2): FollowedThread => ({
    threadId: id,
    conversationId: GENERAL.id,
    rootMessageId: 'm-3',
    replyCount: 2,
    lastReplyAt: LAST_REPLY_AT,
    readState: { lastReadSeq: 0, version: 0, unreadCount },
    ...extra,
  });
  const answers =
    (all: FollowedThread[], onlyUnread = (item: FollowedThread) => item.readState.unreadCount > 0) =>
    (_org: string, options: { after?: string | undefined; unread?: boolean; limit?: number }) =>
      Promise.resolve<FollowedThreadPage>({
        threads: options.unread ? all.filter(onlyUnread) : all,
        next: null,
      });
  // The entry is a button once the server has answered; until then it is the placeholder (disabled).
  const entry = () =>
    waitFor(() => {
      const button = screen.getByRole('button', { name: /^Threads/ });
      expect(button).not.toHaveAttribute('aria-disabled');
      return button;
    });
  const openView = async () => {
    fireEvent.click(await entry());
    return screen.findByRole('region', { name: /Threads/ });
  };
  const waitList = () =>
    waitFor(() => {
      expect(screen.queryByText('Loading…')).toBeNull();
    });

  it('Entry_WhenTheServerHasThreads_IsAButtonAndNotMarkedWithoutUnread', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD, {}, 0)])) }));
    await openLog();

    const button = await entry();
    expect(button).not.toHaveAttribute('aria-disabled');
    expect(within(button).queryByText('Unread threads')).toBeNull();
  });

  it('Entry_WhenTheServerHasThreadsOff_StaysAPlaceholder', async () => {
    renderWorkspace(
      fakeApi({
        listFollowedThreads: vi.fn(() => Promise.reject(new ApiError(404, 'messaging.threads_unavailable'))),
      }),
    );
    await openLog();
    await settle();

    expect(screen.getByRole('button', { name: 'Threads' })).toHaveAttribute('aria-disabled', 'true');
  });

  it('Entry_WithAnUnreadThread_ShowsTheMarkerFromOneSmallRead', async () => {
    const list = vi.fn(answers([followed(THREAD)]));
    renderWorkspace(fakeApi({ listFollowedThreads: list }));
    await openLog();

    expect(await within(await entry()).findByText('Unread threads')).toBeInTheDocument();
    expect(list).toHaveBeenCalledWith(ORG, { unread: true, limit: 1 }, expect.anything());
  });

  it('Marker_WhenALiveEventBringsAnUnreadReply_AppearsAfterTheDebounce', async () => {
    const realtime = fakeRealtime();
    let items: FollowedThread[] = [];
    const list = vi.fn(
      (org: string, options: { after?: string | undefined; unread?: boolean; limit?: number }) =>
        answers(items)(org, options),
    );
    renderWorkspace(fakeApi({ listFollowedThreads: list }), realtime.client);
    await openLog();
    const button = await entry();
    expect(within(button).queryByText('Unread threads')).toBeNull();

    items = [followed(THREAD)];
    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    realtime.emit('MessagePosted.v2', live.postedReply('r-3', 3, 'one more'));

    expect(
      await within(button).findByText('Unread threads', undefined, { timeout: 4000 }),
    ).toBeInTheDocument();
    // The two events made one read of the marker (plus the first one).
    expect(list.mock.calls.filter(([, options]) => options.limit === 1)).toHaveLength(2);
    expect(THREADS_REFRESH_DELAY_MS).toBeLessThan(4000);
  });

  it('View_ListsTheThreadsWithTheirRootCountsAndUnread', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }));
    await openLog();

    const view = await openView();

    const item = await within(view).findByRole('button', { name: /message 3/ });
    expect(item).toHaveTextContent('# general');
    expect(item).toHaveTextContent('Veli Yilmaz');
    expect(item).toHaveTextContent('2 replies');
    expect(item).toHaveTextContent('Last reply');
    expect(item).toHaveTextContent('2 unread messages');
    expect(within(await entry()).getByText('Unread threads')).toBeInTheDocument();
  });

  it('View_CapsTheUnreadBadgeAt99Plus', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD, {}, 100)])) }));
    await openLog();

    const view = await openView();

    expect(await within(view).findByText('99+')).toBeInTheDocument();
  });

  it('View_WhenTheRootIsNotLoaded_ReadsJustThatMessage', async () => {
    const api = fakeApi({
      listFollowedThreads: vi.fn(answers([followed(THREAD, { conversationId: 'c-other' })])),
    });
    renderWorkspace(api);
    await openLog();

    const view = await openView();

    expect(await within(view).findByText('message 3')).toBeInTheDocument();
    expect(api.listMessages).toHaveBeenCalledWith(
      ORG,
      'c-other',
      { around: 'm-3', limit: 1 },
      expect.anything(),
    );
  });

  it('View_UnreadFilter_AsksTheServerForUnreadOnly', async () => {
    const list = vi.fn(
      answers([followed('t-a', { rootMessageId: 'm-3' }, 0), followed(THREAD, { rootMessageId: 'm-1' }, 3)]),
    );
    renderWorkspace(fakeApi({ listFollowedThreads: list }));
    await openLog();
    const view = await openView();
    await within(view).findByText('message 1');
    expect(within(view).getByText('message 3')).toBeInTheDocument();

    fireEvent.click(within(view).getByRole('button', { name: 'Unread' }));

    expect(await within(view).findByText('message 1')).toBeInTheDocument();
    expect(within(view).queryByText('message 3')).toBeNull();
    expect(list).toHaveBeenCalledWith(ORG, { after: undefined, unread: true }, expect.anything());
    expect(within(view).getByRole('button', { name: 'Unread' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('View_Scrolled_ReadsTheNextPageWithTheCursor', async () => {
    const list = vi.fn((_org: string, options: { after?: string | undefined; limit?: number }) => {
      if (options.limit === 1) return Promise.resolve({ threads: [], next: null });
      return Promise.resolve<FollowedThreadPage>(
        options.after === 'cursor-1'
          ? { threads: [followed('t-b', { rootMessageId: 'm-1' })], next: null }
          : { threads: [followed('t-a', { rootMessageId: 'm-3' })], next: 'cursor-1' },
      );
    });
    renderWorkspace(fakeApi({ listFollowedThreads: list }));
    await openLog();
    const view = await openView();

    expect(await within(view).findByText('message 1')).toBeInTheDocument();
    expect(list).toHaveBeenCalledWith(ORG, { after: 'cursor-1', unread: false }, expect.anything());
    expect(within(view).getByText('message 3')).toBeInTheDocument();
  });

  it('View_WithoutThreads_SaysSoForBothFilters', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([])) }));
    await openLog();
    const view = await openView();

    expect(await within(view).findByText("You aren't following any threads yet.")).toBeInTheDocument();
    fireEvent.click(within(view).getByRole('button', { name: 'Unread' }));

    expect(await within(view).findByText('No threads with unread replies.')).toBeInTheDocument();
  });

  it('View_WhenTheReadFails_ShowsAnErrorAndCanTryAgain', async () => {
    const list = vi
      .fn<MessagingApi['listFollowedThreads']>()
      .mockResolvedValueOnce({ threads: [], next: null })
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValue({ threads: [followed(THREAD)], next: null });
    renderWorkspace(fakeApi({ listFollowedThreads: list }));
    await openLog();
    const view = await openView();

    expect(await within(view).findByText("Couldn't load your threads.")).toBeInTheDocument();
    fireEvent.click(within(view).getByRole('button', { name: 'Try again' }));

    expect(await within(view).findByText('message 3')).toBeInTheDocument();
  });

  it('View_HasNoAccessibilityViolations', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }));
    await openLog();
    const view = await openView();
    await within(view).findByText('message 3');
    await waitList();

    const results = await axe.run(view, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } },
    });

    expect(results.violations).toEqual([]);
  });

  it('Item_WhenPressed_OpensItsConversationWithTheThreadPanel', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }));
    await openLog();
    const view = await openView();

    fireEvent.click(await within(view).findByRole('button', { name: /message 3/ }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    expect(await within(panel).findByText('reply 2')).toBeInTheDocument();
    expect(within(panel).getByText('message 3')).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: /Threads/ })).toBeNull();
  });

  it('Item_WhenPressed_StartsThePanelsReadingFromThePositionTheListKnows', async () => {
    flags.readState = true;
    const api = fakeApi(
      {
        listFollowedThreads: vi.fn(
          answers([followed(THREAD, { readState: { lastReadSeq: 1, version: 3, unreadCount: 1 } })]),
        ),
      },
      channelMessages(),
      threadReplies(),
      true,
    );
    renderWorkspace(api);
    await openLog();
    const view = await openView();

    fireEvent.click(await within(view).findByRole('button', { name: /message 3/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findByText('reply 2');
    const observer = FakeIntersectionObserver.instances.find(
      (instance) => instance.options.root === threadLog(panel),
    );
    observer?.show(1, 2);

    await waitFor(
      () => {
        expect(api.putReadState).toHaveBeenCalledWith(ORG, THREAD, {
          mode: 'auto',
          epoch: 'e1',
          lastReadSeq: 2,
          version: 3,
        });
      },
      { timeout: 3000 },
    );
  });

  const lateRoots = (extra: Partial<MessagingApi> = {}) => fakeApi(extra);

  it('Entry_BeforeTheFirstAnswer_IsThePlaceholder', async () => {
    renderWorkspace(
      fakeApi({ listFollowedThreads: vi.fn(() => new Promise<FollowedThreadPage>(() => undefined)) }),
    );
    await openLog();
    await settle();

    expect(screen.getByRole('button', { name: 'Threads' })).toHaveAttribute('aria-disabled', 'true');
  });

  it('Entry_AfterThreadsAreOff_IsNeverReadAgainByLiveEvents', async () => {
    const realtime = fakeRealtime();
    const list = vi.fn(() => Promise.reject(new ApiError(404, 'messaging.threads_unavailable')));
    renderWorkspace(fakeApi({ listFollowedThreads: list }), realtime.client);
    await openLog();
    await settle();

    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    realtime.emit('MessagePosted.v2', live.postedReply('r-3', 3, 'one more'));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, THREADS_REFRESH_DELAY_MS + 300));
    });

    expect(list).toHaveBeenCalledTimes(1);
  });

  it('Marker_ABurstOfTwentyEvents_MakesOneRead', async () => {
    const realtime = fakeRealtime();
    const list = vi.fn(answers([followed(THREAD, {}, 0)]));
    renderWorkspace(fakeApi({ listFollowedThreads: list }), realtime.client);
    await openLog();
    await entry();

    for (let at = 0; at < 10; at += 1) {
      realtime.emit('ThreadSummaryChanged', live.summary(3 + at, 30 + at));
      realtime.emit('MessagePosted.v2', live.postedReply(`r-${String(at + 10)}`, at + 10, 'x'));
    }
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, THREADS_REFRESH_DELAY_MS + 300));
    });

    expect(list.mock.calls.filter(([, options]) => options.limit === 1)).toHaveLength(2);
  });

  it('Marker_ForAThreadTheRootSaysIsNotFollowed_IsNotReadAgain', async () => {
    const realtime = fakeRealtime();
    const list = vi.fn(answers([]));
    renderWorkspace(
      fakeApi({ listFollowedThreads: list }, [
        message(1),
        message(3, { thread: { ...THREAD_SUMMARY, following: false } }),
      ]),
      realtime.client,
    );
    await openLog();
    await entry();

    realtime.emit('ThreadSummaryChanged', live.summary(3, 30));
    realtime.emit('MessagePosted.v2', live.postedReply('r-3', 3, 'one more'));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, THREADS_REFRESH_DELAY_MS + 300));
    });

    expect(list).toHaveBeenCalledTimes(1);
  });

  it('Item_PreviewOfARoot_FollowsItsLiveEditAndDelete', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }), realtime.client);
    await openLog();
    const view = await openView();
    await within(view).findByText('message 3');

    realtime.emit('MessageEdited', {
      orgId: ORG,
      conversationId: GENERAL.id,
      messageId: 'm-3',
      versionSeq: 50,
      changeSeq: 50,
      blocks: paragraph('rewritten root'),
      text: 'rewritten root',
      editedAt: '2026-11-22T11:00:00Z',
      epoch: 'e1',
    });
    expect(await within(view).findByText('rewritten root')).toBeInTheDocument();

    realtime.emit('MessageDeleted', {
      orgId: ORG,
      conversationId: GENERAL.id,
      messageId: 'm-3',
      versionSeq: 60,
      changeSeq: 60,
      epoch: 'e1',
    });
    expect(await within(view).findByText('This message was deleted')).toBeInTheDocument();
    expect(within(view).queryByText('rewritten root')).toBeNull();
  });

  it('View_WhenTheConversationIsLost_DropsItsThreads', async () => {
    const realtime = fakeRealtime();
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }), realtime.client);
    await openLog();
    const view = await openView();
    await within(view).findByText('message 3');

    realtime.emit('MembershipChanged', { orgId: ORG, conversationId: GENERAL.id, change: 'removed' });

    expect(await within(view).findByText("You aren't following any threads yet.")).toBeInTheDocument();
    expect(within(view).queryByText('message 3')).toBeNull();
  });

  it('View_RootsFromOtherConversations_AreReadThreeAtATime', async () => {
    let running = 0;
    let most = 0;
    const releases: (() => void)[] = [];
    const base = lateRoots();
    const api = lateRoots({
      listFollowedThreads: vi.fn(
        answers(
          [1, 2, 3, 4, 5].map((at) =>
            followed(`t-${String(at)}`, { conversationId: 'c-other', rootMessageId: `x-${String(at)}` }),
          ),
        ),
      ),
      listMessages: vi.fn(
        (org: string, conversationId: string, cursor: MessageCursor, signal?: AbortSignal) => {
          if (conversationId !== 'c-other' || cursor === undefined || !('around' in cursor)) {
            return base.listMessages(org, conversationId, cursor, signal);
          }

          const id = cursor.around;
          running += 1;
          most = Math.max(most, running);
          return new Promise<MessagePage>((resolve) => {
            releases.push(() => {
              running -= 1;
              resolve({
                messages: [message(1, { id, text: `root ${id}`, blocks: paragraph(`root ${id}`) })],
                next: null,
              });
            });
          });
        },
      ),
    });
    renderWorkspace(api);
    await openLog();
    const view = await openView();

    await waitFor(() => {
      expect(releases).toHaveLength(3);
    });
    await settle();
    expect(releases).toHaveLength(3);
    act(() => {
      releases[0]?.();
    });
    await waitFor(() => {
      expect(releases).toHaveLength(4);
    });
    act(() => {
      for (const release of releases.slice(1)) release();
    });
    await waitFor(() => {
      expect(releases).toHaveLength(5);
    });
    act(() => {
      releases[4]?.();
    });
    expect(await within(view).findByText('root x-5')).toBeInTheDocument();
    expect(most).toBe(3);
  });

  it('View_WhenTheNextPageFails_OffersToTryAgain', async () => {
    const list = vi
      .fn<MessagingApi['listFollowedThreads']>()
      .mockResolvedValueOnce({ threads: [], next: null })
      .mockResolvedValueOnce({ threads: [followed('t-a', { rootMessageId: 'm-3' })], next: 'cursor-1' })
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValue({ threads: [followed('t-b', { rootMessageId: 'm-1' })], next: null });
    renderWorkspace(fakeApi({ listFollowedThreads: list }));
    await openLog();
    const view = await openView();

    expect(await within(view).findByText("Couldn't load your threads.")).toBeInTheDocument();
    expect(within(view).getByText('message 3')).toBeInTheDocument();
    fireEvent.click(within(view).getByRole('button', { name: 'Try again' }));

    expect(await within(view).findByText('message 1')).toBeInTheDocument();
  });

  it('View_Items_SayWhereTheyAreInTheList', async () => {
    renderWorkspace(
      fakeApi({
        listFollowedThreads: vi.fn(answers([followed('t-a'), followed('t-b', { rootMessageId: 'm-1' })])),
      }),
    );
    await openLog();
    const view = await openView();

    const items = await within(view).findAllByRole('listitem');
    expect(items[0]).toHaveAttribute('aria-posinset', '1');
    expect(items[1]).toHaveAttribute('aria-posinset', '2');
    expect(items[0]).toHaveAttribute('aria-setsize', '2');
  });

  it('Item_OfAConversationTheSidebarDoesNotList_IsNamedThreadWithoutAHash', async () => {
    renderWorkspace(
      fakeApi({
        listFollowedThreads: vi.fn(answers([followed(THREAD, { conversationId: 'c-other' })])),
      }),
    );
    await openLog();
    const view = await openView();

    const item = await within(view).findByRole('button', { name: /message 3/ });
    expect(item).toHaveTextContent('Thread');
    expect(item).not.toHaveTextContent('#');
  });

  it('Item_OfAConversationTheSidebarDoesNotList_OpensItWithTheFocusInThePanel', async () => {
    renderWorkspace(
      fakeApi({
        listFollowedThreads: vi.fn(answers([followed(THREAD, { conversationId: 'c-other' })])),
      }),
    );
    await openLog();
    const view = await openView();

    fireEvent.click(await within(view).findByRole('button', { name: /message 3/ }));

    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findByText('reply 2');
    expect(within(panel).getByRole('button', { name: 'Close thread' })).toHaveFocus();
  });

  it('Panel_OpenedFromTheList_ReturnsTheFocusToTheRootsSummaryWhenClosed', async () => {
    renderWorkspace(fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }));
    await openLog();
    const view = await openView();
    fireEvent.click(await within(view).findByRole('button', { name: /message 3/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findByText('reply 2');

    fireEvent.keyDown(within(panel).getByRole('button', { name: 'Close thread' }), { key: 'Escape' });

    const log = await openLog();
    await waitFor(() => {
      expect(within(rowOf(log, 'message 3')).getByRole('button', { name: /2 replies/ })).toHaveFocus();
    });
  });

  it('Entry_InTurkish_UsesTheDesignTexts', async () => {
    renderWorkspace(
      fakeApi({ listFollowedThreads: vi.fn(answers([followed(THREAD)])) }),
      fakeRealtime().client,
      'tr',
    );
    await openLog('#general kanalındaki mesajlar', '#general kanalına mesaj yaz');

    fireEvent.click(await screen.findByRole('button', { name: /^Thread'ler/ }));
    const view = await screen.findByRole('region', { name: /Thread'ler/ });

    expect(within(view).getByRole('button', { name: 'Tümü' })).toBeInTheDocument();
    expect(within(view).getByRole('button', { name: 'Okunmamış' })).toBeInTheDocument();
    expect(await within(view).findByText('2 yanıt')).toBeInTheDocument();
  });
});
