import 'fake-indexeddb/auto';
import { QueryClient, QueryClientProvider, QueryObserver } from '@tanstack/react-query';
import { renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { IDBFactory } from 'fake-indexeddb';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Channel, Message, MessagingApi } from '../api';
import {
  conversationsKey,
  messagesKey,
  useChannelMessages,
  type ConversationPages,
  type MessagePages,
} from '../queries';
import {
  closeCaches,
  openCache,
  readMeta,
  scopeOf,
  writeList,
  writeMeta,
  type SyncStore,
} from '../sync/cache';
import { createSyncEngine, type SyncEngine } from '../sync/engine';
import { seedMessages, watchAndPersist } from '../sync/view-cache';
import type { DeltaPage, SyncConversation } from '../sync/types';
import { applyBoundaries } from './boundary-sync';
import { blankPossiblyHidden, hasNoVisibleMessages, withoutHiddenBelow } from './boundary';
import { copyPossiblyHidden, cutAtFloor, floorOf, forgetFloors, hideBelow, setFloor } from './floors';

// The client side of the plan's history boundary: what is dropped from the screen and the device cache when a sync
// carries a boundary, what is read again when it moves back, and the states of a conversation list row.

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return { config: { ...original.config, planLimitsEnabled: true } };
});

const ORG = 'org-1';
const SCOPE = scopeOf('cell-1', ORG);
const ACCOUNT = 'account-1';
const boundary = (visibleFromSeq: number) => ({
  visibleFrom: '2026-11-27T10:00:00Z',
  visibleFromSeq,
  reason: 'plan',
});
const message = (seq: number): Message => ({
  id: `m${String(seq)}`,
  seq,
  versionSeq: seq,
  clientMessageId: '',
  authorAccountId: 'a',
  text: `text ${String(seq)}`,
  createdAt: '2026-12-01T10:00:00Z',
});
const channel = (id: string, extra: Partial<Channel> = {}): Channel => ({
  id,
  name: id,
  createdAt: '2026-12-01T10:00:00Z',
  ...extra,
});
const conv = (id: string, extra: Partial<SyncConversation> = {}): SyncConversation => ({
  conversationId: id,
  kind: 'public_channel',
  changeSeq: 4,
  lastMessageSeq: 4,
  archived: false,
  ...extra,
});
const delta = (conversations: SyncConversation[], cursor = 'cur-2'): DeltaPage => ({
  epoch: 'e1',
  activity: [],
  conversations,
  next: null,
  cursor,
  pending: false,
  degraded: false,
});

let store: SyncStore;
let queryClient: QueryClient;
let engine: SyncEngine | undefined;
let syncDelta: ReturnType<typeof vi.fn<MessagingApi['syncDelta']>>;

