import type { InfiniteData, QueryClient } from '@tanstack/react-query';
import type { Channel, ConversationPage, Message, ReadState } from './api';
import { conversationsKey, messagesKey, type ConversationPages, type MessagePages } from './queries';

// Read state in the query cache (docs/contracts/phase-2.md, flow 3 and "Server details (step 11)"). The conversation
// list carries `readState` per item; everything here changes one item and leaves the others as they are, so a read
// re-renders one sidebar row, never the whole list.

/** The server counts unread messages up to this many; more shows as "99+". */
export const MAX_UNREAD = 100;

/** How long a burst of changes waits before the conversation list is read again. */
const REFRESH_DELAY_MS = 1000;

/**
 * What a change of the read position gives: a higher `version` is adopted as it is (an explicit change, or a rejoin);
 * within one `version` the highest `lastReadSeq` wins (concurrent automatic reads share a version and are not ordered
 * by it); a lower `version` is old news.
 */
export function mergePosition(
  current: Pick<ReadState, 'lastReadSeq' | 'version'>,
  incoming: Pick<ReadState, 'lastReadSeq' | 'version'>,
): Pick<ReadState, 'lastReadSeq' | 'version'> {
  if (incoming.version > current.version) return incoming;
  if (incoming.version < current.version) return current;
  return incoming.lastReadSeq > current.lastReadSeq ? incoming : current;
}

/** The cell epoch the conversation list was read at, which every read state change must carry. */
export function listEpoch(queryClient: QueryClient, orgId: string): string | undefined {
  return queryClient.getQueryData<ConversationPages>(conversationsKey(orgId))?.pages[0]?.epoch;
}

/** The person's read state of one conversation, from the cached list. */
export function readStateOf(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
): ReadState | undefined {
  return findItem(queryClient.getQueryData<ConversationPages>(conversationsKey(orgId)), conversationId)
    ?.readState;
}

function findItem(data: ConversationPages | undefined, conversationId: string): Channel | undefined {
  for (const page of data?.pages ?? []) {
    const found = page.conversations.find(({ id }) => id === conversationId);
    if (found) return found;
  }

  return undefined;
}

/**
 * Replaces the read state of one listed conversation by what `change` makes of it. Nothing changes (and nothing is
 * drawn again) when the conversation is not listed, has no read state, or `change` answers the same object.
 */
function changeReadState(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  change: (current: ReadState) => ReadState,
): boolean {
  const result = { changed: false };
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    if (!data) return data;
    for (const [pageIndex, page] of data.pages.entries()) {
      const at = page.conversations.findIndex(({ id }) => id === conversationId);
      const item = page.conversations[at];
      if (!item?.readState) continue;
      const next = change(item.readState);
      if (next === item.readState) return data;
      result.changed = true;
      const conversations = page.conversations.with(at, { ...item, readState: next });
      return { ...data, pages: data.pages.with(pageIndex, { ...page, conversations }) };
    }

    return data;
  });
  return result.changed;
}

/**
 * The unread count the loaded messages give for a position: the messages after it that are not deleted and not the
 * person's own, up to `MAX_UNREAD`. It is known only when the newest messages are loaded and reach back to the
 * position; otherwise undefined.
 */
export function countUnread(
  data: MessagePages | undefined,
  lastReadSeq: number,
  ownAccountId: string | undefined,
): number | undefined {
  if (!data || ownAccountId === undefined || data.pageParams[0] !== undefined) return undefined;
  const newestFirst = data.pages.flatMap((page) => page.messages);
  const newest = newestFirst[0];
  if (!newest) return undefined;
  if (newest.seq <= lastReadSeq) return 0;
  const last = data.pages.at(-1);
  const oldest = newestFirst.at(-1);
  // The loaded messages must reach the position (or the start of the conversation).
  if (last?.next !== null && (!oldest || oldest.seq > lastReadSeq + 1)) return undefined;
  let count = 0;
  for (const message of newestFirst) {
    if (message.seq <= lastReadSeq) break;
    if (!message.deletedAt && message.authorAccountId !== ownAccountId) count += 1;
  }

  return Math.min(count, MAX_UNREAD);
}

const refreshTimers = new Map<string, ReturnType<typeof setTimeout>>();
const MAX_REFRESH_TIMERS = 50;

/** Reads the conversation list again soon: a burst of changes makes one read (a change that cannot be counted locally). */
export function scheduleListRefresh(queryClient: QueryClient, orgId: string): void {
  if (refreshTimers.has(orgId) || refreshTimers.size >= MAX_REFRESH_TIMERS) return;
  refreshTimers.set(
    orgId,
    setTimeout(() => {
      refreshTimers.delete(orgId);
      void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
    }, REFRESH_DELAY_MS),
  );
}

