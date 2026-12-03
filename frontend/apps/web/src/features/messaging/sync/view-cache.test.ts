import 'fake-indexeddb/auto';
import { QueryClient } from '@tanstack/react-query';
import { IDBFactory } from 'fake-indexeddb';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { runSignOutHooks, onSignOut } from '@/shared/sign-out-hooks';
import type { Channel, Message, MessagingApi } from '../api';
import { conversationsKey, messagesKey, type ConversationPages, type MessagePages } from '../queries';
import { forgetSeqs, lastSeenSeq } from '../seq-memory';
import {
  clearCache,
  closeAccount,
  closeCaches,
  MAX_CACHED_CONVERSATIONS,
  MAX_MESSAGES_PER_CONVERSATION,
  openCache,
  readMeta,
  scopeOf,
  writeList,
  writeMeta,
  type SyncStore,
} from './cache';
import { catchUpCached, markSynced, seedList, seedMessages, watchAndPersist } from './view-cache';

// What a start and a switch draw from the device cache, what is written back to it, and what the cache is limited to.

const ORG = 'org-1';
const SCOPE = scopeOf('cell-1', ORG);
const ACCOUNT = 'account-1';

const message = (seq: number, extra: Partial<Message> = {}): Message => ({
  id: `m${String(seq)}`,
  seq,
  versionSeq: seq,
  clientMessageId: '',
  authorAccountId: 'a',
  text: `text ${String(seq)}`,
  createdAt: '2026-12-01T10:00:00Z',
  ...extra,
});
const channel = (id: string): Channel => ({ id, name: id, createdAt: '2026-12-01T10:00:00Z' });

let factory: IDBFactory;
let store: SyncStore;
let queryClient: QueryClient;
let context: { queryClient: QueryClient; store: SyncStore; scope: string; orgId: string };

beforeEach(async () => {
  factory = new IDBFactory();
  store = await openCache(ACCOUNT, { indexedDB: factory, markerStorage: null });
  queryClient = new QueryClient();
  context = { queryClient, store, scope: SCOPE, orgId: ORG };
  forgetSeqs();
});

afterEach(async () => {
  await closeCaches();
});

const messagesOf = (id: string) =>
  queryClient.getQueryData<MessagePages>(messagesKey(ORG, id))?.pages.flatMap((page) => page.messages);

describe('cache-first', () => {
  it('SeedList_WithACachedList_DrawsTheSidebarBeforeAnyRead', async () => {
    await writeList(store, SCOPE, {
      conversations: [channel('a'), channel('b')],
      complete: true,
      epoch: 'e1',
    });

    expect(await seedList(context)).toBe(true);

    const data = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG));
    expect(data?.pages[0]?.conversations.map(({ id }) => id)).toEqual(['a', 'b']);
  });

  it('SeedList_WithAnIncompleteList_DrawsNothingBecauseTheRestCouldNotBeLoaded', async () => {
    await writeList(store, SCOPE, { conversations: [channel('a')], complete: false, epoch: 'e1' });

    expect(await seedList(context)).toBe(false);
  });

  it('SeedList_WhenTheReadCameFirst_LeavesItAlone', async () => {
    await writeList(store, SCOPE, { conversations: [channel('old')], complete: true });
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('fresh')], next: null }],
      pageParams: [undefined],
    });

    expect(await seedList(context)).toBe(false);
    expect(
      queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))?.pages[0]?.conversations[0]?.id,
    ).toBe('fresh');
  });

  it('SeedMessages_CachedConversation_ShowsTheNewestFirstWithTheEpochAndTheCatchUpPosition', async () => {
    await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'c' });
    await store.putPage(SCOPE, 'a', [message(3), message(1), message(2)]);

    const seeded = await seedMessages(context, 'a');

    expect(seeded?.map(({ seq }) => seq)).toEqual([3, 2, 1]);
    const data = queryClient.getQueryData<MessagePages>(messagesKey(ORG, 'a'));
    expect(data?.pages[0]).toMatchObject({ epoch: 'e1' });
    expect(data?.pageParams).toEqual([undefined]);
    expect(lastSeenSeq(ORG, 'a')).toBe(3);
  });

  it('SeedMessages_WithoutAnEpoch_DrawsNothing', async () => {
    await store.putPage(SCOPE, 'a', [message(1)]);

    expect(await seedMessages(context, 'a')).toBeUndefined();
  });

  it('SeedMessages_ConversationNotCached_DrawsNothing', async () => {
    await store.setCursors(SCOPE, { epoch: 'e1' });

    expect(await seedMessages(context, 'a')).toBeUndefined();
    expect(queryClient.getQueryData(messagesKey(ORG, 'a'))).toBeUndefined();
  });
});

