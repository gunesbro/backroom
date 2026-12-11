import type { QueryClient } from '@tanstack/react-query';
import { allDmsScopeKey } from '../all-dms/list';
import type { Message } from '../api';
import { conversationsKey } from '../queries';
import { savedScopeKey } from '../saved/saved-cache';
import { readMeta, type MetaMap, type SyncStore } from '../sync/cache';
import { threadsScopeKey } from '../threads-list';
import { blankPossiblyHidden, evictFromView, refetchHistory, viewShowsPossiblyHidden } from './boundary';
import { hasLink, hideBelow, setFloor, type Moved } from './floors';
import { refreshHiddenViews } from './stale-views';
import type { HistoryBoundary } from './types';

type Context = { queryClient: QueryClient; store: SyncStore; scope: string; orgId: string };

/** One conversation of a sync answer, with the boundary it carried (absent: nothing is hidden). */
export type BoundaryItem = {
  id: string;
  lastMessageSeq: number;
  historyBoundary?: HistoryBoundary | undefined;
};

/** What applying the boundaries tells the caller's bookkeeping. */
export type BoundaryResult = {
  /** Conversations whose device page was emptied: they are not cached any more. */
  cleared: ReadonlySet<string>;
  /** Conversations whose device page was read: whether a message in it quotes or copies another. */
  links: ReadonlyMap<string, boolean>;
};

/** The ids of the conversations whose messages the held pages/lists show something of (shapes are read loosely). */
type PinsData = { pages?: { messages: Message[] }[] };
type SavedData = { pages?: { items: { conversationId: string; message: Message }[] }[] };

/**
 * Whether the memory holds, for a conversation whose boundary moved, a pin, a saved item or a followed thread's root
 * from below the new floor: a time-driven move that touches none of them leaves those views alone.
 */
function holdsBelowFloor(
  queryClient: QueryClient,
  orgId: string,
  floors: ReadonlyMap<string, number>,
): boolean {
  for (const query of queryClient.getQueryCache().findAll({ queryKey: ['orgs', orgId, 'conversations'] })) {
    const key = query.queryKey;
    const floor = typeof key[3] === 'string' ? floors.get(key[3]) : undefined;
    if (key.length !== 5 || key[4] !== 'pins' || floor === undefined) continue;
    const data = query.state.data as PinsData | undefined;
    if (data?.pages?.some((page) => page.messages.some((message) => message.seq < floor))) return true;
  }

  for (const query of queryClient.getQueryCache().findAll({ queryKey: savedScopeKey(orgId) })) {
    const data = query.state.data as SavedData | undefined;
    const below = data?.pages?.some((page) =>
      page.items.some((item) => item.message.seq < (floors.get(item.conversationId) ?? 0)),
    );
    if (below) return true;
  }

  const rootConversation = new Map<string, string>();
  for (const query of queryClient
    .getQueryCache()
    .findAll({ queryKey: [...threadsScopeKey(orgId), 'list'] })) {
    const data = query.state.data as {
      pages?: { threads: { rootMessageId: string; conversationId: string }[] }[];
    };
    for (const page of data.pages ?? []) {
      for (const thread of page.threads) rootConversation.set(thread.rootMessageId, thread.conversationId);
    }
  }

  for (const query of queryClient.getQueryCache().findAll({ queryKey: ['orgs', orgId, 'thread-roots'] })) {
    const root = query.state.data as Message | undefined;
    const rootId = query.queryKey[3];
    const conversation = typeof rootId === 'string' ? rootConversation.get(rootId) : undefined;
    if (root && conversation !== undefined && root.seq < (floors.get(conversation) ?? 0)) return true;
  }

  return false;
}

/**
 * Applies the boundaries a sync answer carried (docs/contracts/phase-2.md, "Plan change"): what lies below a boundary
 * that moved forward is dropped from the screen and from the device cache, and a boundary that moved back (or went
 * away) makes the conversation read its history again. Nothing hidden stays in the device cache: the floor is set
 * first, so a write that finishes later is cut at it (and the writer checks the floor again after its write).
 *
 * A boundary that moved forward can also hide an original that a visible copy or quote shows. Time moves boundaries
 * almost every sync, so only what can really be affected is touched: a copy whose original lies in a conversation that
 * moved (or is not linked), a quote of a message not held in a conversation that moved. Those are read again when the
 * conversation is open, and forgotten (memory and device) when it is not. Pins, saved items and thread roots are
 * refreshed only when one of them lies below a floor. `meta` is the bookkeeping from before the sync (its `boundarySeq`
 * is the one last applied).
 */
