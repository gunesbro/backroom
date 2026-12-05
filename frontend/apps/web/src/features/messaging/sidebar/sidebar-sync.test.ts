import 'fake-indexeddb/auto';
import { QueryClient } from '@tanstack/react-query';
import { IDBFactory } from 'fake-indexeddb';
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import type { Channel, MessagingApi } from '../api';
import { conversationsKey, type ConversationPages } from '../queries';
import {
  closeCaches,
  openCache,
  readSectionsKv,
  scopeOf,
  writeList,
  writeSectionsKv,
  type SyncStore,
} from '../sync/cache';
import { createSyncEngine, type SyncEngine } from '../sync/engine';
import type { DeltaPage, SnapshotPage } from '../sync/types';
import { seedSections, watchAndPersist } from '../sync/view-cache';
import { readSections, sectionsKey } from './sidebar-cache';
import { DEFAULT_PREFS, defaultSections, type SidebarPrefs, type SidebarSection } from './types';

// The prefs and sections that sync carries: into the query cache, onto the device cache, and back from it.

const flags = vi.hoisted(() => ({ prefs: true }));
vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get sidebarPrefsEnabled() {
        return flags.prefs;
      },
    },
  };
});

const ORG = 'org-1';
const SCOPE = scopeOf('cell-1', ORG);
const prefs = (extra: Partial<SidebarPrefs>): SidebarPrefs => ({ ...DEFAULT_PREFS, ...extra });
const atlas: SidebarSection = {
  id: 's-atlas',
  kind: 'custom',
  name: 'Atlas',
  position: 2,
  collapsed: true,
  show: 'unread',
  sort: 'name',
  maxItems: 10,
};
const channel = (id: string, extra: Partial<Channel> = {}): Channel => ({
  id,
  name: id,
  createdAt: '2026-12-01T10:00:00Z',
  kind: 'public_channel',
  lastMessageSeq: 2,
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
const compact = (id: string, extra: Record<string, unknown> = {}) => ({
  conversationId: id,
  kind: 'public_channel',
  changeSeq: 2,
  lastMessageSeq: 2,
  archived: false,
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

let store: SyncStore;
let queryClient: QueryClient;
let api: { syncDelta: Mock<MessagingApi['syncDelta']>; syncSnapshot: Mock<MessagingApi['syncSnapshot']> };
let engine: SyncEngine;

const listed = () =>
  queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))?.pages[0]?.conversations;

async function prime(conversations: Channel[]) {
  await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'cur-1' });
  await writeList(store, SCOPE, { conversations, complete: true, epoch: 'e1' });
  queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
    pages: [{ conversations, next: null, epoch: 'e1' }],
    pageParams: [undefined],
  });
}

const run = () => {
  engine = createSyncEngine({
    api: api as unknown as MessagingApi,
    queryClient,
    store,
    scope: SCOPE,
    orgId: ORG,
    wait: () => Promise.resolve(),
  });
  return engine.run('start');
};

beforeEach(async () => {
  flags.prefs = true;
  store = await openCache('account-1', { indexedDB: new IDBFactory(), markerStorage: null });
  queryClient = new QueryClient();
  api = { syncDelta: vi.fn(), syncSnapshot: vi.fn() };
});

afterEach(async () => {
  engine.dispose();
  await closeCaches();
});

