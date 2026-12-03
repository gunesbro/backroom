import 'fake-indexeddb/auto';
import { QueryClient } from '@tanstack/react-query';
import { IDBFactory } from 'fake-indexeddb';
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import { ApiError } from '@/shared/http';
import type { Channel, Message, MessagingApi } from '../api';
import { conversationsKey, messagesKey, type ConversationPages, type MessagePages } from '../queries';
import {
  closeCaches,
  openCache,
  readList,
  readMeta,
  scopeOf,
  writeList,
  writeMeta,
  type SyncStore,
} from './cache';
import {
  createSyncEngine,
  MAX_DEFERRED_EVENTS,
  MAX_PENDING_RETRIES,
  PENDING_RETRY_MS,
  type SyncEngine,
} from './engine';
import type { DeltaPage, SnapshotPage, SyncConversation } from './types';

// The sync engine against a fake cell: walks, pending, resync, removal, coalescing and the live event gate.

const ORG = 'org-1';
const SCOPE = scopeOf('cell-1', ORG);
const ACCOUNT = 'account-1';

const conv = (id: string, changeSeq = 1, extra: Partial<SyncConversation> = {}): SyncConversation => ({
  conversationId: id,
  kind: 'public_channel',
  changeSeq,
  lastMessageSeq: changeSeq,
  archived: false,
  ...extra,
});
const delta = (extra: Partial<DeltaPage> = {}): DeltaPage => ({
  epoch: 'e1',
  activity: [],
  conversations: [],
  next: null,
  cursor: 'cur-2',
  pending: false,
  degraded: false,
  ...extra,
});
const snapshot = (extra: Partial<SnapshotPage> = {}): SnapshotPage => ({
  epoch: 'e1',
  cursor: 'snap-cursor',
  conversations: [],
  next: null,
  ...extra,
});
const snapConv = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  kind: 'public_channel',
  name: id,
  createdAt: '2026-12-01T10:00:00Z',
  changeSeq: 5,
  lastMessageSeq: 5,
  archived: false,
  ...extra,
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
const channel = (id: string): Channel => ({ id, name: id, createdAt: '2026-12-01T10:00:00Z' });

let store: SyncStore;
let queryClient: QueryClient;
let api: {
  syncDelta: Mock<MessagingApi['syncDelta']>;
  syncSnapshot: Mock<MessagingApi['syncSnapshot']>;
};
let removed: string[];
let engine: SyncEngine;
const waits: number[] = [];

function start(extra: { wait?: (ms: number) => Promise<void> } = {}) {
  engine = createSyncEngine({
    api: api as unknown as MessagingApi,
    queryClient,
    store,
    scope: SCOPE,
    orgId: ORG,
    onRemoved: (id) => removed.push(id),
    wait: (ms) => {
      waits.push(ms);
      return extra.wait?.(ms) ?? Promise.resolve();
    },
  });
  return engine;
}

/** A store that already synced once: epoch e1, cursor cur-1, two conversations with cached messages. */
async function prime() {
  await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'cur-1' });
  for (const id of ['a', 'b']) await store.putPage(SCOPE, id, [message(1), message(2)]);
  await writeMeta(store, SCOPE, {
    a: { changeSeq: 2, lastMessageSeq: 2, synced: 2 },
    b: { changeSeq: 2, lastMessageSeq: 2, synced: 2 },
  });
  await writeList(store, SCOPE, { conversations: [channel('a'), channel('b')], complete: true, epoch: 'e1' });
  queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
    pages: [{ conversations: [channel('a'), channel('b')], next: null, epoch: 'e1' }],
    pageParams: [undefined],
  });
  queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
    pages: [{ messages: [message(2), message(1)], next: null, epoch: 'e1' }],
    pageParams: [undefined],
  });
}