/** Drops a pending refresh (the workspace of the organization is closing). */
export function cancelListRefresh(orgId: string): void {
  clearTimeout(refreshTimers.get(orgId));
  refreshTimers.delete(orgId);
}

/**
 * Takes a position (an answer, a stale answer's state, or a live `ReadStateChanged`) into the listed conversation,
 * with `mergePosition`'s rules, and brings its unread count along: counted from the loaded messages when they allow it,
 * else read from the server soon.
 */
export function applyPosition(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  incoming: Pick<ReadState, 'lastReadSeq' | 'version'>,
  ownAccountId: string | undefined,
): void {
  const outcome = { recount: false };
  changeReadState(queryClient, orgId, conversationId, (current) => {
    const merged = mergePosition(current, incoming);
    if (merged.lastReadSeq === current.lastReadSeq && merged.version === current.version) return current;
    const counted = countUnread(
      queryClient.getQueryData<MessagePages>(messagesKey(orgId, conversationId)),
      merged.lastReadSeq,
      ownAccountId,
    );
    outcome.recount = counted === undefined;
    return { ...merged, unreadCount: counted ?? current.unreadCount };
  });
  if (outcome.recount) scheduleListRefresh(queryClient, orgId);
}

/** The person's own message moved their position forward on the server (no version bump): do the same here. */
export function advanceOwnPosition(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  seq: number,
  ownAccountId: string | undefined,
): void {
  const current = readStateOf(queryClient, orgId, conversationId);
  if (!current || seq <= current.lastReadSeq) return;
  applyPosition(
    queryClient,
    orgId,
    conversationId,
    { lastReadSeq: seq, version: current.version },
    ownAccountId,
  );
}

/** Highest cached seq for a conversation's newest message, or undefined when its newest messages are not loaded. */
export function newestLoadedSeq(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
): number | undefined {
  const data = queryClient.getQueryData<MessagePages>(messagesKey(orgId, conversationId));
  if (!data || data.pageParams[0] !== undefined) return undefined;
  return data.pages[0]?.messages[0]?.seq;
}

/**
 * A message from somebody else arrived in a listed conversation: one more unread one, unless the position is past it
 * already or it was counted. The count stops at `MAX_UNREAD`.
 */
export function noteIncoming(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  message: Pick<Message, 'seq'>,
): void {
  changeReadState(queryClient, orgId, conversationId, (current) => {
    if (message.seq <= current.lastReadSeq) return current;
    return { ...current, unreadCount: Math.min(current.unreadCount + 1, MAX_UNREAD) };
  });
}

/**
 * The person marked a conversation read or unread: shown at once with the version one higher (the answer's replaces
 * it). Returns what to put back if the server refuses.
 */
export function applyExplicit(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  lastReadSeq: number,
  ownAccountId: string | undefined,
): ReadState | undefined {
  const before = readStateOf(queryClient, orgId, conversationId);
  if (!before) return undefined;
  const counted = countUnread(
    queryClient.getQueryData<MessagePages>(messagesKey(orgId, conversationId)),
    lastReadSeq,
    ownAccountId,
  );
  changeReadState(queryClient, orgId, conversationId, (current) => ({
    lastReadSeq,
    version: current.version + 1,
    unreadCount: counted ?? (lastReadSeq >= current.lastReadSeq ? 0 : current.unreadCount),
  }));
  return before;
}

/** Puts a state back (a refused change), unless something newer arrived meanwhile. */
export function restoreReadState(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  before: ReadState,
): void {
  changeReadState(queryClient, orgId, conversationId, (current) =>
    current.version === before.version + 1 ? before : current,
  );
}

/** "Mark all read" was done: every listed conversation shows no unread messages until the list is read again. */
export function clearAllUnread(queryClient: QueryClient, orgId: string): void {
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    if (!data) return data;
    const outcome = { changed: false };
    const pages = data.pages.map((page): ConversationPage => {
      const conversations = page.conversations.map((item) => {
        if (!item.readState || item.readState.unreadCount === 0) return item;
        outcome.changed = true;
        return { ...item, readState: { ...item.readState, unreadCount: 0 } };
      });
      return { ...page, conversations };
    });
    return outcome.changed
      ? ({ ...data, pages } satisfies InfiniteData<ConversationPage, string | undefined>)
      : data;
  });
}