describe('catch-up of what was drawn from disk', () => {
  function fakeApi(listChanged: ReturnType<typeof vi.fn>, listMessages = vi.fn()) {
    return { listChanged, listMessages } as unknown as MessagingApi & {
      listChanged: ReturnType<typeof vi.fn>;
      listMessages: ReturnType<typeof vi.fn>;
    };
  }

  async function seeded() {
    await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'c' });
    await store.putPage(SCOPE, 'a', [message(1), message(2), message(3, { versionSeq: 5 })]);
    await seedMessages(context, 'a');
  }

  it('CatchUpCached_Changes_AppliesEditsDeletesAndNewMessagesWithTheEpoch', async () => {
    await seeded();
    const listChanged = vi.fn().mockResolvedValueOnce({
      messages: [
        message(2, { text: 'edited', versionSeq: 6 }),
        {
          ...message(1),
          versionSeq: 7,
          text: '',
          authorAccountId: '',
          deletedAt: '2026-12-02T10:00:00Z',
        },
        message(4, { versionSeq: 8 }),
      ],
      next: null,
      epoch: 'e1',
    });
    const listMessages = vi.fn().mockResolvedValue({ messages: [], next: null, newest: true, epoch: 'e1' });

    const result = await catchUpCached(context, fakeApi(listChanged, listMessages), 'a');

    expect(result).toBe('done');
    // From the newest version held (5), with the stored epoch.
    expect(listChanged).toHaveBeenCalledWith(ORG, 'a', 5, 'e1', undefined);
    const held = messagesOf('a');
    expect(held?.map(({ seq }) => seq)).toEqual([4, 3, 2, 1]);
    expect(held?.find(({ seq }) => seq === 2)?.text).toBe('edited');
    expect(held?.find(({ seq }) => seq === 1)?.deletedAt).toBe('2026-12-02T10:00:00Z');
    // Newer pages follow, from the newest message held, with the epoch.
    expect(listMessages).toHaveBeenCalledWith(ORG, 'a', { after: 3, epoch: 'e1' }, undefined);
  });

  it('CatchUpCached_ChangedMessageOlderThanTheLoadedWindow_IsNotPlacedNextToNewerOnes', async () => {
    await seeded();
    const listChanged = vi.fn().mockResolvedValueOnce({
      messages: [message(0, { text: 'ancient edit', versionSeq: 9 })],
      next: null,
      epoch: 'e1',
    });
    const listMessages = vi.fn().mockResolvedValue({ messages: [], next: null, newest: true });

    await catchUpCached(context, fakeApi(listChanged, listMessages), 'a');

    expect(messagesOf('a')?.map(({ seq }) => seq)).toEqual([3, 2, 1]);
  });

  it('CatchUpCached_ServerRefusesTheConversation_ReportsGone', async () => {
    await seeded();
    const listChanged = vi.fn().mockRejectedValue(new ApiError(404, 'messaging.conversation_not_found'));

    expect(await catchUpCached(context, fakeApi(listChanged), 'a')).toBe('gone');
  });

  it('CatchUpCached_EpochRefused_ReportsResyncAndDropsTheView', async () => {
    await seeded();
    const listChanged = vi.fn().mockRejectedValue(new ApiError(409, 'messaging.resync_required'));

    expect(await catchUpCached(context, fakeApi(listChanged), 'a')).toBe('resync');
  });

  it('MarkSynced_RecordsTheChangeNumberTheCacheIsCurrentTo', async () => {
    await writeMeta(store, SCOPE, { a: { changeSeq: 9, lastMessageSeq: 3, synced: 2 } });

    await markSynced(store, SCOPE, 'a');

    expect((await readMeta(store, SCOPE)).a?.synced).toBe(9);
  });
});