/** Two conversations, each with messages 1 to 4 cached on screen and on the device. */
async function prime() {
  await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'cur-1' });
  for (const id of ['a', 'b']) await store.putPage(SCOPE, id, [1, 2, 3, 4].map(message));
  await writeMeta(store, SCOPE, {
    a: { changeSeq: 4, lastMessageSeq: 4, synced: 4 },
    b: { changeSeq: 4, lastMessageSeq: 4, synced: 4 },
  });
  await writeList(store, SCOPE, { conversations: [channel('a'), channel('b')], complete: true, epoch: 'e1' });
  queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
    pages: [{ conversations: [channel('a'), channel('b')], next: null, epoch: 'e1' }],
    pageParams: [undefined],
  });
  for (const id of ['a', 'b']) {
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, id), {
      pages: [{ messages: [4, 3, 2, 1].map(message), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
  }
}

const seqsOf = (id: string) =>
  queryClient
    .getQueryData<MessagePages>(messagesKey(ORG, id))
    ?.pages.flatMap((page) => page.messages.map((item) => item.seq));

function start() {
  engine = createSyncEngine({
    api: { syncDelta, syncSnapshot: vi.fn() } as unknown as MessagingApi,
    queryClient,
    store,
    scope: SCOPE,
    orgId: ORG,
    wait: () => Promise.resolve(),
  });
  return engine;
}

beforeEach(async () => {
  store = await openCache(ACCOUNT, { indexedDB: new IDBFactory(), markerStorage: null });
  queryClient = new QueryClient();
  syncDelta = vi.fn<MessagingApi['syncDelta']>();
  setFloor(ORG, 'a', 0);
  setFloor(ORG, 'b', 0);
});

afterEach(async () => {
  engine?.dispose();
  engine = undefined;
  await closeCaches();
});

describe('Sync with a boundary', () => {
  it('Run_BoundaryMovedForward_DropsTheHiddenMessagesFromTheScreenAndTheDevice', async () => {
    await prime();
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');

    expect(seqsOf('a')).toEqual([4, 3]);
    // Nothing hidden stays on the device; the other conversation is untouched.
    expect((await store.getMessages(SCOPE, 'a'))?.map((item) => item.seq)).toEqual([3, 4]);
    expect((await store.getMessages(SCOPE, 'b'))?.map((item) => item.seq)).toEqual([1, 2, 3, 4]);
    expect(seqsOf('b')).toEqual([4, 3, 2, 1]);
    expect((await readMeta(store, SCOPE)).a?.boundarySeq).toBe(3);
    // The oldest page now ends at the boundary: no older page is asked for, and the view can say why.
    const last = queryClient.getQueryData<MessagePages>(messagesKey(ORG, 'a'))?.pages.at(-1);
    expect(last).toMatchObject({ next: null, historyBoundaryReached: true });
    expect(floorOf(ORG, 'a')).toBe(3);
  });

  it('Run_EverythingIsHidden_LeavesNothingOnTheDeviceAndMarksTheListEntry', async () => {
    await prime();
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(5) }), conv('b')]));
    await start().run('start');

    expect(seqsOf('a')).toEqual([]);
    expect(await store.getMessages(SCOPE, 'a')).toEqual([]);
    const entry = queryClient
      .getQueryData<ConversationPages>(conversationsKey(ORG))
      ?.pages[0]?.conversations.find(({ id }) => id === 'a');
    expect(entry && hasNoVisibleMessages(entry)).toBe(true);
  });

  it('Run_BoundaryMovedBack_ReadsTheHistoryAgainAndKeepsWhatIsStored', async () => {
    await prime();
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');
    const open = queryClient.getQueryCache().find({ queryKey: messagesKey(ORG, 'a') });
    const invalidated = vi.spyOn(queryClient, 'invalidateQueries');
    const removed = vi.spyOn(queryClient, 'removeQueries');
    syncDelta.mockResolvedValueOnce(delta([conv('a'), conv('b')], 'cur-3'));
    await start().run('manual');

    // Nobody shows the conversation here (no observer): its pages are dropped, and read in full when it opens.
    expect(open).toBeDefined();
    expect(removed).toHaveBeenCalledWith({ queryKey: messagesKey(ORG, 'a'), exact: true });
    expect(invalidated).toHaveBeenCalledWith({ queryKey: conversationsKey(ORG) });
    expect(queryClient.getQueryData(messagesKey(ORG, 'a'))).toBeUndefined();
    expect((await readMeta(store, SCOPE)).a?.boundarySeq).toBeUndefined();
  });

  it('Run_TheSameBoundaryAgain_ReadsNothingFromTheDevice', async () => {
    await prime();
    syncDelta.mockResolvedValue(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');
    const read = vi.spyOn(store, 'getMessages');
    await start().run('manual');

    expect(read).not.toHaveBeenCalled();
  });

  it('SeedMessages_AfterTheBoundaryWasHeard_DoesNotDrawHiddenMessagesStillOnDisk', async () => {
    await prime();
    await writeMeta(store, SCOPE, { a: { changeSeq: 4, lastMessageSeq: 4, synced: 4, boundarySeq: 3 } });
    queryClient.removeQueries({ queryKey: messagesKey(ORG, 'a') });

    const seeded = await seedMessages({ queryClient, store, scope: SCOPE, orgId: ORG }, 'a');

    expect(seeded?.map((item) => item.seq)).toEqual([4, 3]);
    expect(floorOf(ORG, 'a')).toBe(3);
  });
});

