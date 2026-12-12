import { useEffect, useState } from 'react';
import {
  useInfiniteQuery,
  type InfiniteData,
  type QueryClient,
  type UseInfiniteQueryResult,
} from '@tanstack/react-query';
import type { MessagingApi } from '../api';
import type { ConversationFile, ConversationLink, FileFilter, TabPage } from './types';

// Under the conversation's scope, so losing access to the conversation drops them with everything else of it.
export const filesTabKey = (orgId: string, conversationId: string, filter: FileFilter) =>
  [
    'orgs',
    orgId,
    'conversations',
    conversationId,
    'files',
    filter.kind ?? 'all',
    filter.sharedBy ?? 'anyone',
  ] as const;
export const linksTabKey = (orgId: string, conversationId: string) =>
  ['orgs', orgId, 'conversations', conversationId, 'links'] as const;

/** Reading stops after this many pages (50 items each): the list keeps its start and says it shows the newest ones. */
export const MAX_PAGES = 40;
/** The lists are read when a tab opens; a list read a moment ago is good enough, and live events keep it current. */
const STALE_MS = 30_000;

export function useConversationFiles(
  api: MessagingApi,
  orgId: string,
  conversationId: string,
  filter: FileFilter,
  enabled: boolean,
) {
  const tabs = api.tabs;
  return useInfiniteQuery({
    queryKey: filesTabKey(orgId, conversationId, filter),
    queryFn: ({ pageParam, signal }) =>
      tabs
        ? tabs.listFiles(orgId, conversationId, filter, pageParam, signal)
        : Promise.reject(new Error('no tabs')),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last: TabPage<ConversationFile>) => last.next ?? undefined,
    enabled: enabled && tabs !== undefined,
    staleTime: STALE_MS,
    retry: false,
  });
}

export function useConversationLinks(
  api: MessagingApi,
  orgId: string,
  conversationId: string,
  enabled: boolean,
) {
  const tabs = api.tabs;
  return useInfiniteQuery({
    queryKey: linksTabKey(orgId, conversationId),
    queryFn: ({ pageParam, signal }) =>
      tabs ? tabs.listLinks(orgId, conversationId, pageParam, signal) : Promise.reject(new Error('no tabs')),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last: TabPage<ConversationLink>) => last.next ?? undefined,
    enabled: enabled && tabs !== undefined,
    staleTime: STALE_MS,
    retry: false,
  });
}

/** The next page is read when the view comes within this many items of the end. */
const LOAD_AHEAD = 4;
/** Pages in a row that added nothing (a page may be empty and still carry `next`) the reader follows by itself. */
export const MAX_EMPTY_FOLLOWS = 8;

/**
 * Reads the next page while the view is near the end of what is loaded (never because of the number of pages already held, so a list does not run to its end by itself). A page can come back short, even empty, and
 * still point on: the reader follows it, but gives up after eight pages in a row that added nothing, and then
 * `stalled` is true and the person decides (a button calls `continueReading`).
 */
export function useFollowPages<T>(
  query: UseInfiniteQueryResult<{ pages: TabPage<T>[] }>,
  itemCount: number,
  lastIndex: number,
): { stalled: boolean; capped: boolean; continueReading: () => void } {
  const { hasNextPage, isFetchingNextPage, fetchNextPage, isError, data } = query;
  const pages = data?.pages ?? [];
  let trailingEmpty = 0;
  for (let index = pages.length - 1; index >= 0 && pages[index]?.items.length === 0; index--) trailingEmpty++;
  // Where the person told the reader to go on: the empty pages before it no longer count.
  const [resumedAt, setResumedAt] = useState(0);
  const stalled = trailingEmpty - resumedAt >= MAX_EMPTY_FOLLOWS;
  // The list is read only as far as it is scrolled, and never past MAX_PAGES: it keeps its start.
  const capped = hasNextPage && pages.length >= MAX_PAGES;
  useEffect(() => {
    if (!hasNextPage || isFetchingNextPage || isError || stalled || capped) return;
    if (lastIndex >= itemCount - LOAD_AHEAD) void fetchNextPage();
  }, [hasNextPage, isFetchingNextPage, isError, stalled, capped, lastIndex, itemCount, fetchNextPage]);
  return {
    stalled,
    capped,
    continueReading: () => {
      setResumedAt(trailingEmpty);
    },
  };
}

const timers = new Map<string, ReturnType<typeof setTimeout>>();
/** Several changes in a moment are one read. */
const REFRESH_DELAY_MS = 1000;

type Lists = InfiniteData<TabPage<unknown>, string | undefined>;
const isTabKey = (queryKey: readonly unknown[]) => queryKey[4] === 'files' || queryKey[4] === 'links';

