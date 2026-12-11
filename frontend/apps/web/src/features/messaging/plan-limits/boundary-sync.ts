import type { QueryClient } from '@tanstack/react-query';
import { allDmsScopeKey } from '../all-dms/list';
import { conversationsKey } from '../queries';
import type { MetaMap, SyncStore } from '../sync/cache';
import { evictFromView, refetchHistory, setFloor } from './boundary';
import type { HistoryBoundary } from './types';

type Context = { queryClient: QueryClient; store: SyncStore; scope: string; orgId: string };

/** One conversation of a sync answer, with the boundary it carried (absent: nothing is hidden). */
export type BoundaryItem = {
  id: string;
  lastMessageSeq: number;
  historyBoundary?: HistoryBoundary | undefined;
};

/**
 * Applies the boundaries a sync answer carried (docs/contracts/phase-2.md, "Plan change"): what lies below a boundary
 * that moved forward is dropped from the screen and from the device cache, and a boundary that moved back (or went
 * away) makes the conversation read its history again. Nothing hidden stays in the device cache: the write that
 * follows a sync is cut at the floor, and the list entries that say "no visible messages" are read again when one
 * changed. `meta` is the bookkeeping from before the sync (its `boundarySeq` is the one last applied).
 */
export async function applyBoundaries(
  { queryClient, store, scope, orgId }: Context,
  items: readonly BoundaryItem[],
  meta: MetaMap,
): Promise<void> {
  let refreshList = false;
  for (const item of items) {
    const before = meta[item.id];
    const previous = before?.boundarySeq;
    const next = item.historyBoundary?.visibleFromSeq;
    setFloor(orgId, item.id, next);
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

    if (item.historyBoundary) evictFromView(queryClient, orgId, item.id, item.historyBoundary);
    // Only a conversation that has cached messages is read from the device (a read counts as an access).
    if (before?.synced === undefined) continue;
    const cached = await store.getMessages(scope, item.id);
    if (cached?.some((message) => message.seq < next)) {
      await store.putPage(
        scope,
        item.id,
        cached.filter((message) => message.seq >= next),
      );
    }
  }

  if (refreshList) {
    void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
    void queryClient.invalidateQueries({ queryKey: [...allDmsScopeKey(orgId)] });
  }
}