describe('Pages and list rows', () => {
  const pages = (): MessagePages => ({
    pages: [
      { messages: [4, 3].map(message), next: 3, epoch: 'e1' },
      { messages: [2, 1].map(message), next: null, epoch: 'e1' },
    ],
    pageParams: [undefined, { before: 3 }],
  });

  it('WithoutHiddenBelow_APageEmptiesOut_DropsItAndEndsAtTheBoundary', () => {
    const result = withoutHiddenBelow(pages(), 3, boundary(3));

    expect(result.pages).toHaveLength(1);
    expect(result.pageParams).toEqual([undefined]);
    expect(result.pages[0]).toMatchObject({ next: null, historyBoundaryReached: true });
  });

  it('WithoutHiddenBelow_NothingBelow_ReturnsTheSameData', () => {
    const data = pages();
    expect(withoutHiddenBelow(data, 1, boundary(1))).toBe(data);
  });

  it('HasNoVisibleMessages_ListSaidNullOrTheNewestIsBelowTheBoundary_IsTrue', () => {
    expect(hasNoVisibleMessages(channel('x', { noVisibleMessages: true }))).toBe(true);
    expect(hasNoVisibleMessages(channel('x', { lastMessageSeq: 4, historyBoundary: boundary(5) }))).toBe(
      true,
    );
  });

  it('HasNoVisibleMessages_EmptyConversationOrVisibleNewest_IsFalse', () => {
    expect(hasNoVisibleMessages(channel('x', { lastMessageSeq: 0, historyBoundary: boundary(1) }))).toBe(
      false,
    );
    expect(hasNoVisibleMessages(channel('x', { lastMessageSeq: 4, historyBoundary: boundary(4) }))).toBe(
      false,
    );
    expect(hasNoVisibleMessages(channel('x'))).toBe(false);
  });
});

// Quotes and copies of what the boundary hides, reads that land late, and writes that finish late.

const quoting = (seq: number, target: number): Message => ({
  ...message(seq),
  replyTo: {
    messageId: `m${String(target)}`,
    deleted: false,
    authorAccountId: 'a',
    text: `text ${String(target)}`,
  },
});
const copy = (seq: number): Message => ({
  ...message(seq),
  forward: { source: { kind: 'dm' }, deleted: false, text: 'original text', authorAccountId: 'a' },
});