/**
 * Cuts every cached list of the conversation back to its first page and reads that page again: a new or changed
 * item is among the newest, so one request is enough (the pages after it are read when scrolled to). Lists that no
 * screen shows are only marked old.
 */
function refreshFirstPages(queryClient: QueryClient, orgId: string, conversationId: string): void {
  const scope = ['orgs', orgId, 'conversations', conversationId];
  queryClient.setQueriesData<Lists>(
    { queryKey: scope, predicate: ({ queryKey }) => isTabKey(queryKey) },
    (data) =>
      data && data.pages.length > 1
        ? { pages: data.pages.slice(0, 1), pageParams: data.pageParams.slice(0, 1) }
        : data,
  );
  void queryClient.invalidateQueries({ queryKey: scope, predicate: ({ queryKey }) => isTabKey(queryKey) });
}

/**
 * A message with files or links was posted or changed, or the connection was lost for a while: the first page of
 * the open lists of its conversation is read again. Changes within a second are one read.
 */
export function refreshConversationTabs(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
): void {
  const key = `${orgId}/${conversationId}`;
  if (timers.has(key)) return;
  timers.set(
    key,
    setTimeout(() => {
      timers.delete(key);
      refreshFirstPages(queryClient, orgId, conversationId);
    }, REFRESH_DELAY_MS),
  );
}

/**
 * The message left the lists (deleted, or edited so that it has no file or link any more): its rows are taken out of
 * the cached lists at once, without a request. Returns true if a row was found.
 */
export function removeMessageFromTabs(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
): boolean {
  let found = false;
  queryClient.setQueriesData<Lists>(
    {
      queryKey: ['orgs', orgId, 'conversations', conversationId],
      predicate: ({ queryKey }) => isTabKey(queryKey),
    },
    (data) => {
      if (!data) return data;
      const pages = data.pages.map((page) => {
        const items = page.items.filter((item) => (item as { messageId: string }).messageId !== messageId);
        return items.length === page.items.length ? page : { ...page, items };
      });
      const changed = pages.some((page, index) => page !== data.pages[index]);
      if (changed) found = true;
      return changed ? { ...data, pages } : data;
    },
  );
  return found;
}

/** True when a list of the conversation is held (open or not). */
export function hasCachedTabs(queryClient: QueryClient, orgId: string, conversationId: string): boolean {
  return (
    queryClient.getQueryCache().findAll({
      queryKey: ['orgs', orgId, 'conversations', conversationId],
      predicate: ({ queryKey }) => isTabKey(queryKey),
    }).length > 0
  );
}

/** A change in a thread touches the thread's tabs and its parent's (a file uploaded to the parent may be attached to a reply). */
export function refreshTabsOfEvent(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  cacheId: string,
): void {
  refreshConversationTabs(queryClient, orgId, conversationId);
  if (cacheId !== conversationId) refreshConversationTabs(queryClient, orgId, cacheId);
}

/** A reconnect may have missed events: the first page of every cached list of the organization is read again. */
export function refreshAllConversationTabs(queryClient: QueryClient, orgId: string): void {
  const seen = new Set<string>();
  for (const { queryKey } of queryClient.getQueryCache().findAll({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: ({ queryKey: key }) => isTabKey(key),
  })) {
    const conversationId = String(queryKey[3]);
    if (seen.has(conversationId)) continue;
    seen.add(conversationId);
    refreshFirstPages(queryClient, orgId, conversationId);
  }
}

/** True when the (unchecked) rich text blocks of a message carry a link mark: such a message is a row of the Links tab. */
export function hasLinkMark(blocks: unknown, depth = 0): boolean {
  if (depth > 12 || typeof blocks !== 'object' || blocks === null) return false;
  if (Array.isArray(blocks)) return (blocks as unknown[]).some((item) => hasLinkMark(item, depth + 1));
  const node = blocks as Record<string, unknown>;
  if (node.type === 'link' && typeof node.href === 'string') return true;
  return hasLinkMark(node.children, depth + 1) || hasLinkMark(node.marks, depth + 1);
}

/** The parts of a message (cached or live) that make rows in the Files and Links tabs. */
export type TabContent = {
  attachments?: readonly unknown[] | null | undefined;
  blocks?: unknown;
  noteBlocks?: unknown;
  forward?: { blocks?: unknown; attachments?: readonly unknown[] | null | undefined } | null | undefined;
};

/** True when the message has files or links, so it is (or becomes) a row of a tab; a deleted message has none. */
export function hasTabContent(content: TabContent, files: boolean, links: boolean): boolean {
  if (files && ((content.attachments?.length ?? 0) > 0 || (content.forward?.attachments?.length ?? 0) > 0)) {
    return true;
  }
  return (
    links &&
    (hasLinkMark(content.blocks) || hasLinkMark(content.noteBlocks) || hasLinkMark(content.forward?.blocks))
  );
}
