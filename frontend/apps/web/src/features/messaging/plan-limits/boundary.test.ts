import 'fake-indexeddb/auto';
import { QueryClient } from '@tanstack/react-query';
import { IDBFactory } from 'fake-indexeddb';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Channel, Message, MessagingApi } from '../api';
import { conversationsKey, messagesKey, type ConversationPages, type MessagePages } from '../queries';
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
import { seedMessages } from '../sync/view-cache';
import type { DeltaPage, SyncConversation } from '../sync/types';
import { floorOf, hasNoVisibleMessages, setFloor, withoutHiddenBelow } from './boundary';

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
  setFloor(ORG, 'a', undefined);
  setFloor(ORG, 'b', undefined);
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

    // Nobody shows the conversation: its hidden-era pages are dropped, and read when it opens.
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