describe('Quotes and copies', () => {
  it('HideBelow_QuoteOfAHiddenMessage_IsShownAsDeletedWithNothingOfTheOriginal', () => {
    const { kept, dropped, unresolved } = hideBelow(
      [message(1), message(2), quoting(3, 1), quoting(4, 3)],
      2,
    );

    expect(dropped).toBe(1);
    expect(kept.find(({ seq }) => seq === 3)?.replyTo).toEqual({ messageId: 'm1', deleted: true });
    expect(kept.find(({ seq }) => seq === 4)?.replyTo).toMatchObject({ deleted: false, text: 'text 3' });
    expect(unresolved).toBe(false);
  });

  it('HideBelow_CopyOfAnOriginalInAConversationThatDidNotMove_IsResolved', () => {
    const elsewhere = {
      ...message(3),
      forward: { source: { kind: 'dm' as const }, deleted: false, originalConversationId: 'zzz' },
    };

    expect(hideBelow([elsewhere], 2, { moved: new Set(['a']), own: 'a' }).unresolved).toBe(false);
    expect(hideBelow([elsewhere], 2, { moved: new Set(['zzz']), own: 'a' }).unresolved).toBe(true);
    // A quote of a message that is not held is no risk where the conversation did not move.
    expect(hideBelow([quoting(3, 1)], 2, { moved: new Set(['b']), own: 'a' }).unresolved).toBe(false);
  });

  it('HideBelow_QuoteOfAMessageNotHeldOrACopy_IsUnresolved', () => {
    const scope = { moved: new Set(['a']), own: 'a' };
    expect(hideBelow([quoting(3, 1)], 2, scope).unresolved).toBe(true);
    expect(hideBelow([copy(3)], 2, scope).unresolved).toBe(true);
  });

  it('Run_VisibleMessageQuotesAHiddenOne_ShowsItDeletedOnScreenAndOnTheDevice', async () => {
    await prime();
    const held = [1, 2, 3].map(message).concat(quoting(4, 1));
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: held.toReversed(), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.putPage(SCOPE, 'a', held);
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');

    const onScreen = queryClient.getQueryData<MessagePages>(messagesKey(ORG, 'a'))?.pages[0]?.messages;
    expect(onScreen?.find(({ seq }) => seq === 4)?.replyTo).toEqual({ messageId: 'm1', deleted: true });
    const onDisk = await store.getMessages(SCOPE, 'a');
    expect(onDisk?.find(({ seq }) => seq === 4)?.replyTo).toEqual({ messageId: 'm1', deleted: true });
    expect(JSON.stringify(onDisk)).not.toContain('text 1');
  });

  it('Run_CopiesAreHeld_ReadsTheOpenConversationAgainAndForgetsTheOthersInMemoryAndOnDisk', async () => {
    await prime();
    const withCopy = [1, 2, 3].map(message).concat(copy(4));
    for (const id of ['a', 'b']) {
      queryClient.setQueryData<MessagePages>(messagesKey(ORG, id), {
        pages: [{ messages: withCopy.toReversed(), next: null, epoch: 'e1' }],
        pageParams: [undefined],
      });
    }
    // 'b' is forgotten by the sync that moves 'a': it is not on screen, and its device page holds a copy.
    await store.putPage(SCOPE, 'b', withCopy);
    await store.putPage(SCOPE, 'a', withCopy);
    await writeMeta(store, SCOPE, {
      a: { changeSeq: 4, lastMessageSeq: 4, synced: 4 },
      b: { changeSeq: 4, lastMessageSeq: 4, synced: 4, links: true },
    });
    const watcher = new QueryObserver(queryClient, {
      queryKey: messagesKey(ORG, 'a'),
      queryFn: () => Promise.resolve({ pages: [], pageParams: [] }),
      enabled: false,
    });
    const unsubscribe = watcher.subscribe(() => undefined);
    const invalidated = vi.spyOn(queryClient, 'invalidateQueries');
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await start().run('start');
    unsubscribe();

    expect(invalidated).toHaveBeenCalledWith({ queryKey: messagesKey(ORG, 'a'), exact: true });
    expect(queryClient.getQueryData(messagesKey(ORG, 'b'))).toBeUndefined();
    expect(await store.getMessages(SCOPE, 'b')).toEqual([]);
    expect(await store.getMessages(SCOPE, 'a')).toEqual([]);
    const stored = await readMeta(store, SCOPE);
    expect(stored.b?.synced).toBeUndefined();
    expect(stored.a?.synced).toBeUndefined();
  });

  it('Run_BoundaryMovedForward_RefreshesPinsSavedThreadsAndForgetsThreadRoots', async () => {
    await prime();
    const keys = {
      pins: ['orgs', ORG, 'conversations', 'a', 'pins'],
      saved: ['orgs', ORG, 'saved', 'saved'],
      threads: ['orgs', ORG, 'threads', 'list', false],
      roots: ['orgs', ORG, 'thread-roots', 'r1'],
    };
    for (const key of Object.values(keys)) queryClient.setQueryData(key, { x: 1 });
    // A pin from below the new floor makes the views that may show hidden content read again.
    queryClient.setQueryData(keys.pins, { pages: [{ messages: [message(1)] }] });
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');

    for (const key of [keys.pins, keys.saved, keys.threads]) {
      expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true);
    }
    expect(queryClient.getQueryData(keys.roots)).toBeUndefined();
  });

  it('Run_BoundaryMovedBackWhileOpen_ReadsTheHistoryAgainInPlace', async () => {
    await prime();
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');
    const watcher = new QueryObserver(queryClient, {
      queryKey: messagesKey(ORG, 'a'),
      queryFn: () => Promise.resolve({ pages: [], pageParams: [] }),
      enabled: false,
    });
    const unsubscribe = watcher.subscribe(() => undefined);
    const invalidated = vi.spyOn(queryClient, 'invalidateQueries');
    syncDelta.mockResolvedValueOnce(delta([conv('a'), conv('b')], 'cur-3'));
    await start().run('manual');
    unsubscribe();

    expect(invalidated).toHaveBeenCalledWith({ queryKey: messagesKey(ORG, 'a'), exact: true });
    expect(queryClient.getQueryData(messagesKey(ORG, 'a'))).toBeDefined();
  });
});

