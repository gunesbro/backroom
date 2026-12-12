import type { QueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import { ApiError } from '@/shared/http';
import type { Channel, ConversationKind, MessagingApi } from '../api';
import { forgetConversation } from '../live-cache';
import { conversationsKey, type ConversationPages } from '../queries';
import { forgetSeqs } from '../seq-memory';
import { applySyncedSections, withSyncedPrefs } from '../sidebar/sidebar-cache';
import type { SidebarSection } from '../sidebar/types';
import { threadsScopeKey } from '../threads-list';
import { applyBoundaries } from '../plan-limits/boundary-sync';
import { purgeConversationFrom, readList, readMeta, updateMeta, type MetaMap, type SyncStore } from './cache';
import type { HistoryBoundary } from '../plan-limits/types';
import type { DeltaPage, SnapshotConversation, SyncConversation, SyncReadState } from './types';

// The sync engine of one organization (ADR 0011, "Sync: snapshot plus delta"; docs/contracts/phase-2.md, "Client
// details (step 15)"). One run walks the delta (or, when the cursor is no use, the snapshot), applies it to the query
// cache and to the device cache in one go, and only then stores the cursor, so a run that fails halfway is simply
// repeated. Live events that arrive while a run is under way wait for it (`defer`).

export type SyncTrigger = 'start' | 'reconnect' | 'visible' | 'manual' | 'boundary';

/** A `pending` answer is asked again after this long, at most `MAX_PENDING_RETRIES` times (the writer is catching up). */
export const PENDING_RETRY_MS = 2000;
export const MAX_PENDING_RETRIES = 3;
/** The walk's own bound: 20 pages of conversations at the 10,000 membership limit and the feed rows before them. */
export const MAX_WALK_PAGES = 200;
/** Live events held while a run is under way; more than this are dropped and the run is repeated, which re-derives them. */
export const MAX_DEFERRED_EVENTS = 2000;

export type EngineOptions = {
  api: MessagingApi;
  queryClient: QueryClient;
  store: SyncStore;
  /** `scopeOf(cellId, orgId)`. */
  scope: string;
  orgId: string;
  /** The person's membership of a conversation ended: the view closes it. Called before anything is deleted from disk. */
  onRemoved?: ((conversationId: string) => void) | undefined;
  /** Cached conversations whose changes moved at this sync (the open one is caught up at once). */
  onChanged?: ((conversationIds: readonly string[]) => void) | undefined;
  /** Device pages the boundary emptied: the holder forgets what it knows of having written them. */
  onCleared?: ((conversationIds: ReadonlySet<string>) => void) | undefined;
  /** The server has no sync: the holder stops writing the cache. */
  onUnavailable?: (() => void) | undefined;
  /** Waits; the only timer. Rejects when the signal aborts. Tests replace it. */
  wait?: ((ms: number, signal: AbortSignal) => Promise<void>) | undefined;
};

/** What the bookkeeping says after the boundaries were applied: emptied device pages are not cached, read ones know their links. */
function settleBoundaryBookkeeping(
  next: MetaMap,
  cleared: ReadonlySet<string>,
  links: ReadonlyMap<string, boolean>,
): void {
  for (const [id, value] of links) {
    const entry = next[id];
    if (entry) next[id] = { ...entry, links: value };
  }

  for (const id of cleared) {
    const entry = next[id];
    if (!entry) continue;
    next[id] = {
      changeSeq: entry.changeSeq,
      lastMessageSeq: entry.lastMessageSeq,
      ...(entry.boundarySeq === undefined ? {} : { boundarySeq: entry.boundarySeq }),
    };
  }
}

export interface SyncEngine {
  /** Runs a sync now, or after the one that is running (any number of triggers meanwhile make one more run). Never rejects. */
  run: (trigger: SyncTrigger) => Promise<void>;
  /** Runs the action now, or after the run that is under way. */
  defer: (action: () => void) => void;
  readonly running: boolean;
  /** True once the server said it has no sync (its flag is off): the cache was dropped and nothing more happens. */
  readonly unavailable: boolean;
  /** Deletes a conversation's cached content (access lost): the device cache, the query cache, and the open view. */
  purgeConversation: (conversationId: string) => Promise<void>;
  dispose: () => void;
}

/**
 * The bookkeeping a sync writes, over what is stored now: an entry the run read and that is gone now was purged in the
 * meantime (access ended), and is not brought back.
 */
function mergeMeta(next: MetaMap, read: MetaMap, current: MetaMap): MetaMap {
  return Object.fromEntries(Object.entries(next).filter(([id]) => !(id in read) || id in current));
}

class WalkTooLong extends Error {}

const isResync = (error: unknown) => error instanceof ApiError && error.code === 'messaging.resync_required';
const isUnavailable = (error: unknown) =>
  error instanceof ApiError && error.code === 'messaging.sync_unavailable';

const sleep = (ms: number, signal: AbortSignal) =>
  new Promise<void>((resolve, reject) => {
    if (signal.aborted) {
      reject(new DOMException('Aborted', 'AbortError'));
      return;
    }

    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort);
      resolve();
    }, ms);
    const onAbort = () => {
      clearTimeout(timer);
      reject(new DOMException('Aborted', 'AbortError'));
    };
    signal.addEventListener('abort', onAbort, { once: true });
  });

