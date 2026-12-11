import type { InfiniteData, QueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import type { Channel, MessageCursor, MessagePage } from '../api';
import { messagesKey } from '../queries';
import type { HistoryBoundary } from './types';

// The client side of the plan's history boundary (docs/contracts/phase-2.md, "Sequence numbers", "History boundary"):
// messages with a `seq` below `visibleFromSeq` exist on the server but are hidden, so a client drops them from what it
// holds (screen and device) and never treats them as missing.

type Pages = InfiniteData<MessagePage, MessageCursor>;

/**
 * Whether the list should say "no visible messages" for a conversation: the list said `lastMessageAt: null`, or the
 * last sync's numbers show that its newest message lies below the boundary. A conversation without any message is not
 * that (it has nothing hidden).
 */
export function hasNoVisibleMessages(conversation: Channel): boolean {
  if (!config.planLimitsEnabled) return false;
  if (conversation.noVisibleMessages === true) return true;
  const boundary = conversation.historyBoundary;
  const newest = conversation.lastMessageSeq;
  return boundary !== undefined && newest !== undefined && newest > 0 && newest < boundary.visibleFromSeq;
}

/**
 * The pages without the messages below `seq`. Returns `data` itself when nothing is below it. When something was
 * dropped, the oldest page left ends at the boundary: no older page is asked for, and the notice shows.
 */
export function withoutHiddenBelow(data: Pages, seq: number, boundary: HistoryBoundary | undefined): Pages {
  let dropped = false;
  const pages: MessagePage[] = [];
  const pageParams: MessageCursor[] = [];
  for (const [index, page] of data.pages.entries()) {
    const kept = page.messages.filter((message) => message.seq >= seq);
    if (kept.length !== page.messages.length) dropped = true;
    // An emptied page goes, except the first one (the view keeps its place).
    if (kept.length === 0 && page.messages.length > 0 && index > 0) continue;
    pages.push(kept.length === page.messages.length ? page : { ...page, messages: kept });
    pageParams.push(data.pageParams[index]);
  }
  if (!dropped) return data;
  const last = pages.at(-1);
  if (last) {
    pages[pages.length - 1] = {
      ...last,
      next: null,
      historyBoundaryReached: true,
      ...(boundary ? { historyBoundary: boundary } : {}),
    };
  }

  return { pages, pageParams };
}

/** Drops the messages below the boundary from the conversation's messages on screen, if it holds any. Returns whether it changed. */
export function evictFromView(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  boundary: HistoryBoundary,
): boolean {
  let changed = false;
  queryClient.setQueryData<Pages>(messagesKey(orgId, conversationId), (data) => {
    if (!data) return data;
    const next = withoutHiddenBelow(data, boundary.visibleFromSeq, boundary);
    changed = next !== data;
    return next;
  });
  return changed;
}

/**
 * The boundary moved back or went away: what the view holds is too little. A conversation that is open is read again
 * (its pages are refetched in place, no flash of an empty view); one that is not is forgotten and read when it opens.
 */
export function refetchHistory(queryClient: QueryClient, orgId: string, conversationId: string): void {
  const queryKey = messagesKey(orgId, conversationId);
  const query = queryClient.getQueryCache().find({ queryKey, exact: true });
  if (!query) return;
  if (query.getObserversCount() > 0) void queryClient.invalidateQueries({ queryKey, exact: true });
  else queryClient.removeQueries({ queryKey, exact: true });
}

// The lowest seq each conversation may show, as the sync last heard it: what is written to the device is cut at it,
// so a write that was under way when the boundary moved cannot bring a hidden message back.
const floors = new Map<string, number>();
const MAX_FLOORS = 2000;
const floorKey = (orgId: string, conversationId: string) => `${orgId}/${conversationId}`;

export function setFloor(orgId: string, conversationId: string, seq: number | undefined): void {
  const key = floorKey(orgId, conversationId);
  floors.delete(key);
  if (seq === undefined) return;
  floors.set(key, seq);
  if (floors.size > MAX_FLOORS) {
    const oldest = floors.keys().next();
    if (!oldest.done) floors.delete(oldest.value);
  }
}

export const floorOf = (orgId: string, conversationId: string): number =>
  floors.get(floorKey(orgId, conversationId)) ?? 0;

export function forgetFloors(): void {
  floors.clear();
}