beforeEach(async () => {
  store = await openCache(ACCOUNT, { indexedDB: new IDBFactory(), markerStorage: null });
  queryClient = new QueryClient();
  api = {
    syncDelta: vi.fn<MessagingApi['syncDelta']>(),
    syncSnapshot: vi.fn<MessagingApi['syncSnapshot']>(),
  };
  removed = [];
  waits.length = 0;
});

afterEach(async () => {
  engine.dispose();
  await closeCaches();
});

describe('delta', () => {
  it('Run_DeltaOverPagesAndBothPhases_AppliesTheStateAndStoresTheCursorOfTheLastPage', async () => {
    await prime();
    api.syncDelta
      .mockResolvedValueOnce(delta({ next: 'p2', cursor: null, activity: [feed('thread_reply', 'a')] }))
      .mockResolvedValueOnce(delta({ next: 'p3', cursor: null, conversations: [conv('a', 7)] }))
      .mockResolvedValueOnce(delta({ cursor: 'cur-9', conversations: [conv('b', 3)] }));
    await start().run('start');

    expect(api.syncDelta.mock.calls.map((call) => call[1])).toEqual(['cur-1', 'p2', 'p3']);
    const cursors = await store.getCursors(SCOPE);
    expect(cursors.feedCursor).toBe('cur-9');
    const list = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))?.pages[0]?.conversations;
    expect(list?.find(({ id }) => id === 'a')).toMatchObject({ changeSeq: 7, lastMessageSeq: 7 });
    expect(list?.find(({ id }) => id === 'b')).toMatchObject({ changeSeq: 3 });
    expect((await readMeta(store, SCOPE)).a).toEqual({ changeSeq: 7, lastMessageSeq: 7, synced: 2 });
  });

  it('Run_WalkFailsOnALaterPage_KeepsTheCursor', async () => {
    await prime();
    api.syncDelta
      .mockResolvedValueOnce(delta({ next: 'p2', cursor: null, conversations: [conv('a'), conv('b')] }))
      .mockRejectedValueOnce(new ApiError(503, 'cell.unavailable'));
    await start().run('start');

    expect((await store.getCursors(SCOPE)).feedCursor).toBe('cur-1');
  });

  it('Run_ConversationMovedAndCached_ReportsItAsChanged', async () => {
    await prime();
    const changed = vi.fn();
    api.syncDelta.mockResolvedValueOnce(delta({ conversations: [conv('a', 5), conv('b', 2)] }));
    engine = createSyncEngine({
      api: api as unknown as MessagingApi,
      queryClient,
      store,
      scope: SCOPE,
      orgId: ORG,
      onChanged: changed,
    });
    await engine.run('start');

    expect(changed).toHaveBeenCalledWith(['a']);
  });

  it('Run_PendingStaysSet_AsksAgainAtMostThreeTimesAfterTwoSeconds', async () => {
    await prime();
    api.syncDelta.mockResolvedValue(delta({ pending: true, conversations: [conv('a'), conv('b')] }));
    await start().run('start');

    expect(api.syncDelta).toHaveBeenCalledTimes(1 + MAX_PENDING_RETRIES);
    expect(waits).toEqual([PENDING_RETRY_MS, PENDING_RETRY_MS, PENDING_RETRY_MS]);
    // What came is used and the cursor moves.
    expect((await store.getCursors(SCOPE)).feedCursor).toBe('cur-2');
  });

  it('Run_PendingClears_StopsAsking', async () => {
    await prime();
    api.syncDelta
      .mockResolvedValueOnce(delta({ pending: true, conversations: [conv('a'), conv('b')] }))
      .mockResolvedValueOnce(delta({ conversations: [conv('a'), conv('b')] }));
    await start().run('start');

    expect(api.syncDelta).toHaveBeenCalledTimes(2);
  });

  it('Run_Degraded_DoesNotRetry', async () => {
    await prime();
    api.syncDelta.mockResolvedValue(delta({ degraded: true, conversations: [conv('a'), conv('b')] }));
    await start().run('start');

    expect(api.syncDelta).toHaveBeenCalledTimes(1);
    expect(waits).toEqual([]);
  });

  it('Run_ThreadReplyRow_InvalidatesTheThreadViews', async () => {
    await prime();
    const key = ['orgs', ORG, 'threads', 'list'];
    queryClient.setQueryData(key, { pages: [], pageParams: [] });
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');
    const { config } = await import('@/config');
    const flag = vi.spyOn(config, 'threadsEnabled', 'get').mockReturnValue(true);
    api.syncDelta.mockResolvedValueOnce(
      delta({ activity: [feed('thread_reply', 'a')], conversations: [conv('a'), conv('b')] }),
    );
    await start().run('start');
    flag.mockRestore();

    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['orgs', ORG, 'threads'] });
  });
});

