import {
  keepPreviousData,
  useInfiniteQuery,
  type InfiniteData,
  type QueryClient,
} from '@tanstack/react-query';
import { useEffect, useState } from 'react';
import { ApiError } from '@/shared/http';
import type { ConversationFilter, ConversationPage, MessagingApi } from '../api';
import { isDirectKind } from '../direct-messages';
import { conversationsKey, type ConversationPages } from '../queries';

// The "Tüm DM'ler" screen's list (docs/contracts/phase-2.md, "Server details (step 17)", List): the person's DMs and
// group DMs, by filter and by a participant's name, page by page (keyset).

export type AllDmsFilter = 'all' | ConversationFilter;
/** The filters in the order the design shows them. */
export const ALL_DMS_FILTERS: readonly AllDmsFilter[] = [
  'all',
  'unread',
  'groups',
  'people',
  'starred',
  'muted',
];

/** Everything cached about the organization's All DMs lists. */
export const allDmsScopeKey = (orgId: string) => ['orgs', orgId, 'all-dms'] as const;
/** One list: the filter and the (already normalized) search text are part of the key, so no answer reaches another's view. */
export const allDmsKey = (orgId: string, filter: AllDmsFilter, q: string) =>
  ['orgs', orgId, 'all-dms', filter, q] as const;

/** The search waits for this long after the last keystroke. */
export const SEARCH_DEBOUNCE_MS = 300;
/** The server's limit for `q` (after trimming). */
export const MAX_QUERY_LENGTH = 100;

/** The text sent as `q`: trimmed and at most 100 characters; the empty string means no search. */
export function normalizeQuery(raw: string): string {
  return raw.trim().slice(0, MAX_QUERY_LENGTH).trim();
}

/**
 * The search text to ask the server for: the typed text after a pause, but clearing the field applies at once (no
 * waiting to show the plain list again).
 */
export function useDebouncedQuery(raw: string): string {
  const wanted = normalizeQuery(raw);
  const [settled, setSettled] = useState(wanted);
  useEffect(() => {
    if (wanted === '') return undefined;
    const timer = setTimeout(() => {
      setSettled(wanted);
    }, SEARCH_DEBOUNCE_MS);
    return () => {
      clearTimeout(timer);
    };
  }, [wanted]);
  return wanted === '' ? '' : settled;
}

/** The server cannot filter by unread (read state is off there): `400 messaging.filter_invalid`, reason `unread_unavailable`. */
export const isUnreadUnavailable = (error: unknown): boolean =>
  error instanceof ApiError &&
  error.code === 'messaging.filter_invalid' &&
  error.reason === 'unread_unavailable';

/**
 * The person's DMs and group DMs (`kind=direct`, with any filter). A search or a new filter keeps the old list until
 * its answer arrives, and the request it replaces is cancelled.
 */
export function useAllDms(
  api: MessagingApi,
  orgId: string,
  filter: AllDmsFilter,
  q: string,
  enabled: boolean,
) {
  return useInfiniteQuery({
    queryKey: allDmsKey(orgId, filter, q),
    queryFn: ({ pageParam, signal }) =>
      api.listConversations(orgId, pageParam, signal, {
        kind: 'direct',
        ...(filter === 'all' ? {} : { filter }),
        ...(q === '' ? {} : { q }),
      }),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    placeholderData: keepPreviousData,
    staleTime: 30_000,
    retry: false,
    enabled,
  });
}

// Keeping the open screen current: a live change to a DM reads the first page of every cached list again, once the burst
// of changes has settled (a trailing debounce with a longest wait), like the followed threads. Nothing polls, and
// nothing happens while no list of the organization is cached (the screen was never opened).

export const ALL_DMS_REFRESH_DELAY_MS = 750;
export const ALL_DMS_REFRESH_MAX_WAIT_MS = 5000;
const MAX_PENDING_REFRESHES = 50;
const pendingRefreshes = new Map<string, { timer: ReturnType<typeof setTimeout>; first: number }>();

const cachedLists = (queryClient: QueryClient, orgId: string) =>
  queryClient.getQueryCache().findAll({ queryKey: [...allDmsScopeKey(orgId)] });

/** Whether a change to this conversation may change an All DMs list (channels cannot). */
function mayBeListed(queryClient: QueryClient, orgId: string, conversationId: string): boolean {
  for (const query of cachedLists(queryClient, orgId)) {
    const data = query.state.data as InfiniteData<ConversationPage> | undefined;
    if (data?.pages.some((page) => page.conversations.some((item) => item.id === conversationId)))
      return true;
  }
  for (const query of queryClient.getQueryCache().findAll({ queryKey: conversationsKey(orgId) })) {
    const data = query.state.data as ConversationPages | undefined;
    const known = data?.pages
      .flatMap((page) => page.conversations)
      .find((item) => item.id === conversationId);
    if (known) return isDirectKind(known.kind);
  }
  return true;
}

/**
 * A DM changed (a message, its prefs, its read position, its membership): the cached All DMs lists are read again soon.
 * Does nothing for a conversation known to be a channel.
 */
export function scheduleAllDmsRefresh(queryClient: QueryClient, orgId: string, conversationId: string): void {
  if (cachedLists(queryClient, orgId).length === 0) return;
  if (!mayBeListed(queryClient, orgId, conversationId)) return;
  const now = Date.now();
  const waiting = pendingRefreshes.get(orgId);
  if (!waiting && pendingRefreshes.size >= MAX_PENDING_REFRESHES) return;
  const first = waiting?.first ?? now;
  clearTimeout(waiting?.timer);
  const wait = Math.max(0, Math.min(ALL_DMS_REFRESH_DELAY_MS, ALL_DMS_REFRESH_MAX_WAIT_MS - (now - first)));
  pendingRefreshes.set(orgId, {
    first,
    timer: setTimeout(() => {
      pendingRefreshes.delete(orgId);
      queryClient.setQueriesData<InfiniteData<ConversationPage, string | undefined>>(
        { queryKey: [...allDmsScopeKey(orgId)] },
        (data) =>
          data && data.pages.length > 1
            ? { pages: data.pages.slice(0, 1), pageParams: data.pageParams.slice(0, 1) }
            : data,
      );
      void queryClient.invalidateQueries({ queryKey: [...allDmsScopeKey(orgId)] });
    }, wait),
  });
}

/** Drops a pending refresh (the workspace of the organization is closing). */
export function cancelAllDmsRefresh(orgId: string): void {
  clearTimeout(pendingRefreshes.get(orgId)?.timer);
  pendingRefreshes.delete(orgId);
}