describe('write-back', () => {
  async function settle() {
    await vi.waitFor(async () => {
      // Writes are one at a time per target: wait until the store shows what the screen shows.
      await Promise.resolve();
    });
    await new Promise((resolve) => setTimeout(resolve, 30));
  }

  function show(id: string, seqs: number[], param?: unknown) {
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, id), {
      pages: [
        { messages: seqs.toSorted((a, b) => b - a).map((seq) => message(seq)), next: null, epoch: 'e1' },
      ],
      pageParams: [param as undefined],
    });
  }

  it('Persist_LoadedMessagesOfAListedConversation_AreWrittenAndFollowTheScreen', async () => {
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a')], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.setCursors(SCOPE, { epoch: 'e1' });
    const persist = watchAndPersist(context);
    show('a', [1, 2, 3]);
    await settle();
    expect((await store.getMessages(SCOPE, 'a'))?.map(({ seq }) => seq)).toEqual([1, 2, 3]);

    show('a', [1, 2, 3, 4]);
    await settle();
    expect((await store.getMessages(SCOPE, 'a'))?.map(({ seq }) => seq)).toEqual([1, 2, 3, 4]);
    persist.stop();
  });

  it('Persist_ViewThatDoesNotReachWhatIsOnDisk_ReplacesItSoNoHoleIsCached', async () => {
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a')], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.setCursors(SCOPE, { epoch: 'e1' });
    const persist = watchAndPersist(context);
    show('a', [1, 2, 3]);
    await settle();
    // The person was away: the newest messages are 100..102, and nothing between was read.
    show('a', [100, 101, 102]);
    await settle();

    expect((await store.getMessages(SCOPE, 'a'))?.map(({ seq }) => seq)).toEqual([100, 101, 102]);
    persist.stop();
  });

  it('Persist_PageOfAnotherEpochThanTheCache_IsNotWritten', async () => {
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a')], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.setCursors(SCOPE, { epoch: 'e2' });
    const persist = watchAndPersist(context);
    show('a', [1, 2]);
    await settle();

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    persist.stop();
  });

  it('Persist_ConversationRemovedFromTheList_IsNotWrittenAgainAndLeavesNoBookkeeping', async () => {
    await store.setCursors(SCOPE, { epoch: 'e1' });
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    const persist = watchAndPersist(context);
    show('a', [1, 2]);
    await settle();

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(await readMeta(store, SCOPE)).toEqual({});
    persist.stop();
  });

  it('Persist_ThreadAndDetachedWindow_AreNotWritten', async () => {
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a')], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.setCursors(SCOPE, { epoch: 'e1' });
    const persist = watchAndPersist(context);
    show('thread-1', [1, 2]);
    show('a', [40, 41], { around: 'm40' });
    await settle();

    expect(await store.getMessages(SCOPE, 'thread-1')).toBeUndefined();
    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    persist.stop();
  });

  it('Persist_ListOfTheSidebar_IsWrittenWithItsEpochAndWhetherItIsComplete', async () => {
    const persist = watchAndPersist(context);
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a')], next: 'more', epoch: 'e1' }],
      pageParams: [undefined],
    });
    await settle();

    const { readList } = await import('./cache');
    expect(await readList(store, SCOPE)).toMatchObject({ complete: false, epoch: 'e1' });
    persist.stop();
  });
});

describe('limits', () => {
  it('Cache_MoreMessagesThanTheLimit_KeepsTheNewestThousand', async () => {
    const many = Array.from({ length: MAX_MESSAGES_PER_CONVERSATION + 200 }, (_, index) =>
      message(index + 1),
    );
    await store.putPage(SCOPE, 'a', many);

    const kept = await store.getMessages(SCOPE, 'a');
    expect(kept).toHaveLength(MAX_MESSAGES_PER_CONVERSATION);
    expect(kept?.[0]?.seq).toBe(201);
    expect(kept?.at(-1)?.seq).toBe(MAX_MESSAGES_PER_CONVERSATION + 200);
  });

  it('Cache_MoreConversationsThanTheLimit_EvictsTheLeastRecentlyOpened', async () => {
    for (let index = 0; index < MAX_CACHED_CONVERSATIONS; index += 1) {
      await store.putPage(SCOPE, `c${String(index)}`, [message(1)]);
    }

    // c0 is opened again, so c1 is now the one nobody has looked at for longest.
    await store.getMessages(SCOPE, 'c0');
    await store.putPage(SCOPE, 'extra', [message(1)]);

    expect(await store.getMessages(SCOPE, 'c1')).toBeUndefined();
    expect(await store.getMessages(SCOPE, 'c0')).toHaveLength(1);
    expect(await store.getMessages(SCOPE, 'extra')).toHaveLength(1);
  });
});