describe('resync', () => {
  it('Run_ServerAnswers409_WalksTheSnapshotAndReplacesTheListAndTheCursor', async () => {
    await prime();
    api.syncDelta.mockRejectedValueOnce(new ApiError(409, 'messaging.resync_required'));
    api.syncSnapshot
      .mockResolvedValueOnce(snapshot({ conversations: [snapConv('a'), snapConv('c')], next: 's2' }))
      .mockResolvedValueOnce(snapshot({ conversations: [snapConv('b', { archived: true })] }));
    await start().run('start');

    expect(api.syncSnapshot.mock.calls.map((call) => call[1])).toEqual([undefined, 's2']);
    expect((await store.getCursors(SCOPE)).feedCursor).toBe('snap-cursor');
    const list = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))?.pages[0]?.conversations;
    // An archived conversation is not in the sidebar's list, a new one is.
    expect(list?.map(({ id }) => id)).toEqual(['a', 'c']);
    // The messages of the one that is still a member stay.
    expect(await store.getMessages(SCOPE, 'a')).toHaveLength(2);
  });

  it('Run_NoCursorYet_StartsWithTheSnapshot', async () => {
    api.syncSnapshot.mockResolvedValueOnce(snapshot({ conversations: [snapConv('a')] }));
    await start().run('start');

    expect(api.syncDelta).not.toHaveBeenCalled();
    expect(await store.getCursors(SCOPE)).toMatchObject({ epoch: 'e1', feedCursor: 'snap-cursor' });
  });

  it('Run_EpochDiffersFromTheStoredOne_DropsEveryCachedMessageOfTheCell', async () => {
    await prime();
    api.syncDelta.mockRejectedValueOnce(new ApiError(409, 'messaging.resync_required'));
    api.syncSnapshot.mockResolvedValueOnce(
      snapshot({ epoch: 'e2', conversations: [snapConv('a'), snapConv('b')] }),
    );
    await start().run('start');

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(await store.getMessages(SCOPE, 'b')).toBeUndefined();
    expect(await store.getCursors(SCOPE)).toMatchObject({ epoch: 'e2', feedCursor: 'snap-cursor' });
    // The bookkeeping does not claim the (gone) messages are current.
    const meta = await readMeta(store, SCOPE);
    expect(meta.a?.synced).toBeUndefined();
    // What was on screen is not trusted either.
    expect(queryClient.getQueryState(messagesKey(ORG, 'a'))?.data).toBeUndefined();
  });

  it('Run_DeltaAnswersAnotherEpoch_ResyncsInsteadOfApplying', async () => {
    await prime();
    api.syncDelta.mockResolvedValueOnce(delta({ epoch: 'e2', conversations: [conv('a'), conv('b')] }));
    api.syncSnapshot.mockResolvedValueOnce(snapshot({ epoch: 'e2', conversations: [snapConv('a')] }));
    await start().run('start');

    expect(api.syncSnapshot).toHaveBeenCalledTimes(1);
    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
  });
});