export async function applyBoundaries(
  { queryClient, store, scope, orgId }: Context,
  items: readonly BoundaryItem[],
  meta: MetaMap,
  /** `planChange`: the sync that follows a change of the plan's limit (not a plain passing of time): every original may be hidden. */
  options: { planChange?: boolean } = {},
): Promise<BoundaryResult> {
  const movedForward = (item: BoundaryItem) => {
    const next = item.historyBoundary?.visibleFromSeq;
    const previous = meta[item.id]?.boundarySeq;
    return next !== undefined && (previous === undefined || next > previous);
  };
  const movedItems = items.filter(movedForward);
  const cutoffs = movedItems.map((item) => Date.parse(item.historyBoundary?.visibleFrom ?? ''));
  const moved: Moved = {
    moved: new Set(movedItems.map((item) => item.id)),
    // Plain time passing: an original posted after the new cutoff cannot be newly hidden.
    cutoff:
      options.planChange === true || cutoffs.length === 0 || cutoffs.some(Number.isNaN)
        ? undefined
        : Math.max(...cutoffs),
  };
  const floors = new Map<string, number>();
  for (const item of items) {
    if (moved.moved.has(item.id) && item.historyBoundary)
      floors.set(item.id, item.historyBoundary.visibleFromSeq);
  }

  // The floors first, before the bookkeeping is looked at again: a write that finishes after this sees them, one that
  // finished before is in the bookkeeping read below.
  for (const item of items) setFloor(orgId, item.id, item.historyBoundary?.visibleFromSeq ?? 0);
  const current = await readMeta(store, scope);
  let refreshList = false;
  const handled = new Set<string>();
  const cleared = new Set<string>();
  const links = new Map<string, boolean>();
  const prune = async (id: string, floor: number) => {
    const result = await pruneDevice(store, scope, id, floor, moved);
    if (result === undefined) return;
    links.set(id, result.links);
    if (result.cleared) cleared.add(id);
  };
  for (const item of items) {
    const before = meta[item.id];
    const previous = before?.boundarySeq;
    const next = item.historyBoundary?.visibleFromSeq;
    const hidden = next !== undefined && item.lastMessageSeq > 0 && item.lastMessageSeq < next;
    const wasHidden =
      previous !== undefined && (before?.lastMessageSeq ?? 0) > 0 && (before?.lastMessageSeq ?? 0) < previous;
    if (hidden !== wasHidden) refreshList = true;
    if (previous === next) continue;
    if (next === undefined || (previous !== undefined && next < previous)) {
      refreshList = true;
      refetchHistory(queryClient, orgId, item.id);
      continue;
    }

    handled.add(item.id);
    if (item.historyBoundary) {
      const { unresolved } = await evictFromView(queryClient, orgId, item.id, item.historyBoundary, moved);
      if (unresolved) forgetOrRead(queryClient, orgId, item.id, moved);
    }

    // Only a conversation that has cached messages is read from the device (a read counts as an access).
    if (current[item.id]?.synced !== undefined) await prune(item.id, next);
  }

  if (moved.moved.size > 0) {
    if (holdsBelowFloor(queryClient, orgId, floors)) refreshHiddenViews(queryClient, orgId);
    // Copies elsewhere: a conversation whose own boundary did not move may hold a copy of an original that did.
    for (const query of queryClient.getQueryCache().findAll({ queryKey: ['orgs', orgId, 'conversations'] })) {
      const key = query.queryKey;
      if (key.length !== 5 || key[4] !== 'messages' || typeof key[3] !== 'string' || handled.has(key[3]))
        continue;
      if (viewShowsPossiblyHidden(queryClient, orgId, key[3], moved))
        forgetOrRead(queryClient, orgId, key[3], moved);
    }

    for (const item of items) {
      const entry = current[item.id];
      // A page cached before the flag existed (`links` unknown) is looked at once, like one that has links.
      if (handled.has(item.id) || entry?.synced === undefined || entry.links === false) continue;
      await prune(item.id, item.historyBoundary?.visibleFromSeq ?? 0);
    }
  }

  if (refreshList) {
    void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
    void queryClient.invalidateQueries({ queryKey: [...allDmsScopeKey(orgId)] });
  }

  return { cleared, links };
}

/** An open conversation shows no content that may be hidden while it is read again; one that is not open is forgotten. */
function forgetOrRead(queryClient: QueryClient, orgId: string, id: string, moved: Moved): void {
  blankPossiblyHidden(queryClient, orgId, id, moved);
  refetchHistory(queryClient, orgId, id);
}

/**
 * Cuts the conversation's device page at the floor. A page whose kept messages may still show something the move hid is
 * emptied instead (read in full when opened). Returns undefined when nothing is cached, else whether the page was
 * emptied and whether it holds messages that quote or copy others.
 */
async function pruneDevice(
  store: SyncStore,
  scope: string,
  id: string,
  floor: number,
  moved: Moved,
): Promise<{ cleared: boolean; links: boolean } | undefined> {
  const cached = await store.getMessages(scope, id);
  if (!cached) return undefined;
  const { kept, dropped, unresolved } = hideBelow(cached, floor, { ...moved, own: id });
  if (unresolved) {
    await store.putPage(scope, id, []);
    return { cleared: true, links: false };
  }

  const rewritten = kept.some((message, at) => message !== cached[dropped + at]);
  if (dropped > 0 || rewritten) await store.putPage(scope, id, kept);
  return { cleared: false, links: kept.some(hasLink) };
}