describe('Reads and writes that finish late', () => {
  it('CutAtFloor_AnAnswerWithHiddenMessages_DropsThemAndEndsAtTheBoundary', () => {
    const page = { messages: [message(3), message(2)], next: 2, epoch: 'e1' };

    expect(cutAtFloor(page, 3)).toMatchObject({
      messages: [{ seq: 3 }],
      next: null,
      historyBoundaryReached: true,
    });
    expect(cutAtFloor(page, 0)).toBe(page);
    expect(cutAtFloor(page, undefined)).toBe(page);
  });

  it('FetchNextPage_UnderWayWhenTheBoundaryMoves_NeverBringsHiddenMessagesBack', async () => {
    let resolvePending: (page: { messages: Message[]; next: number | null; epoch: string }) => void = () =>
      undefined;
    const pending = new Promise<{ messages: Message[]; next: number | null; epoch: string }>((resolve) => {
      resolvePending = resolve;
    });
    const listMessages = vi
      .fn()
      .mockResolvedValueOnce({ messages: [message(4), message(3)], next: 3, epoch: 'e1' })
      .mockReturnValueOnce(pending);
    const api = { listMessages } as unknown as MessagingApi;
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const { result } = renderHook(() => useChannelMessages(api, ORG, 'a'), { wrapper });
    await waitFor(() => {
      expect(result.current.data?.pages).toHaveLength(1);
    });
    void result.current.fetchNextPage();
    await waitFor(() => {
      expect(listMessages).toHaveBeenCalledTimes(2);
    });

    await applyBoundaries(
      { queryClient, store, scope: SCOPE, orgId: ORG },
      [{ id: 'a', lastMessageSeq: 4, historyBoundary: boundary(3) }],
      {},
    );
    resolvePending({ messages: [message(2), message(1)], next: null, epoch: 'e1' });
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(seqsOf('a')).toEqual([4, 3]);
  });

  it('Persist_WriteFinishesAfterTheSyncReadTheDevice_IsCutAtTheNewFloor', async () => {
    await prime();
    await store.setCursors(SCOPE, { epoch: 'e1' });
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let started = false;
    const slow: SyncStore = {
      ...store,
      getMessages: (...args) => store.getMessages(...args),
      putPage: async (...args) => {
        if (!started) {
          started = true;
          await gate;
        }

        return store.putPage(...args);
      },
    };
    const persist = watchAndPersist({ queryClient, store: slow, scope: SCOPE, orgId: ORG });
    // A write of everything is under way when the boundary moves.
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [4, 3, 2, 1].map(message), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await waitFor(() => {
      expect(started).toBe(true);
    });

    await applyBoundaries(
      { queryClient, store, scope: SCOPE, orgId: ORG },
      [{ id: 'a', lastMessageSeq: 4, historyBoundary: boundary(3) }],
      { a: { changeSeq: 4, lastMessageSeq: 4, synced: 4 } },
    );
    release();
    await waitFor(async () => {
      expect((await store.getMessages(SCOPE, 'a'))?.map((item) => item.seq)).toEqual([3, 4]);
    });
    persist.stop();
  });

  it('Persist_TheFloorIsUnknown_WritesNothing', async () => {
    await prime();
    await store.setCursors(SCOPE, { epoch: 'e1' });
    forgetFloors(ORG);
    const persist = watchAndPersist({ queryClient, store, scope: SCOPE, orgId: ORG });
    const put = vi.spyOn(store, 'putPage');
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [5, 4, 3, 2, 1].map(message), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await new Promise((resolve) => setTimeout(resolve, 30));
    persist.stop();

    expect(put).not.toHaveBeenCalled();
  });
});