type DeltaWalk = {
  epoch: string;
  cursor: string;
  conversations: SyncConversation[];
  removedIds: Set<string>;
  kinds: Set<string>;
  pending: boolean;
  sections: SidebarSection[] | undefined;
};

type SnapshotWalk = {
  epoch: string;
  cursor: string;
  conversations: SnapshotConversation[];
  hasThreads: boolean;
  sections: SidebarSection[] | undefined;
};

const toReadState = (state: SyncReadState) => ({
  lastReadSeq: state.lastReadSeq,
  version: state.version,
  unreadCount: state.unreadCount,
});

/** The boundary a conversation of an answer carries, only with the feature on. */
const boundaryOf = (item: { historyBoundary?: HistoryBoundary | undefined }) =>
  config.planLimitsEnabled ? item.historyBoundary : undefined;

const boundarySeqOf = (item: { historyBoundary?: HistoryBoundary | undefined }) => {
  const boundary = boundaryOf(item);
  return boundary ? { boundarySeq: boundary.visibleFromSeq } : {};
};

/** The list entry with the boundary of the answer: what an earlier "no visible messages" read said is dropped with it. */
function withBoundary(item: Channel, boundary: HistoryBoundary | undefined): Channel {
  if (!config.planLimitsEnabled) return item;
  const rest: Channel = { ...item };
  delete rest.historyBoundary;
  delete rest.noVisibleMessages;
  return boundary ? { ...rest, historyBoundary: boundary } : rest;
}

const shownInList = (conversation: { kind: string; archived: boolean }) =>
  !conversation.archived && conversation.kind !== 'thread';

/** The conversation list of the query cache; undefined while it is not loaded. */
function listedConversations(queryClient: QueryClient, orgId: string) {
  const data = queryClient.getQueryData<ConversationPages>(conversationsKey(orgId));
  if (!data) return undefined;
  return {
    items: data.pages.flatMap((page) => page.conversations),
    complete: data.pages.at(-1)?.next === null,
  };
}