describe('Delta', () => {
  it('Run_DeltaWithPrefsAndSections_PutsThemInTheQueryCache', async () => {
    await prime([channel('a'), channel('b')]);
    api.syncDelta.mockResolvedValueOnce(
      delta({
        conversations: [
          compact('a', { prefs: prefs({ starred: true, sectionId: 's-atlas' }) }),
          compact('b'),
        ],
        sections: [...defaultSections(), atlas],
      }),
    );

    await run();

    expect(listed()?.find(({ id }) => id === 'a')?.prefs).toEqual(
      prefs({ starred: true, sectionId: 's-atlas' }),
    );
    expect(listed()?.find(({ id }) => id === 'b')?.prefs).toBeUndefined();
    expect(readSections(queryClient, ORG).map(({ id }) => id)).toEqual(['channels', 'dms', 's-atlas']);
  });

  it('Run_DeltaThatHidesAConversation_RemembersTheNewestMessageNumber', async () => {
    await prime([channel('a')]);
    api.syncDelta.mockResolvedValueOnce(
      delta({ conversations: [compact('a', { lastMessageSeq: 9, prefs: prefs({ hidden: true }) })] }),
    );

    await run();

    expect(listed()?.[0]).toMatchObject({ prefs: { hidden: true }, hiddenAtSeq: 9 });
  });

  it('Run_DeltaWithAHiddenConversationOutsideTheList_DoesNotReadTheListAgain', async () => {
    await prime([channel('a')]);
    const refetch = vi.spyOn(queryClient, 'invalidateQueries');
    api.syncDelta.mockResolvedValueOnce(
      delta({ conversations: [compact('a'), compact('h', { prefs: prefs({ hidden: true }) })] }),
    );

    await run();

    expect(refetch).not.toHaveBeenCalled();
  });

  it('Run_DeltaWithAConversationThatShowsAgain_ReadsTheListAgain', async () => {
    await prime([channel('a')]);
    const refetch = vi.spyOn(queryClient, 'invalidateQueries');
    api.syncDelta.mockResolvedValueOnce(
      delta({ conversations: [compact('a'), compact('h', { prefs: prefs({}) })] }),
    );

    await run();

    expect(refetch).toHaveBeenCalledWith({ queryKey: conversationsKey(ORG) });
  });

  it('Run_DeltaThatDropsASection_ClearsItFromItsConversations', async () => {
    await prime([channel('a', { prefs: prefs({ sectionId: 's-atlas' }) })]);
    api.syncDelta.mockResolvedValueOnce(
      delta({
        conversations: [compact('a', { prefs: prefs({ sectionId: 's-atlas' }) })],
        sections: defaultSections(),
      }),
    );

    await run();

    expect(listed()?.[0]?.prefs?.sectionId).toBeNull();
  });

  it('Run_WithTheFlagOff_IgnoresPrefsAndSections', async () => {
    flags.prefs = false;
    await prime([channel('a')]);
    api.syncDelta.mockResolvedValueOnce(
      delta({ conversations: [compact('a', { prefs: prefs({ starred: true }) })], sections: [atlas] }),
    );

    await run();

    expect(listed()?.[0]?.prefs).toBeUndefined();
    expect(queryClient.getQueryData(sectionsKey(ORG))).toBeUndefined();
  });
});

describe('Snapshot', () => {
  it('Run_SnapshotWithPrefsAndSections_DrawsThemIncludingHiddenOnes', async () => {
    api.syncSnapshot.mockResolvedValueOnce({
      epoch: 'e1',
      cursor: 'snap',
      conversations: [
        snapConv('a', { prefs: prefs({ muted: true, mutedUntil: 'forever' }) }),
        snapConv('h', { prefs: prefs({ hidden: true }) }),
      ],
      sections: [...defaultSections(), atlas],
      next: null,
    } satisfies SnapshotPage);

    await run();

    expect(listed()?.map(({ id }) => id)).toEqual(['a', 'h']);
    expect(listed()?.[0]?.prefs?.muted).toBe(true);
    expect(listed()?.[1]).toMatchObject({ prefs: { hidden: true }, hiddenAtSeq: 5 });
    expect(readSections(queryClient, ORG)).toHaveLength(3);
  });
});

describe('Device cache', () => {
  it('SeedSections_AfterAPersistedChange_DrawsThemBeforeTheNetworkAndMarksThemStale', async () => {
    const context = { queryClient, store, scope: SCOPE, orgId: ORG };
    const persist = watchAndPersist(context);
    queryClient.setQueryData(sectionsKey(ORG), [...defaultSections(), atlas]);
    await vi.waitFor(async () => {
      expect(await readSectionsKv(store, SCOPE)).toHaveLength(3);
    });
    persist.stop();

    const fresh = new QueryClient();
    expect(await seedSections({ ...context, queryClient: fresh })).toBe(true);

    expect(fresh.getQueryData<SidebarSection[]>(sectionsKey(ORG))?.[2]).toEqual(atlas);
    expect(fresh.getQueryState(sectionsKey(ORG))?.dataUpdatedAt).toBe(0);
  });

  it('SeedSections_WithStoredJunk_DrawsNothing', async () => {
    await store.setKv(SCOPE, 'sections', [{ id: 5 }, 'x', { id: 'ok', kind: 'oops' }]);

    expect(await seedSections({ queryClient, store, scope: SCOPE, orgId: ORG })).toBe(false);
  });

  it('SignOut_ClearingTheCache_DeletesTheSections', async () => {
    await writeSectionsKv(store, SCOPE, [atlas]);

    await store.clear();

    expect(await readSectionsKv(store, SCOPE)).toBeUndefined();
  });
});