describe('A move that is only time passing', () => {
  const linked = (seq: number): Message => ({
    ...message(seq),
    forward: { source: { kind: 'dm' }, deleted: false, originalConversationId: 'zzz', text: 'original' },
  });

  it('Run_CopiesOfOriginalsInUntouchedConversations_KeepTheirPagesOnDiskAndInMemory', async () => {
    await prime();
    const held = [1, 2, 3].map(message).concat(linked(4));
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'b'), {
      pages: [{ messages: held.toReversed(), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.putPage(SCOPE, 'b', held);
    await writeMeta(store, SCOPE, {
      a: { changeSeq: 4, lastMessageSeq: 4, synced: 4 },
      b: { changeSeq: 4, lastMessageSeq: 4, synced: 4, links: true },
    });
    const pins = ['orgs', ORG, 'conversations', 'a', 'pins'];
    queryClient.setQueryData(pins, {
      pages: [{ messages: [message(4)], next: null }],
      pageParams: [undefined],
    });
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await start().run('start');

    expect((await store.getMessages(SCOPE, 'b'))?.map((item) => item.seq)).toEqual([1, 2, 3, 4]);
    expect(queryClient.getQueryData(messagesKey(ORG, 'b'))).toBeDefined();
    expect((await readMeta(store, SCOPE)).b?.synced).toBe(4);
    // No pin, saved item or root lies below the new floor: those views are left alone.
    expect(queryClient.getQueryState(pins)?.isInvalidated).toBe(false);
  });

  it('Run_APinLiesBelowTheNewFloor_RefreshesThePins', async () => {
    await prime();
    const pins = ['orgs', ORG, 'conversations', 'a', 'pins'];
    queryClient.setQueryData(pins, {
      pages: [{ messages: [message(1)], next: null }],
      pageParams: [undefined],
    });
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(3) }), conv('b')]));
    await start().run('start');

    expect(queryClient.getQueryState(pins)?.isInvalidated).toBe(true);
  });

  it('Run_PageCachedBeforeTheLinksFlagExisted_IsLookedAtOnceAndTheAnswerIsKept', async () => {
    await prime();
    await store.putPage(SCOPE, 'b', [1, 2, 3, 4].map(message));
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await start().run('start');

    // The page of 'b' has no links: it stays, and the bookkeeping now knows.
    expect((await store.getMessages(SCOPE, 'b'))?.map((item) => item.seq)).toEqual([1, 2, 3, 4]);
    expect((await readMeta(store, SCOPE)).b?.links).toBe(false);
  });

  it('Run_UnresolvedCopyInAnOpenConversation_IsBlankedAtOnceBeforeTheRead', async () => {
    await prime();
    const held = [1, 2, 3].map(message).concat({
      ...message(4),
      forward: { source: { kind: 'dm' }, deleted: false, text: 'secret', authorAccountId: 'x' },
    });
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: held.toReversed(), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    const watcher = new QueryObserver(queryClient, {
      queryKey: messagesKey(ORG, 'a'),
      queryFn: () => new Promise(() => undefined),
      enabled: false,
    });
    const unsubscribe = watcher.subscribe(() => undefined);
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await start().run('start');
    unsubscribe();

    const shown = queryClient.getQueryData<MessagePages>(messagesKey(ORG, 'a'))?.pages[0]?.messages[0];
    expect(shown?.forward).toEqual({ source: { kind: 'dm' }, deleted: false, hidden: true });
    expect(JSON.stringify(shown)).not.toContain('secret');
  });
});