describe('removal', () => {
  it('Run_ConversationMissingFromTheCompactList_DeletesItsContentEverywhereAndClosesIt', async () => {
    await prime();
    api.syncDelta.mockResolvedValueOnce(delta({ conversations: [conv('b')] }));
    await start().run('start');

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(queryClient.getQueryData(messagesKey(ORG, 'a'))).toBeUndefined();
    expect(
      queryClient
        .getQueryData<ConversationPages>(conversationsKey(ORG))
        ?.pages[0]?.conversations.map(({ id }) => id),
    ).toEqual(['b']);
    expect((await readList(store, SCOPE))?.conversations.map(({ id }) => id)).toEqual(['b']);
    expect(Object.keys(await readMeta(store, SCOPE))).toEqual(['b']);
    expect(removed).toEqual(['a']);
    // The other one is untouched.
    expect(await store.getMessages(SCOPE, 'b')).toHaveLength(2);
  });

  it('Run_RemovedRow_DeletesThatConversationsContent', async () => {
    await prime();
    api.syncDelta.mockResolvedValueOnce(
      delta({ activity: [feed('removed', 'b')], conversations: [conv('a'), conv('b')] }),
    );
    await start().run('start');

    expect(await store.getMessages(SCOPE, 'b')).toBeUndefined();
    expect(await store.getMessages(SCOPE, 'a')).toHaveLength(2);
    expect(removed).toEqual(['b']);
  });

  it('Run_SnapshotWithoutAConversation_DeletesItsContent', async () => {
    await prime();
    api.syncDelta.mockRejectedValueOnce(new ApiError(409, 'messaging.resync_required'));
    api.syncSnapshot.mockResolvedValueOnce(snapshot({ conversations: [snapConv('b')] }));
    await start().run('start');

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(queryClient.getQueryData(messagesKey(ORG, 'a'))).toBeUndefined();
    expect(removed).toEqual(['a']);
  });

  it('PurgeConversation_AfterA404_DeletesTheCachedContent', async () => {
    await prime();
    await start().purgeConversation('a');

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(queryClient.getQueryData(messagesKey(ORG, 'a'))).toBeUndefined();
    expect((await readList(store, SCOPE))?.conversations.map(({ id }) => id)).toEqual(['b']);
  });
});
describe('conversations joined while a run is under way', () => {
  const joinDuringWalk = () => {
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a'), channel('b'), channel('c')], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'c'), {
      pages: [{ messages: [message(1)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
  };
  const listIds = () =>
    queryClient
      .getQueryData<ConversationPages>(conversationsKey(ORG))
      ?.pages.flatMap((page) => page.conversations.map(({ id }) => id));

  it('Run_DeltaThatDoesNotListAConversationJoinedMeanwhile_DoesNotCallItLost', async () => {
    await prime();
    api.syncDelta.mockImplementationOnce(() => {
      joinDuringWalk();
      return Promise.resolve(delta({ conversations: [conv('a'), conv('b')] }));
    });
    await start().run('start');

    expect(removed).toEqual([]);
    expect(listIds()).toEqual(['a', 'b', 'c']);
    expect(queryClient.getQueryData(messagesKey(ORG, 'c'))).toBeDefined();
  });

  it('Run_SnapshotThatDoesNotListAConversationJoinedMeanwhile_KeepsItInTheList', async () => {
    await prime();
    api.syncDelta.mockRejectedValueOnce(new ApiError(409, 'messaging.resync_required'));
    api.syncSnapshot.mockImplementationOnce(() => {
      joinDuringWalk();
      return Promise.resolve(snapshot({ conversations: [snapConv('a'), snapConv('b')] }));
    });
    await start().run('start');

    expect(removed).toEqual([]);
    expect(listIds()).toEqual(['a', 'b', 'c']);
  });
});

it('Defer_MoreEventsThanTheBound_DropsTheRestAndRunsAgainToRederiveThem', async () => {
  await prime();
  let release: (() => void) | undefined;
  api.syncDelta.mockImplementationOnce(
    () =>
      new Promise<DeltaPage>((resolve) => {
        release = () => {
          resolve(delta({ conversations: [conv('a'), conv('b')] }));
        };
      }),
  );
  api.syncDelta.mockResolvedValue(delta({ conversations: [conv('a'), conv('b')] }));
  const running = start().run('reconnect');
  let applied = 0;
  for (let index = 0; index < MAX_DEFERRED_EVENTS + 5; index += 1) {
    engine.defer(() => {
      applied += 1;
    });
  }

  await vi.waitFor(() => {
    expect(release).toBeDefined();
  });
  release?.();
  await running;

  expect(applied).toBe(MAX_DEFERRED_EVENTS);
  // The first run, and one more because events were dropped.
  expect(api.syncDelta).toHaveBeenCalledTimes(2);
});

it('Run_ServerHasNoSync_TellsTheHolderToStopWritingTheCache', async () => {
  await prime();
  const stop = vi.fn();
  api.syncDelta.mockRejectedValue(new ApiError(404, 'messaging.sync_unavailable'));
  engine = createSyncEngine({
    api: api as unknown as MessagingApi,
    queryClient,
    store,
    scope: SCOPE,
    orgId: ORG,
    onUnavailable: stop,
  });
  await engine.run('start');

  expect(stop).toHaveBeenCalledOnce();
});
describe('triggers', () => {
  it('Run_TriggeredWhileRunning_CoalescesIntoOneMoreRun', async () => {
    await prime();
    let release: (() => void) | undefined;
    api.syncDelta.mockImplementationOnce(
      () =>
        new Promise<DeltaPage>((resolve) => {
          release = () => {
            resolve(delta({ conversations: [conv('a'), conv('b')] }));
          };
        }),
    );
    api.syncDelta.mockResolvedValue(delta({ conversations: [conv('a'), conv('b')] }));
    const running = start().run('start');
    expect(engine.running).toBe(true);
    const second = engine.run('reconnect');
    const third = engine.run('visible');
    const fourth = engine.run('reconnect');
    await vi.waitFor(() => {
      expect(release).toBeDefined();
    });
    release?.();
    await Promise.all([running, second, third, fourth]);

    // The first, and one more for everything that came meanwhile.
    expect(api.syncDelta).toHaveBeenCalledTimes(2);
    expect(engine.running).toBe(false);
  });

  it('Defer_WhileRunning_AppliesTheEventsAfterTheRunInOrder', async () => {
    await prime();
    const order: string[] = [];
    let release: (() => void) | undefined;
    api.syncDelta.mockImplementationOnce(
      () =>
        new Promise<DeltaPage>((resolve) => {
          release = () => {
            order.push('sync done');
            resolve(delta({ conversations: [conv('a'), conv('b')] }));
          };
        }),
    );
    const running = start().run('reconnect');
    engine.defer(() => order.push('event 1'));
    engine.defer(() => order.push('event 2'));
    expect(order).toEqual([]);
    await vi.waitFor(() => {
      expect(release).toBeDefined();
    });
    release?.();
    await running;

    expect(order).toEqual(['sync done', 'event 1', 'event 2']);
    engine.defer(() => order.push('event 3'));
    expect(order.at(-1)).toBe('event 3');
  });

  it('Run_ServerHasNoSync_DropsTheCacheAndStopsAskingAgain', async () => {
    await prime();
    api.syncDelta.mockRejectedValue(new ApiError(404, 'messaging.sync_unavailable'));
    await start().run('start');

    expect(engine.unavailable).toBe(true);
    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    await engine.run('reconnect');
    expect(api.syncDelta).toHaveBeenCalledTimes(1);
  });
});

function feed(kind: string, conversationId: string) {
  return { feedSeq: 1, kind, conversationId, createdAt: '2026-12-01T10:00:00Z' };
}
