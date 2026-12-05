import { useInfiniteQuery, useQuery, type InfiniteData, type QueryClient } from '@tanstack/react-query';
import type { Message, MessagePage } from '../api';
import type { SavedApi, SavedItem, SavedPage, SavedState, SavedTab } from './types';

// Explicit cache keys, per organization. The lists live under their own segment, so the messages of a conversation
// are never touched by invalidating them. Nothing here is stored on the device: the lists are a paged read, and the
// message's own `saved` comes from its reads (docs/contracts/phase-2.md, "Sync (step 14/15)").
export const savedScopeKey = (orgId: string) => ['orgs', orgId, 'saved'] as const;
export const savedKey = (orgId: string, tab: SavedTab) => ['orgs', orgId, 'saved', tab] as const;

type SavedPages = InfiniteData<SavedPage, string | undefined>;
type MessagePages = InfiniteData<MessagePage>;

/** One tab of the saved list, page by page (keyset). A list read a moment ago is good enough; live events and refetches keep it current. */
export function useSavedList(api: SavedApi, orgId: string, tab: SavedTab) {
  return useInfiniteQuery({
    queryKey: savedKey(orgId, tab),
    queryFn: ({ pageParam, signal }) => api.list(orgId, tab, pageParam, signal),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    staleTime: 30_000,
  });
}

/** Whether a query key is the message cache of a conversation or thread of the organization. */
function isMessagesKey(key: readonly unknown[], orgId: string): boolean {
  return key[0] === 'orgs' && key[1] === orgId && key[2] === 'conversations' && key[4] === 'messages';
}

/**
 * Sets the message's `saved` in every cached conversation and thread that holds it (the person's own state has no
 * version, and an event names only the message), or takes it away with `null`. Nothing changes where it is not loaded.
 */
export function setMessageSaved(
  queryClient: QueryClient,
  orgId: string,
  messageId: string,
  saved: SavedState | null,
): void {
  const matches = queryClient.getQueriesData<MessagePages>({
    predicate: ({ queryKey }) => isMessagesKey(queryKey, orgId),
  });
  for (const [key, data] of matches) {
    if (!data) continue;
    if (!data.pages.some((page) => page.messages.some(holds(messageId)))) continue;
    queryClient.setQueryData<MessagePages>(key, {
      ...data,
      pages: data.pages.map((page) =>
        page.messages.some(holds(messageId))
          ? { ...page, messages: page.messages.map((message) => withSaved(message, messageId, saved)) }
          : page,
      ),
    });
  }
}

/** A message with this id, or the reference row ("also send to channel") that stands for it. */
const holds = (messageId: string) => (message: Message) =>
  message.id === messageId || message.broadcastOf?.messageId === messageId;

function withSaved(message: Message, messageId: string, saved: SavedState | null): Message {
  // The reference row ("also send to channel") shows its reply's state.
  if (!holds(messageId)(message)) return message;
  const next = { ...message };
  if (saved === null) delete next.saved;
  else next.saved = saved;
  return next;
}

/** What the cached messages say about a message's saved state: the first copy found (`undefined`: not loaded anywhere). */
export function cachedSaved(
  queryClient: QueryClient,
  orgId: string,
  messageId: string,
): SavedState | null | undefined {
  for (const [, data] of queryClient.getQueriesData<MessagePages>({
    predicate: ({ queryKey }) => isMessagesKey(queryKey, orgId),
  })) {
    for (const page of data?.pages ?? []) {
      const found = page.messages.find(holds(messageId));
      if (found) return found.saved ?? null;
    }
  }
  return undefined;
}

/** Whether any cached messages query of the organization holds the message. */
export function isMessageCached(queryClient: QueryClient, orgId: string, messageId: string): boolean {
  return cachedSaved(queryClient, orgId, messageId) !== undefined;
}

/**
 * Shows a change in the lists before the server answers: an unsaved message leaves both tabs, a changed reminder is
 * written into its saved item and leaves the Reminders tab when cleared. A reminder set on an item the Reminders tab
 * does not hold, or a new save, is read again (its place depends on the server's order).
 */
export function patchSavedLists(
  queryClient: QueryClient,
  orgId: string,
  messageId: string,
  saved: SavedState | null,
): void {
  const mapPages = (key: readonly unknown[], change: (item: SavedItem) => SavedItem | undefined) => {
    queryClient.setQueryData<SavedPages>(key, (data) =>
      data
        ? {
            ...data,
            pages: data.pages.map((page) => ({
              ...page,
              items: page.items.flatMap((item) => {
                if (item.message.id !== messageId) return [item];
                const next = change(item);
                return next ? [next] : [];
              }),
            })),
          }
        : data,
    );
  };
  mapPages(savedKey(orgId, 'saved'), (item) =>
    saved === null
      ? undefined
      : { ...item, remindAt: saved.remindAt, message: withSaved(item.message, messageId, saved) },
  );
  mapPages(savedKey(orgId, 'reminders'), (item) =>
    saved?.remindAt === undefined
      ? undefined
      : { ...item, remindAt: saved.remindAt, message: withSaved(item.message, messageId, saved) },
  );
}

/** Reads the saved lists again (the ones in use at once, the rest when next opened). */
export function refreshSavedLists(queryClient: QueryClient, orgId: string): void {
  void queryClient.invalidateQueries({ queryKey: savedScopeKey(orgId) });
}

/** Reads again the cached message lists that hold the message (or the reference row standing for it). */
export function refreshMessagesHolding(queryClient: QueryClient, orgId: string, messageId: string): void {
  void queryClient.invalidateQueries({
    predicate: ({ queryKey, state }) =>
      isMessagesKey(queryKey, orgId) &&
      ((state.data as MessagePages | undefined)?.pages.some((page) => page.messages.some(holds(messageId))) ??
        false),
  });
}

/** Whether the cell answered that it has saved items off: kept per organization, so every view of it knows. */
export const savedUnavailableKey = (orgId: string) => ['orgs', orgId, 'saved-unavailable'] as const;

export function markSavedUnavailable(queryClient: QueryClient, orgId: string): void {
  queryClient.setQueryData(savedUnavailableKey(orgId), true);
}

export function useSavedUnavailable(orgId: string): boolean {
  return (
    useQuery({
      queryKey: savedUnavailableKey(orgId),
      queryFn: () => false,
      enabled: false,
      staleTime: Infinity,
      gcTime: Infinity,
    }).data === true
  );
}
