import type { InfiniteData, QueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import type { Channel, Message, MessageCursor, MessagePage } from '../api';
import { messagesKey } from '../queries';
import {
  copyPossiblyHidden,
  hideBelow,
  quotePossiblyHidden,
  showsPossiblyHidden,
  type Moved,
  type MovedScope,
} from './floors';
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
    const same =
      messages.length === page.messages.length && messages.every((m, at) => m === page.messages[at]);
    pages.push(same ? page : { ...page, messages });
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

/**
 * Drops the messages below the boundary from the conversation's messages on screen, if it holds any. Reads under way are
 * cancelled first (an answer that lands later would bring them back; the page reader also cuts at the floor). Returns
 * what changed and whether the messages kept may still show something the move hid.
 */
export async function evictFromView(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  boundary: HistoryBoundary,
  moved: Moved,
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
      { ...moved, own: conversationId },
    ).unresolved;
    return next;
  });
  return { changed, unresolved };
}

/** Whether the conversation's messages on screen may show something the move hid. */
export function viewShowsPossiblyHidden(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  moved: Moved,
): boolean {
  const data = queryClient.getQueryData<Pages>(messagesKey(orgId, conversationId));
  if (!data) return false;
  const messages = data.pages.flatMap((page) => page.messages);
  const held = new Set(messages.map((message) => message.id));
  const scope: MovedScope = { ...moved, own: conversationId };
  return messages.some((message) => showsPossiblyHidden(message, held, scope));
}

/**
 * Takes the content of what may be hidden now out of the conversation's messages on screen (a quote becomes a deleted
 * one, a copy its placeholder) until the read that follows says what is true, so a read that fails leaves nothing
 * hidden shown.
 */
export function blankPossiblyHidden(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  moved: Moved,
): void {
  const scope: MovedScope = { ...moved, own: conversationId };
  queryClient.setQueryData<Pages>(messagesKey(orgId, conversationId), (data) => {
    if (!data) return data;
    const held = new Set(data.pages.flatMap((page) => page.messages.map((message) => message.id)));
    const blank = (message: Message): Message => {
      const { replyTo, forward } = message;
      const blankQuote =
        replyTo !== undefined && replyTo !== null && quotePossiblyHidden(replyTo, held, scope);
      const blankCopy = forward !== undefined && forward !== null && copyPossiblyHidden(forward, scope);
      if (!blankQuote && !blankCopy) return message;
      return {
        ...message,
        ...(blankQuote ? { replyTo: { messageId: replyTo.messageId, deleted: true } } : {}),
        ...(blankCopy ? { forward: { source: forward.source, deleted: false, hidden: true } } : {}),
      };
    };
    return { ...data, pages: data.pages.map((page) => ({ ...page, messages: page.messages.map(blank) })) };
  });
}

/**
 * The boundary moved back or went away, or a move may have hidden what a message shows: what the view holds is wrong or
 * too little. A conversation that is open is read again (its pages are refetched in place, no flash of an empty view);
 * one that is not is forgotten and read when it opens.
 */
export function refetchHistory(queryClient: QueryClient, orgId: string, conversationId: string): void {
  const queryKey = messagesKey(orgId, conversationId);
  const query = queryClient.getQueryCache().find({ queryKey, exact: true });
  if (!query) return;
  if (query.getObserversCount() > 0) void queryClient.invalidateQueries({ queryKey, exact: true });
  else queryClient.removeQueries({ queryKey, exact: true });
}