describe('The persister after a page was emptied', () => {
  it('Forget_AfterTheDevicePageWasEmptied_TheNextWriteIsAWholeOne', async () => {
    await prime();
    await store.setCursors(SCOPE, { epoch: 'e1' });
    setFloor(ORG, 'a', 0);
    const persist = watchAndPersist({ queryClient, store, scope: SCOPE, orgId: ORG });
    const view = [4, 3, 2, 1].map(message);
    persist.seeded('a', view);
    await store.putPage(SCOPE, 'a', []);
    persist.forget('a');
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [message(5), ...view], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });

    await waitFor(async () => {
      expect((await store.getMessages(SCOPE, 'a'))?.map((item) => item.seq)).toEqual([1, 2, 3, 4, 5]);
    });
    persist.stop();
  });

  it('Run_CopyFoundInAConversation_TellsTheHolderWhichPagesWereEmptied', async () => {
    await prime();
    const copyOf = { ...message(4), forward: { source: { kind: 'dm' as const }, deleted: false } };
    await store.putPage(SCOPE, 'a', [1, 2, 3].map(message).concat(copyOf));
    const cleared = vi.fn();
    engine = createSyncEngine({
      api: { syncDelta, syncSnapshot: vi.fn() } as unknown as MessagingApi,
      queryClient,
      store,
      scope: SCOPE,
      orgId: ORG,
      wait: () => Promise.resolve(),
      onCleared: cleared,
    });
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await engine.run('start');

    expect(cleared).toHaveBeenCalledWith(new Set(['a']));
  });

  it('Persist_FirstWriteRacesAMoveThatFoundNoEntry_IsCutAfterTheEntryExists', async () => {
    await prime();
    await store.setCursors(SCOPE, { epoch: 'e1' });
    await writeMeta(store, SCOPE, {});
    await store.putPage(SCOPE, 'a', []);
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let started = false;
    const slow: SyncStore = {
      ...store,
      putPage: async (...args) => {
        if (!started) {
          started = true;
          await gate;
        }

        return store.putPage(...args);
      },
    };
    setFloor(ORG, 'a', 0);
    const persist = watchAndPersist({ queryClient, store: slow, scope: SCOPE, orgId: ORG });
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [4, 3, 2, 1].map(message), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await waitFor(() => {
      expect(started).toBe(true);
    });

    // The sync finds no entry for the conversation, so it reads no device page.
    await applyBoundaries(
      { queryClient, store, scope: SCOPE, orgId: ORG },
      [{ id: 'a', lastMessageSeq: 4, historyBoundary: boundary(3) }],
      {},
    );
    release();

    await waitFor(async () => {
      expect((await store.getMessages(SCOPE, 'a'))?.map((item) => item.seq)).toEqual([3, 4]);
    });
    persist.stop();
  });
});

