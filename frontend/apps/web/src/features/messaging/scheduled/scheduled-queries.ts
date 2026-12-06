import {
  useInfiniteQuery,
  useQuery,
  useQueryClient,
  type InfiniteData,
  type QueryClient,
} from '@tanstack/react-query';
import { useCallback, useRef } from 'react';
import { ApiError } from '@/shared/http';
import type { MessagingApi } from '../api';
import type { RecipientHours, ScheduledMessage, ScheduledPage, ScheduledPatch } from './types';

// Explicit keys. The list is the person's own, per organization; the recipients' hours sit under their conversation's
// scope, so leaving the conversation drops them.
export const scheduledKey = (orgId: string) => ['orgs', orgId, 'scheduled', 'list'] as const;
export const recipientHoursKey = (orgId: string, conversationId: string) =>
  ['orgs', orgId, 'conversations', conversationId, 'recipient-hours'] as const;

/** How long a recipient-hours answer is used again without asking (the working hours change on the hour at most). */
export const RECIPIENT_HOURS_STALE_MS = 60_000;

export type ScheduledPages = InfiniteData<ScheduledPage, string | undefined>;

const noApi = () => new Error('scheduled messages are not available on this client');

/** The person's drafts, soonest first, page by page (keyset by send time). */
export function useScheduledList(api: MessagingApi, orgId: string, enabled: boolean) {
  return useInfiniteQuery({
    queryKey: scheduledKey(orgId),
    queryFn: ({ pageParam, signal }) => {
      if (!api.scheduled) return Promise.reject(noApi());
      return api.scheduled.list(orgId, pageParam, signal);
    },
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    staleTime: 30_000,
    retry: false,
    enabled: enabled && api.scheduled !== undefined,
  });
}

/**
 * When the other people of a DM or group DM are outside working hours. Read only when `enabled` (the composer has
 * focus, or the schedule menu is open), kept for a minute, never polled and never read again on focus.
 */
export function useRecipientHours(
  api: MessagingApi,
  orgId: string,
  conversationId: string,
  enabled: boolean,
) {
  return useQuery({
    queryKey: recipientHoursKey(orgId, conversationId),
    queryFn: ({ signal }) => {
      if (!api.scheduled) return Promise.reject(noApi());
      return api.scheduled.recipientHours(orgId, conversationId, signal);
    },
    staleTime: RECIPIENT_HOURS_STALE_MS,
    gcTime: RECIPIENT_HOURS_STALE_MS * 5,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
    enabled: enabled && api.scheduled !== undefined,
  });
}

/**
 * Whether the warning applies, and when the latest start is. It applies when every other person whose zone is known
 * (`localTime` set) is outside working hours; people without a known zone do not count, and with none known there is
 * no warning. `outside` is then those people; `nextStart` the latest of their starts (the time that suits all).
 */
export function offHoursOf(hours: readonly RecipientHours[] | undefined): {
  outside: RecipientHours[];
  nextStart: Date | undefined;
} {
  const known = (hours ?? []).filter((entry) => entry.localTime !== null);
  if (known.length === 0 || !known.every((entry) => entry.outsideHours)) {
    return { outside: [], nextStart: undefined };
  }

  let latest: Date | undefined;
  for (const entry of known) {
    if (entry.nextStart === null) continue;
    const start = new Date(entry.nextStart);
    if (!Number.isNaN(start.getTime()) && (latest === undefined || start > latest)) latest = start;
  }

  return { outside: known, nextStart: latest };
}

// Changes are applied to the cached list at once and undone if the server refuses them (a newer change wins: the undo
// restores only the draft it changed, never the whole list).

function mapItems(
  data: ScheduledPages | undefined,
  change: (item: ScheduledMessage) => ScheduledMessage | undefined,
): ScheduledPages | undefined {
  if (!data) return data;
  return {
    ...data,
    pages: data.pages.map((page) => ({
      ...page,
      items: page.items.flatMap((item) => {
        const next = change(item);
        return next ? [next] : [];
      }),
    })),
  };
}

