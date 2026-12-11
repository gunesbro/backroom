import type { QueryClient } from '@tanstack/react-query';
import { allDmsScopeKey } from '../all-dms/list';
import type { Message } from '../api';
import { conversationsKey, messagesKey, type MessagePages } from '../queries';
import type { MetaMap, SyncStore } from '../sync/cache';
import { evictFromView, hideBelow, refetchHistory, setFloor } from './boundary';
import { refreshHiddenViews } from './stale-views';
import type { HistoryBoundary } from './types';

type Context = { queryClient: QueryClient; store: SyncStore; scope: string; orgId: string };

/** One conversation of a sync answer, with the boundary it carried (absent: nothing is hidden). */
export type BoundaryItem = {
  id: string;
  lastMessageSeq: number;
  historyBoundary?: HistoryBoundary | undefined;
};

/** Whether the messages held show a copy of an original elsewhere, which may be hidden now. */
const holdsCopies = (messages: readonly Message[]) =>
  messages.some((message) => message.forward && !message.forward.deleted && message.forward.hidden !== true);

/**
 * Applies the boundaries a sync answer carried (docs/contracts/phase-2.md, "Plan change"): what lies below a boundary
 * that moved forward is dropped from the screen and from the device cache, and a boundary that moved back (or went
 * away) makes the conversation read its history again. Nothing hidden stays in the device cache: the floor is set
 * first, so a write that finishes later is cut at it (and the writer checks the floor again after its write).
 *
 * A boundary that moved forward can also hide an original that a visible copy or quote shows (a quote of a message that
 * is no longer held, or a copy of a message of another conversation): the open conversation is read again, and what is
 * not open is forgotten, in memory and on the device. Returns the conversations whose device page was emptied: the caller's bookkeeping must not say they are cached. `meta` is the bookkeeping from before the sync (its `boundarySeq`
 * is the one last applied).
 */
export async function applyBoundaries(
  { queryClient, store, scope, orgId }: Context,
  items: readonly BoundaryItem[],
  meta: MetaMap,
): Promise<ReadonlySet<string>> {
  let refreshList = false;
  let movedForward = false;
  const handled = new Set<string>();
  const cleared = new Set<string>();
  for (const item of items) {
    const before = meta[item.id];
    const previous = before?.boundarySeq;
    const next = item.historyBoundary?.visibleFromSeq;
    setFloor(orgId, item.id, next ?? 0);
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

    movedForward = true;
    handled.add(item.id);
    if (item.historyBoundary) {
      const { unresolved } = await evictFromView(queryClient, orgId, item.id, item.historyBoundary);
      if (unresolved) refetchHistory(queryClient, orgId, item.id);
    }

    // Only a conversation that has cached messages is read from the device (a read counts as an access).
    if (before?.synced !== undefined && (await pruneDevice(store, scope, item.id, next)))
      cleared.add(item.id);
  }

  if (movedForward) {
    refreshHiddenViews(queryClient, orgId);
    // Copies elsewhere: a conversation whose own boundary did not move may hold a copy of an original that did.
    for (const query of queryClient.getQueryCache().findAll({ queryKey: ['orgs', orgId, 'conversations'] })) {
      const key = query.queryKey;
      if (key.length !== 5 || key[4] !== 'messages' || typeof key[3] !== 'string' || handled.has(key[3]))
        continue;
      const data = queryClient.getQueryData<MessagePages>(messagesKey(orgId, key[3]));
      if (data && holdsCopies(data.pages.flatMap((page) => page.messages)))
        refetchHistory(queryClient, orgId, key[3]);
    }

    for (const item of items) {
      const entry = meta[item.id];
      if (handled.has(item.id) || entry?.synced === undefined || entry.links !== true) continue;
      if (await pruneDevice(store, scope, item.id, item.historyBoundary?.visibleFromSeq ?? 0))
        cleared.add(item.id);
    }
  }

  if (refreshList) {
    void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
    void queryClient.invalidateQueries({ queryKey: [...allDmsScopeKey(orgId)] });
  }

  return cleared;
}

/**
 * Cuts the conversation's device page at the floor. A page whose kept messages still point at others that may be hidden
 * is emptied instead (read in full when opened). Returns whether the page was emptied.
 */
async function pruneDevice(store: SyncStore, scope: string, id: string, floor: number): Promise<boolean> {
  const cached = await store.getMessages(scope, id);
  if (!cached) return false;
  const { kept, dropped, unresolved } = hideBelow(cached, floor);
  if (unresolved) {
    await store.putPage(scope, id, []);
    return true;
  }

  const rewritten = kept.some((message, at) => message !== cached[dropped + at]);
  if (dropped > 0 || rewritten) await store.putPage(scope, id, kept);
  return false;
}
