import type { InfiniteData, QueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import type { Channel, Message, MessageCursor, MessagePage } from '../api';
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

/** A message that points at another one: a reply's quote, or a forwarded copy of an original that may be elsewhere. */
export const hasLink = (message: Message): boolean =>
  (message.replyTo !== undefined && message.replyTo !== null && !message.replyTo.deleted) ||
  (message.forward !== undefined && message.forward !== null && !message.forward.deleted);

/**
 * The messages with what lies below `seq` taken out, and the quotes of what was taken out shown as deleted (nothing of
 * the author or the text stays, in memory or on disk). `unresolved`: a kept message still quotes a message that is not
 * among those held (it may be hidden now) or is a copy of an original in another conversation (it may be hidden now);
 * only a read from the server knows, so the holder reads again or forgets them.
 */
export function hideBelow(
  messages: readonly Message[],
  seq: number,
): { kept: Message[]; dropped: number; unresolved: boolean } {
  const hidden = new Set<string>();
  const held = new Set<string>();
  for (const message of messages) (message.seq < seq ? hidden : held).add(message.id);
  const kept: Message[] = [];
  let unresolved = false;
  for (const message of messages) {
    if (message.seq < seq) continue;
    const quote = message.replyTo;
    if (quote && !quote.deleted && hidden.has(quote.messageId)) {
      kept.push({ ...message, replyTo: { messageId: quote.messageId, deleted: true } });
      continue;
    }

    if (quote && !quote.deleted && !held.has(quote.messageId)) unresolved = true;
    if (message.forward && !message.forward.deleted && message.forward.hidden !== true) unresolved = true;
    kept.push(message);
  }

  return { kept, dropped: messages.length - kept.length, unresolved };
}

/**
 * The pages without the messages below `seq`. Returns `data` itself when nothing is below it. When something was
 * dropped, the oldest page left ends at the boundary: no older page is asked for, and the notice shows.
 */
export function withoutHiddenBelow(data: Pages, seq: number, boundary: HistoryBoundary | undefined): Pages {
  const before = data.pages.flatMap((page) => page.messages);
  const { kept, dropped } = hideBelow(before, seq);
  const original = new Map(before.map((message) => [message.id, message]));
  const rewritten = kept.some((message) => original.get(message.id) !== message);
  if (dropped === 0 && !rewritten) return data;
  const byId = new Map(kept.map((message) => [message.id, message]));
  const pages: MessagePage[] = [];
  const pageParams: MessageCursor[] = [];
  for (const [index, page] of data.pages.entries()) {
    const messages = page.messages.flatMap((message) => byId.get(message.id) ?? []);
    // An emptied page goes, except the first one (the view keeps its place).
    if (messages.length === 0 && page.messages.length > 0 && index > 0) continue;
    pages.push(
      messages.length === page.messages.length && messages.every((m, at) => m === page.messages[at])
        ? page
        : { ...page, messages },
    );
    pageParams.push(data.pageParams[index]);
  }

  const last = pages.at(-1);
  if (last && dropped > 0) {
    pages[pages.length - 1] = {
      ...last,
      next: null,
      historyBoundaryReached: true,
      ...(boundary ? { historyBoundary: boundary } : {}),
    };
  }

  return { pages, pageParams };
}

/** A page of the server's answer without what lies below the floor (a read that was under way when the boundary moved). */
export function cutAtFloor(page: MessagePage, floor: number | undefined): MessagePage {
  if (floor === undefined || floor <= 0 || page.messages.every((message) => message.seq >= floor))
    return page;
  return {
    ...page,
    messages: hideBelow(page.messages, floor).kept,
    next: null,
    historyBoundaryReached: true,
  };
}

/**
 * Drops the messages below the boundary from the conversation's messages on screen, if it holds any. Reads under way are
 * cancelled first (an answer that lands later would bring them back; the page reader also cuts at the floor). Returns
 * what changed and whether the messages kept still point at others that may be hidden now.
 */
export async function evictFromView(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  boundary: HistoryBoundary,
): Promise<{ changed: boolean; unresolved: boolean }> {
  const queryKey = messagesKey(orgId, conversationId);
  if (!queryClient.getQueryData(queryKey)) return { changed: false, unresolved: false };
  await queryClient.cancelQueries({ queryKey, exact: true });
  let changed = false;
  let unresolved = false;
  queryClient.setQueryData<Pages>(queryKey, (data) => {
    if (!data) return data;
    const next = withoutHiddenBelow(data, boundary.visibleFromSeq, boundary);
    changed = next !== data;
    unresolved = hideBelow(
      next.pages.flatMap((page) => page.messages),
      boundary.visibleFromSeq,
    ).unresolved;
    return next;
  });
  return { changed, unresolved };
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

// The lowest seq each conversation may show, as the sync last heard it (0: nothing hidden). What is written to the
// device is cut at it, so a write that was under way when the boundary moved cannot bring a hidden message back. A
// conversation without an entry is unknown, and nothing of it is written (fail closed).
const floors = new Map<string, number>();
const MAX_FLOORS = 20_000;
const floorKey = (orgId: string, conversationId: string) => `${orgId}/${conversationId}`;

export function setFloor(orgId: string, conversationId: string, seq: number): void {
  const key = floorKey(orgId, conversationId);
  floors.delete(key);
  floors.set(key, seq);
  if (floors.size > MAX_FLOORS) {
    const oldest = floors.keys().next();
    if (!oldest.done) floors.delete(oldest.value);
  }
}

/** The floor the sync last set, or undefined when it has not (or the entry was dropped). */
export const knownFloor = (orgId: string, conversationId: string): number | undefined =>
  floors.get(floorKey(orgId, conversationId));

export const floorOf = (orgId: string, conversationId: string): number =>
  knownFloor(orgId, conversationId) ?? 0;

/** Forgets the floors of one organization (leaving it), or all of them (sign-out). */
export function forgetFloors(orgId?: string): void {
  if (orgId === undefined) floors.clear();
  else for (const key of [...floors.keys()]) if (key.startsWith(`${orgId}/`)) floors.delete(key);
}