export function createSyncEngine(options: EngineOptions): SyncEngine {
  const { api, queryClient, store, scope, orgId } = options;
  const wait = options.wait ?? sleep;
  const lifetime = new AbortController();
  let current: Promise<void> | undefined;
  let again = false;
  let unavailable = false;
  let deferred: (() => void)[] = [];
  let overflowed = false;
  // A run asked for by the event of a plan change (not by time passing): every original may be hidden by it.
  let planChangePending = false;
  let planChangeRun = false;

  async function purgeIds(ids: readonly string[]): Promise<void> {
    if (ids.length === 0) return;
    // The screen first: what is on it must not outlive the access. Then the device cache.
    for (const id of ids) {
      options.onRemoved?.(id);
      forgetConversation(queryClient, orgId, id);
    }

    await Promise.all(ids.map((id) => purgeConversationFrom(store, scope, id)));
  }

  /** Every conversation id the device may hold something of. */
  async function knownIds(meta: MetaMap): Promise<Set<string>> {
    const ids = new Set(Object.keys(meta));
    for (const item of (await readList(store, scope))?.conversations ?? []) ids.add(item.id);
    for (const item of listedConversations(queryClient, orgId)?.items ?? []) ids.add(item.id);
    return ids;
  }

  async function walkDelta(since: string, signal: AbortSignal): Promise<DeltaWalk> {
    const result: DeltaWalk = {
      epoch: '',
      cursor: '',
      conversations: [],
      removedIds: new Set(),
      kinds: new Set(),
      pending: false,
      sections: undefined,
    };
    let token: string | undefined = since;
    for (let page = 0; page < MAX_WALK_PAGES; page += 1) {
      const answer: DeltaPage = await api.syncDelta(orgId, token, signal);
      result.epoch = answer.epoch;
      for (const row of answer.activity) {
        result.kinds.add(row.kind);
        if (row.kind === 'removed' && row.conversationId) result.removedIds.add(row.conversationId);
      }

      result.conversations.push(...answer.conversations);
      result.pending ||= answer.pending;
      // `degraded` needs nothing here: the compact state comes from the source tables, correct without the feed.
      if (answer.next === null) {
        if (answer.cursor === null) throw new WalkTooLong();
        result.sections = answer.sections;
        result.cursor = answer.cursor;
        return result;
      }

      token = answer.next;
    }

    throw new WalkTooLong();
  }

  async function walkSnapshot(signal: AbortSignal): Promise<SnapshotWalk> {
    const result: SnapshotWalk = {
      epoch: '',
      cursor: '',
      conversations: [],
      hasThreads: false,
      sections: undefined,
    };
    let token: string | undefined;
    for (let page = 0; page < MAX_WALK_PAGES; page += 1) {
      const answer = await api.syncSnapshot(orgId, token, signal);
      if (page === 0) {
        result.epoch = answer.epoch;
        result.cursor = answer.cursor;
        result.hasThreads = answer.followedThreads !== undefined;
        result.sections = answer.sections;
      } else if (answer.epoch !== result.epoch) {
        // A restore in the middle of the walk: the pages do not belong together.
        throw new ApiError(409, 'messaging.resync_required');
      }

      result.conversations.push(...answer.conversations);
      if (answer.next === null) return result;
      token = answer.next;
    }

    throw new WalkTooLong();
  }

  /** The state of the query cache and the device cache after a delta. */
  async function applyDelta(walk: DeltaWalk, meta: MetaMap, known: ReadonlySet<string>): Promise<void> {
    const compact = new Map(walk.conversations.map((item) => [item.conversationId, item]));
    const removed = new Set<string>(walk.removedIds);
    for (const id of known) if (!compact.has(id)) removed.add(id);
    await purgeIds([...removed]);

    const listed = listedConversations(queryClient, orgId);
    let refreshList = false;
    if (listed) {
      const inList = new Set(listed.items.map(({ id }) => id));
      for (const item of compact.values()) {
        // A hidden conversation is not in the default list, and stays out of it until its prefs change.
        if (config.sidebarPrefsEnabled && item.prefs?.hidden === true && !inList.has(item.conversationId))
          continue;
        if (!inList.has(item.conversationId) ? listed.complete && shownInList(item) : !shownInList(item))
          refreshList = true;
      }
    }

    queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
      if (!data) return data;
      let changed = false as boolean;
      const pages = data.pages.map((page) => {
        let pageChanged = false as boolean;
        const conversations = page.conversations.map((item) => {
          const state = compact.get(item.id);
          if (!state) return item;
          const readState =
            config.readStateEnabled &&
            state.readState &&
            (item.readState === undefined || state.readState.version >= item.readState.version)
              ? toReadState(state.readState)
              : item.readState;
          const same =
            item.changeSeq === state.changeSeq &&
            item.lastMessageSeq === state.lastMessageSeq &&
            item.readState?.lastReadSeq === readState?.lastReadSeq &&
            item.readState?.version === readState?.version &&
            item.readState?.unreadCount === readState?.unreadCount &&
            item.historyBoundary?.visibleFromSeq === boundaryOf(state)?.visibleFromSeq;
          const merged =
            config.sidebarPrefsEnabled && state.prefs
              ? withSyncedPrefs(item, state.prefs, state.lastMessageSeq)
              : item;
          if (same && merged === item) return item;
          pageChanged = true;
          return {
            ...withBoundary(merged, boundaryOf(state)),
            changeSeq: state.changeSeq,
            lastMessageSeq: state.lastMessageSeq,
            ...(readState ? { readState } : {}),
          };
        });
        if (!pageChanged) return page;
        changed = true;
        return { ...page, conversations };
      });
      return changed ? { ...data, pages } : data;
    });

    if (config.sidebarPrefsEnabled && walk.sections) applySyncedSections(queryClient, orgId, walk.sections);

    // The bookkeeping: what each conversation's numbers are now, and which cached ones fell behind.
    const next: MetaMap = {};
    const moved: string[] = [];
    for (const item of compact.values()) {
      const before = meta[item.conversationId];
      next[item.conversationId] = {
        changeSeq: item.changeSeq,
        lastMessageSeq: item.lastMessageSeq,
        ...(before?.synced === undefined ? {} : { synced: before.synced }),
        ...boundarySeqOf(item),
        ...(before?.links === undefined ? {} : { links: before.links }),
      };
      if (before?.synced !== undefined && item.changeSeq > before.synced) moved.push(item.conversationId);
    }

    if (config.planLimitsEnabled) {
      const { cleared, links } = await applyBoundaries(
        { queryClient, store, scope, orgId },
        walk.conversations.map((item) => ({
          id: item.conversationId,
          lastMessageSeq: item.lastMessageSeq,
          historyBoundary: item.historyBoundary,
        })),
        meta,
        { planChange: planChangeRun },
      );
      settleBoundaryBookkeeping(next, cleared, links);
      options.onCleared?.(cleared);
    }

    await updateMeta(store, scope, (current) => mergeMeta(next, meta, current));

    if (refreshList || walk.kinds.has('added')) {
      void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
    }

    if (config.threadsEnabled && (walk.kinds.has('thread_reply') || walk.kinds.has('mention'))) {
      void queryClient.invalidateQueries({ queryKey: threadsScopeKey(orgId) });
    }

    if (moved.length > 0) options.onChanged?.(moved);
  }

  async function applySnapshot(
    walk: SnapshotWalk,
    meta: MetaMap,
    epochChanged: boolean,
    known: ReadonlySet<string>,
  ): Promise<void> {
    if (epochChanged) {
      // The seqs of the old epoch are no use: nothing cached of this organization is trusted, on disk or on screen.
      await store.purgeCell(scope);
      forgetSeqs();
      void queryClient.resetQueries({
        queryKey: ['orgs', orgId, 'conversations'],
        predicate: (query) => query.queryKey[4] === 'messages',
      });
      meta = {};
    }

    const ids = new Set(walk.conversations.map(({ id }) => id));
    // Only what was known before the walk began can have been lost; a conversation joined meanwhile is not in it.
    await purgeIds([...known].filter((id) => !ids.has(id)));

    const items: Channel[] = walk.conversations.filter(shownInList).map((item) => ({
      id: item.id,
      kind: item.kind as ConversationKind,
      name: item.name ?? '',
      createdAt: item.createdAt,
      changeSeq: item.changeSeq,
      lastMessageSeq: item.lastMessageSeq,
      ...(config.readStateEnabled && item.readState ? { readState: toReadState(item.readState) } : {}),
      ...(boundaryOf(item) ? { historyBoundary: boundaryOf(item) } : {}),
      ...(item.participantAccountIds ? { participantAccountIds: item.participantAccountIds } : {}),
      ...(config.sidebarPrefsEnabled && item.prefs
        ? {
            prefs: item.prefs,
            ...(item.prefs.hidden ? { hiddenAtSeq: item.lastMessageSeq } : {}),
          }
        : {}),
    }));
    const joined = (listedConversations(queryClient, orgId)?.items ?? []).filter(
      ({ id }) => !ids.has(id) && !known.has(id),
    );
    queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), {
      pages: [{ conversations: [...items, ...joined], next: null, epoch: walk.epoch }],
      pageParams: [undefined],
    });

    if (config.sidebarPrefsEnabled && walk.sections) applySyncedSections(queryClient, orgId, walk.sections);

    const next: MetaMap = {};
    const moved: string[] = [];
    for (const item of walk.conversations) {
      const before = meta[item.id];
      next[item.id] = {
        changeSeq: item.changeSeq,
        lastMessageSeq: item.lastMessageSeq,
        ...(before?.synced === undefined ? {} : { synced: before.synced }),
        ...boundarySeqOf(item),
        ...(before?.links === undefined ? {} : { links: before.links }),
      };
      if (before?.synced !== undefined && item.changeSeq > before.synced) moved.push(item.id);
    }

    if (config.planLimitsEnabled) {
      const { cleared, links } = await applyBoundaries(
        { queryClient, store, scope, orgId },
        walk.conversations.map((item) => ({
          id: item.id,
          lastMessageSeq: item.lastMessageSeq,
          historyBoundary: item.historyBoundary,
        })),
        meta,
        { planChange: planChangeRun },
      );
      settleBoundaryBookkeeping(next, cleared, links);
      options.onCleared?.(cleared);
    }

    await updateMeta(store, scope, (current) => mergeMeta(next, meta, current));
    if (walk.hasThreads || config.threadsEnabled) {
      void queryClient.invalidateQueries({ queryKey: threadsScopeKey(orgId) });
    }

    if (moved.length > 0) options.onChanged?.(moved);
  }

  async function resync(
    signal: AbortSignal,
    storedEpoch: string | undefined,
    known: ReadonlySet<string>,
  ): Promise<void> {
    const meta = await readMeta(store, scope);
    const walk = await walkSnapshot(signal);
    await applySnapshot(walk, meta, storedEpoch !== undefined && storedEpoch !== walk.epoch, known);
    await store.setCursors(scope, { epoch: walk.epoch, feedCursor: walk.cursor });
  }

  async function runOnce(signal: AbortSignal): Promise<void> {
    planChangeRun = planChangePending;
    planChangePending = false;
    const cursors = await store.getCursors(scope);
    // What is known now, before any page is asked for: only these can be found missing from the answer.
    const known = await knownIds(await readMeta(store, scope));
    if (cursors.feedCursor === undefined || cursors.epoch === undefined) {
      await resync(signal, cursors.epoch, known);
      return;
    }

    let walk: DeltaWalk | undefined;
    try {
      for (let attempt = 0; ; attempt += 1) {
        walk = await walkDelta(cursors.feedCursor, signal);
        if (!walk.pending || attempt >= MAX_PENDING_RETRIES) break;
        await wait(PENDING_RETRY_MS, signal);
      }
    } catch (error) {
      if (isResync(error) || error instanceof WalkTooLong) {
        await resync(signal, cursors.epoch, known);
        return;
      }

      throw error;
    }

    if (walk.epoch !== cursors.epoch) {
      await resync(signal, cursors.epoch, known);
      return;
    }

    await applyDelta(walk, await readMeta(store, scope), known);
    // Only now: a run that failed before this point is repeated from the same cursor.
    await store.setCursors(scope, { feedCursor: walk.cursor });
  }

  async function runGuarded(): Promise<void> {
    try {
      await runOnce(lifetime.signal);
    } catch (error) {
      if (isUnavailable(error)) {
        // The server has no sync: nothing on this device can be checked, so nothing stays on it.
        unavailable = true;
        options.onUnavailable?.();
        await store.purgeCell(scope);
        return;
      }
      if (isResync(error)) {
        // A snapshot that could not be completed (a restore during the walk): the next trigger starts it again.
        return;
      }
      // Anything else (offline, a failed read): the next trigger tries again. No content is in an error.
    }
  }

  function flush(): void {
    const actions = deferred;
    deferred = [];
    for (const action of actions) action();
  }

  async function loop(): Promise<void> {
    try {
      do {
        again = false;
        if (!unavailable && !lifetime.signal.aborted) await runGuarded();
        if (overflowed) {
          // Events were dropped while the run was under way: another run re-derives them.
          overflowed = false;
          again = true;
        }

        flush();
      } while (again && !unavailable && !lifetime.signal.aborted);
    } finally {
      current = undefined;
    }
  }

  return {
    run: (trigger) => {
      if (trigger === 'boundary') planChangePending = true;
      if (current) {
        again = true;
        return current;
      }

      current = loop();
      return current;
    },
    defer: (action) => {
      if (!current) {
        action();
        return;
      }

      if (deferred.length >= MAX_DEFERRED_EVENTS) {
        overflowed = true;
        return;
      }

      deferred.push(action);
    },
    get running() {
      return current !== undefined;
    },
    get unavailable() {
      return unavailable;
    },
    purgeConversation: (conversationId) => purgeIds([conversationId]),
    dispose: () => {
      lifetime.abort();
      flush();
    },
  };
}