describe('Copies with no link, and bookkeeping that is read late', () => {
  const privateCopy = (seq: number, postedAt: string): Message => ({
    ...message(seq),
    forward: { source: { kind: 'dm' }, deleted: false, text: 'original', createdAt: postedAt },
  });
  const scope = { moved: new Set(['a']), cutoff: Date.parse('2026-11-27T10:00:00Z'), own: 'a' };

  it('CopyPossiblyHidden_OriginalPostedAfterTheCutoff_IsResolvedByTimeAlone', () => {
    const fresh = privateCopy(3, '2026-11-28T10:00:00Z').forward;
    const old = privateCopy(3, '2026-11-20T10:00:00Z').forward;
    const nearCutoff = privateCopy(3, '2026-11-27T10:03:00Z').forward;
    if (!fresh || !old || !nearCutoff) throw new Error('no copy');

    expect(copyPossiblyHidden(fresh, scope)).toBe(false);
    expect(copyPossiblyHidden(old, scope)).toBe(true);
    // Within the skew margin of the cutoff: still counted.
    expect(copyPossiblyHidden(nearCutoff, scope)).toBe(true);
    // After a plan change the cutoff is not known: everything counts.
    expect(copyPossiblyHidden(fresh, { moved: scope.moved, own: 'a' })).toBe(true);
    // No time on the copy: counted.
    expect(copyPossiblyHidden({ source: { kind: 'dm' }, deleted: false }, scope)).toBe(true);
  });

  it('Run_UnlinkedCopyOfARecentOriginal_KeepsItsPageOnATimeOnlyMove', async () => {
    await prime();
    const held = [1, 2, 3].map(message).concat(privateCopy(4, '2026-12-01T10:00:00Z'));
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'b'), {
      pages: [{ messages: held.toReversed(), next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.putPage(SCOPE, 'b', held);
    await writeMeta(store, SCOPE, {
      a: { changeSeq: 4, lastMessageSeq: 4, synced: 4 },
      b: { changeSeq: 4, lastMessageSeq: 4, synced: 4, links: true },
    });
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await start().run('start');

    expect((await store.getMessages(SCOPE, 'b'))?.map((item) => item.seq)).toEqual([1, 2, 3, 4]);
    expect(queryClient.getQueryData(messagesKey(ORG, 'b'))).toBeDefined();
  });

  it('Run_AfterAPlanChange_CountsTheSameCopyAsPossiblyHidden', async () => {
    await prime();
    const held = [1, 2, 3].map(message).concat(privateCopy(4, '2026-12-01T10:00:00Z'));
    await store.putPage(SCOPE, 'b', held);
    await writeMeta(store, SCOPE, {
      a: { changeSeq: 4, lastMessageSeq: 4, synced: 4 },
      b: { changeSeq: 4, lastMessageSeq: 4, synced: 4, links: true },
    });
    syncDelta.mockResolvedValueOnce(delta([conv('a', { historyBoundary: boundary(2) }), conv('b')]));
    await start().run('boundary');

    expect(await store.getMessages(SCOPE, 'b')).toEqual([]);
  });

  it('BlankPossiblyHidden_OnlyTheLinksThatQualify_AreBlanked', () => {
    const mixed: Message = {
      ...message(5),
      replyTo: { messageId: 'm2', deleted: false, authorAccountId: 'a', text: 'held quote' },
      forward: { source: { kind: 'dm' }, deleted: false, text: 'secret', createdAt: '2026-11-20T10:00:00Z' },
    };
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [mixed, message(2)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });

    blankPossiblyHidden(queryClient, ORG, 'a', {
      moved: new Set(['a']),
      cutoff: Date.parse('2026-11-27T10:00:00Z'),
    });

    const shown = queryClient.getQueryData<MessagePages>(messagesKey(ORG, 'a'))?.pages[0]?.messages[0];
    expect(shown?.replyTo).toMatchObject({ deleted: false, text: 'held quote' });
    expect(shown?.forward).toEqual({ source: { kind: 'dm' }, deleted: false, hidden: true });
  });

  it('Run_AWriteCreatedTheEntryAfterTheSyncReadTheBookkeeping_IsStillCut', async () => {
    await prime();
    // The bookkeeping the sync read is stale: the persister has made the entry since, and the device has everything.
    await writeMeta(store, SCOPE, { a: { changeSeq: 0, lastMessageSeq: 0, synced: 0 } });
    await applyBoundaries(
      { queryClient, store, scope: SCOPE, orgId: ORG },
      [{ id: 'a', lastMessageSeq: 4, historyBoundary: boundary(3) }],
      {},
    );

    expect((await store.getMessages(SCOPE, 'a'))?.map((item) => item.seq)).toEqual([3, 4]);
  });

  it('Persist_APageIsEmptiedWhileAWriteIsRunning_IsEmptiedAgainWhenTheWriteEnds', async () => {
    await prime();
    await store.setCursors(SCOPE, { epoch: 'e1' });
    await store.putPage(SCOPE, 'a', []);
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let started = false;
    const slow: SyncStore = {
      ...store,
      putPage: async (...args) => {
        if (!started) {
          started = true;
          await gate;
        }

        return store.putPage(...args);
      },
    };
    setFloor(ORG, 'a', 0);
    const persist = watchAndPersist({ queryClient, store: slow, scope: SCOPE, orgId: ORG });
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [privateCopy(4, '2026-11-20T10:00:00Z'), message(3)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await waitFor(() => {
      expect(started).toBe(true);
    });

    // The sync empties the page and tells the persister, while the first write is still on its way.
    await store.putPage(SCOPE, 'a', []);
    persist.forget('a');
    release();

    await waitFor(async () => {
      expect(await store.getMessages(SCOPE, 'a')).toEqual([]);
    });
    persist.stop();
  });
});