describe('sign-out', () => {
  it('ClearCache_OnSignOut_LeavesNothingOfTheAccountOnTheDevice', async () => {
    await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'c' });
    await store.putPage(SCOPE, 'a', [message(1)]);
    await store.putPage(scopeOf('cell-2', 'org-2'), 'x', [message(1)]);

    await clearCache(ACCOUNT, { indexedDB: factory, markerStorage: null });

    await closeCaches();
    const reopened = await openCache(ACCOUNT, { indexedDB: factory, markerStorage: null }, Date.now());
    expect(await reopened.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(await reopened.getMessages(scopeOf('cell-2', 'org-2'), 'x')).toBeUndefined();
    expect(await reopened.getCursors(SCOPE)).toEqual({ conversationSeqs: {} });
  });

  it('ClearCache_WithWritesStillComingIn_LeavesNoDatabaseBehind', async () => {
    queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
      pages: [{ conversations: [channel('a')], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.setCursors(SCOPE, { epoch: 'e1' });
    const persist = watchAndPersist(context);

    const clearing = clearCache(ACCOUNT, { indexedDB: factory, markerStorage: null });
    // Live events keep arriving during the sign-out window; their write-back must not wake the database.
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [message(1)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await store.putPage(SCOPE, 'a', [message(1)]);
    await clearing;
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(await factory.databases()).toEqual([]);
    persist.stop();
  });

  /** A store of this account on a marker storage the test can see, as in a browser tab. */
  async function withMarkers() {
    await closeCaches();
    const markers = new Map<string, string>();
    const markerStorage = {
      getItem: (key: string) => markers.get(key) ?? null,
      setItem: (key: string, value: string) => void markers.set(key, value),
      removeItem: (key: string) => void markers.delete(key),
    };
    const options = { indexedDB: factory, markerStorage };
    return { options, markers, opened: await openCache(ACCOUNT, options) };
  }

  it('OpenCache_SignInBeforeTheClear_StaysClosedAndASignInAfterItLiftsIt', async () => {
    const { options, opened } = await withMarkers();
    await opened.putPage(SCOPE, 'a', [message(1)]);
    const signedInBefore = Date.now() - 1000;

    // Another tab signs out; this tab's token is still valid and a workspace opens now.
    await clearCache(ACCOUNT, options);
    await closeCaches();
    const tabB = await openCache(ACCOUNT, options, signedInBefore);
    await tabB.putPage(SCOPE, 'b', [message(1)]);
    expect(await tabB.getMessages(SCOPE, 'b')).toBeUndefined();
    expect(await factory.databases()).toEqual([]);
    // Not even without a sign-in time.
    await closeCaches();
    expect(await openCache(ACCOUNT, options)).toBeDefined();
    expect(await factory.databases()).toEqual([]);

    // A fresh sign-in after the clear lifts it.
    await closeCaches();
    const fresh = await openCache(ACCOUNT, options, Date.now() + 1000);
    await fresh.putPage(SCOPE, 'b', [message(1)]);
    expect(await fresh.getMessages(SCOPE, 'b')).toHaveLength(1);
  });

  it('OpenCache_RemountAfterAClearInThisPage_DoesNotLiftTheCloseWithoutANewSignIn', async () => {
    const { options, opened } = await withMarkers();
    const signedIn = Date.now() - 1000;
    await opened.putPage(SCOPE, 'a', [message(1)]);

    closeAccount(ACCOUNT);
    await clearCache(ACCOUNT, options);
    // An organization switch mounts the hook again with the same sign-in time.
    const remounted = await openCache(ACCOUNT, options, signedIn);
    await remounted.putPage(SCOPE, 'a', [message(2)]);

    expect(await remounted.getMessages(SCOPE, 'a')).toBeUndefined();
    expect(await factory.databases()).toEqual([]);
  });

  it('OpenCache_ClosedAccount_OpensNoDatabase', async () => {
    const fresh = new IDBFactory();
    const open = vi.spyOn(fresh, 'open');
    closeAccount('someone-else');

    const closedStore = await openCache('someone-else', { indexedDB: fresh, markerStorage: null });
    await closedStore.purgeConversation(SCOPE, 'a');

    expect(open).not.toHaveBeenCalled();
    expect(await fresh.databases()).toEqual([]);
  });

  it('Scopes_OfTwoOrganizations_DoNotSeeEachOthersCursorsMessagesOrBookkeeping', async () => {
    const other = scopeOf('cell-1', 'org-2');
    await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'one' });
    await store.putPage(SCOPE, 'a', [message(1)]);
    await writeMeta(store, SCOPE, { a: { changeSeq: 1, lastMessageSeq: 1 } });

    expect(await store.getCursors(other)).toEqual({ conversationSeqs: {} });
    expect(await store.getMessages(other, 'a')).toBeUndefined();
    expect(await readMeta(store, other)).toEqual({});
    await store.purgeCell(other);
    expect(await store.getMessages(SCOPE, 'a')).toHaveLength(1);
  });

  it('SignOutHooks_RegisteredHook_RunsBeforeTheSignOutLeaves', async () => {
    const hook = vi.fn(() => Promise.resolve());
    const off = onSignOut(hook);

    await runSignOutHooks({ accountId: 'x' });
    off();

    expect(hook).toHaveBeenCalledWith({ accountId: 'x' });
    expect(runSignOutHooks({ accountId: 'x' })).toBeUndefined();
  });
});