/** Puts one draft back after a refused change (or removes the one that was only guessed), leaving other drafts as they are now. */
function restore(queryClient: QueryClient, orgId: string, before: ScheduledMessage | undefined, id: string) {
  if (!before) return;
  queryClient.setQueryData<ScheduledPages>(scheduledKey(orgId), (data) => {
    if (!data) return data;
    const present = data.pages.some((page) => page.items.some((item) => item.id === id));
    if (present) return mapItems(data, (item) => (item.id === id ? before : item));
    // The draft was taken out: back into the page it came from (the first one when that is not known), by send time.
    const [first, ...rest] = data.pages;
    if (!first) return data;
    const items = [...first.items, before].sort((a, b) => a.sendAt.localeCompare(b.sendAt));
    return { ...data, pages: [{ ...first, items }, ...rest] };
  });
}

const find = (data: ScheduledPages | undefined, id: string) =>
  data?.pages.flatMap((page) => page.items).find((item) => item.id === id);

/** What the list's actions do: each answers an error to show, or undefined when it went through. */
export function useScheduledActions(api: MessagingApi, orgId: string) {
  const queryClient = useQueryClient();
  const refresh = useCallback(
    () => queryClient.invalidateQueries({ queryKey: scheduledKey(orgId) }),
    [queryClient, orgId],
  );

  // A counter per draft: a change that is not the newest one of its draft when its answer comes must not put its own
  // old copy back or write its answer over a newer optimistic one; the list is read again instead.
  const versions = useRef(new Map<string, number>());
  const begin = (id: string): number => {
    const next = (versions.current.get(id) ?? 0) + 1;
    versions.current.set(id, next);
    return next;
  };
  const newest = (id: string, mine: number) => versions.current.get(id) === mine;

  const remove = useCallback(
    async (id: string): Promise<unknown> => {
      const scheduled = api.scheduled;
      if (!scheduled) return noApi();
      const data = queryClient.getQueryData<ScheduledPages>(scheduledKey(orgId));
      const before = find(data, id);
      const mine = begin(id);
      queryClient.setQueryData<ScheduledPages>(scheduledKey(orgId), (current) =>
        mapItems(current, (item) => (item.id === id ? undefined : item)),
      );
      try {
        await scheduled.remove(orgId, id);
        return undefined;
      } catch (error) {
        // Already gone on the server: nothing to bring back.
        if (error instanceof ApiError && error.code === 'messaging.scheduled_not_found') return undefined;
        if (newest(id, mine)) restore(queryClient, orgId, before, id);
        else void refresh();
        return error;
      }
    },
    [api, queryClient, orgId, refresh],
  );

  const sendNow = useCallback(
    async (id: string): Promise<unknown> => {
      const scheduled = api.scheduled;
      if (!scheduled) return noApi();
      const data = queryClient.getQueryData<ScheduledPages>(scheduledKey(orgId));
      const before = find(data, id);
      const mine = begin(id);
      queryClient.setQueryData<ScheduledPages>(scheduledKey(orgId), (current) =>
        mapItems(current, (item) => (item.id === id ? undefined : item)),
      );
      try {
        await scheduled.sendNow(orgId, id);
        return undefined;
      } catch (error) {
        if (newest(id, mine)) restore(queryClient, orgId, before, id);
        // A refused send may have marked the draft; read the list again to show what the server holds.
        void refresh();
        return error;
      }
    },
    [api, queryClient, orgId, refresh],
  );

  const update = useCallback(
    async (id: string, patch: ScheduledPatch, preview: Partial<ScheduledMessage>): Promise<unknown> => {
      const scheduled = api.scheduled;
      if (!scheduled) return noApi();
      const data = queryClient.getQueryData<ScheduledPages>(scheduledKey(orgId));
      const before = find(data, id);
      const mine = begin(id);
      queryClient.setQueryData<ScheduledPages>(scheduledKey(orgId), (current) =>
        mapItems(current, (item) => (item.id === id ? { ...item, ...preview } : item)),
      );
      try {
        const saved = await scheduled.update(orgId, id, patch);
        if (newest(id, mine)) {
          queryClient.setQueryData<ScheduledPages>(scheduledKey(orgId), (current) =>
            mapItems(current, (item) => (item.id === id ? saved : item)),
          );
        }
        // A new time moves the draft in the order, and an answer that is not the newest says nothing about the end
        // state: the server's list is the truth.
        if (patch.sendAt !== undefined || !newest(id, mine)) void refresh();
        return undefined;
      } catch (error) {
        if (newest(id, mine)) restore(queryClient, orgId, before, id);
        else void refresh();
        return error;
      }
    },
    [api, queryClient, orgId, refresh],
  );

  return { remove, sendNow, update, refresh };
}
