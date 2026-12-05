import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query';
import { useEffect, useState } from 'react';
import { ApiError } from '@/shared/http';
import type { Channel, ConversationFilter, MessagingApi } from '../api';
import { isDirectKind } from '../direct-messages';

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

/** Only direct messages and group DMs belong on the screen (a filter such as "starred" also lists channels). */
export const onlyDirect = (conversations: readonly Channel[]): Channel[] =>
  conversations.filter((conversation) => isDirectKind(conversation.kind));

/**
 * The person's DMs and group DMs. A page answers 50 conversations of every kind, so the screen drops the channels:
 * `pages` counts what was read, `items` what is shown. A search or a new filter keeps the old list until its answer
 * arrives, and the request it replaces is cancelled.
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
