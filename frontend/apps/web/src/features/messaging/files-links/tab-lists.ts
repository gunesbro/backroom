import { useEffect, useMemo, useState, useSyncExternalStore } from 'react';
import {
  useInfiniteQuery,
  type InfiniteData,
  type QueryClient,
  type UseInfiniteQueryResult,
} from '@tanstack/react-query';
import { onSignOut } from '@/shared/sign-out-hooks';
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

/** Reading pauses after this many pages (50 items each) until the person asks for more; the list keeps its start. */
export const MAX_PAGES = 40;

// A list is read when its tab is first opened and then kept current by the live events (a new row is merged into
// the first page, a removed one is taken out) and by the reconnect read, so it is never read again on opening a tab,
// on focusing the window or on a timer.
const NEVER_REFETCH = {
  staleTime: Infinity,
  refetchOnMount: false,
  refetchOnWindowFocus: false,
  refetchOnReconnect: false,
} as const;

type Reader = RowOrder & { read: (signal: AbortSignal) => Promise<TabPage<unknown>> };
/** How a mounted list reads its first page on its own (for the merge), by the list's key. */
const readers = new Map<string, Reader>();
const hashOf = (queryKey: readonly unknown[]) => JSON.stringify(queryKey);

function useFirstPageReader(queryKey: readonly unknown[], reader: Reader) {
  const hash = hashOf(queryKey);
  useEffect(() => {
    stopSignOutHook ??= onSignOut(resetTabListState);
    readers.set(hash, reader);
    return () => {
      if (readers.get(hash) === reader) readers.delete(hash);
    };
  }, [hash, reader]);
}

const fileId = (item: unknown) => (item as ConversationFile).fileId;
export const linkId = (link: ConversationLink): string => `${link.messageId}\n${link.url}`;

export function useConversationFiles(
  api: MessagingApi,
  orgId: string,
  conversationId: string,
  filter: FileFilter,
  enabled: boolean,
) {
  const tabs = api.tabs;
  const queryKey = filesTabKey(orgId, conversationId, filter);
  const reader = useMemo<Reader>(
    () => ({
      read: (signal) =>
        tabs
          ? tabs.listFiles(
              orgId,
              conversationId,
              { kind: filter.kind, sharedBy: filter.sharedBy },
              undefined,
              signal,
            )
          : Promise.reject(new Error('no tabs')),
      ...filesOrder,
    }),
    [tabs, orgId, conversationId, filter.kind, filter.sharedBy],
  );
  useFirstPageReader(queryKey, reader);
  return useInfiniteQuery({
    queryKey,
    queryFn: ({ pageParam, signal }) =>
      tabs
        ? tabs.listFiles(orgId, conversationId, filter, pageParam, signal)
        : Promise.reject(new Error('no tabs')),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last: TabPage<ConversationFile>) => last.next ?? undefined,
    enabled: enabled && tabs !== undefined,
    ...NEVER_REFETCH,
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
  const queryKey = linksTabKey(orgId, conversationId);
  const reader = useMemo<Reader>(
    () => ({
      read: (signal) =>
        tabs
          ? tabs.listLinks(orgId, conversationId, undefined, signal)
          : Promise.reject(new Error('no tabs')),
      ...linksOrder,
    }),
    [tabs, orgId, conversationId],
  );
  useFirstPageReader(queryKey, reader);
  return useInfiniteQuery({
    queryKey,
    queryFn: ({ pageParam, signal }) =>
      tabs ? tabs.listLinks(orgId, conversationId, pageParam, signal) : Promise.reject(new Error('no tabs')),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last: TabPage<ConversationLink>) => last.next ?? undefined,
    enabled: enabled && tabs !== undefined,
    ...NEVER_REFETCH,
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
): { paused: boolean; continueReading: () => void } {
  const { hasNextPage, isFetchingNextPage, fetchNextPage, isError, data } = query;
  const pages = data?.pages ?? [];
  let trailingEmpty = 0;
  for (let index = pages.length - 1; index >= 0 && pages[index]?.items.length === 0; index--) trailingEmpty++;
  // Where the person told the reader to go on: the empty pages before it no longer count.
  const [resumedAt, setResumedAt] = useState(0);
  const stalled = trailingEmpty - resumedAt >= MAX_EMPTY_FOLLOWS;
  // The list is read only as far as it is scrolled, and pauses at MAX_PAGES pages until the person asks for more.
  const [allowed, setAllowed] = useState(MAX_PAGES);
  const capped = hasNextPage && pages.length >= allowed;
  useEffect(() => {
    if (!hasNextPage || isFetchingNextPage || isError || stalled || capped) return;
    if (lastIndex >= itemCount - LOAD_AHEAD) void fetchNextPage();
  }, [hasNextPage, isFetchingNextPage, isError, stalled, capped, lastIndex, itemCount, fetchNextPage]);
  return {
    paused: (stalled || capped) && hasNextPage,
    continueReading: () => {
      setResumedAt(trailingEmpty);
      setAllowed(Math.max(allowed, pages.length + MAX_PAGES));
    },
  };
}

const timers = new Map<string, ReturnType<typeof setTimeout>>();
/** Several changes in a moment are one read. */
const REFRESH_DELAY_MS = 1000;

export type Lists = InfiniteData<TabPage<unknown>, string | undefined>;
const isTabKey = (queryKey: readonly unknown[]) => queryKey[4] === 'files' || queryKey[4] === 'links';
const scopeOf = (orgId: string, conversationId: string) => ['orgs', orgId, 'conversations', conversationId];

// The lists whose last refresh failed (the rows are kept, "Try again" reads the first page once more).
const failed = new Set<string>();
const failedListeners = new Set<() => void>();
const setFailed = (hash: string, on: boolean) => {
  if (failed.has(hash) === on) return;
  if (on) failed.add(hash);
  else failed.delete(hash);
  for (const listener of failedListeners) listener();
};
/** True while the list's last refresh failed. */
export function useRefreshFailed(queryKey: readonly unknown[]): boolean {
  const hash = hashOf(queryKey);
  return useSyncExternalStore(
    (listener) => {
      failedListeners.add(listener);
      return () => {
        failedListeners.delete(listener);
      };
    },
    () => failed.has(hash),
  );
}

// Reads of a first page that are on their way, so a removal can stop them (a deleted row must not come back).
const merges = new Map<string, AbortController>();

/** Resolves when no read of the list is running (a read of a next page keeps its result only if nothing changed it meanwhile). */
function whenIdle(queryClient: QueryClient, queryKey: readonly unknown[]): Promise<void> {
  const query = queryClient.getQueryCache().find({ queryKey, exact: true });
  if (!query || query.state.fetchStatus !== 'fetching') return Promise.resolve();
  return new Promise((resolve) => {
    const stop = queryClient.getQueryCache().subscribe((event) => {
      if (event.query !== query) return;
      if (event.type === 'removed' || query.state.fetchStatus !== 'fetching') {
        stop();
        resolve();
      }
    });
  });
}

type Page = TabPage<unknown>;

/** What the merge needs to know about the rows of a list: who a row is and where two rows stand in the list's order. */
export type RowOrder = {
  idOf: (item: unknown) => string;
  /** Negative when `a` comes before `b` in the list (newer), positive when after, 0 when their order is not known. */
  order: (a: unknown, b: unknown) => number;
};

/** Time of a row; an unreadable one falls back to comparing the text, so the order is still total. */
function compareTimes(a: string, b: string): number {
  const left = Date.parse(a);
  const right = Date.parse(b);
  if (Number.isNaN(left) || Number.isNaN(right)) return a === b ? 0 : a > b ? 1 : -1;
  return left - right;
}
/** Newest first by (time, key), the key breaking a tie the way the server does (descending). */
const newestFirst = (a: { createdAt: string }, b: { createdAt: string }, keyA: string, keyB: string) =>
  compareTimes(b.createdAt, a.createdAt) || (keyA === keyB ? 0 : keyA < keyB ? 1 : -1);

export const filesOrder: RowOrder = {
  idOf: fileId,
  order: (a, b) => newestFirst(a as ConversationFile, b as ConversationFile, fileId(a), fileId(b)),
};
// A message's links share its time and are in the order they appear in it, which the rows do not say: two links of one
// message are "not known" (0), and the held order stands for them.
export const linksOrder: RowOrder = {
  idOf: (item) => linkId(item as ConversationLink),
  order: (a, b) =>
    newestFirst(
      a as ConversationLink,
      b as ConversationLink,
      (a as ConversationLink).messageId,
      (b as ConversationLink).messageId,
    ),
};

/**
 * The freshly read first page is the truth for its range: the held items from the top down to the page's last item
 * are replaced by the page's items and only the held items after it are kept (de-duplicated by row key). When the
 * page's last item is held, what follows it in the held list is the tail; when it is not (it is new, or was changed),
 * the tail is the held items that sort after it by the full key. A page with nothing in common with what is held and
 * held items behind it leaves an unknown gap, so the list starts over from that page. The held pages keep their own
 * cursors; the page's items go in front of the first one.
 */
export function mergeFirstPageInto(data: Lists | undefined, page: Page, rows: RowOrder): Lists {
  const fresh: Lists = { pages: [page], pageParams: [undefined] };
  const last = page.items.at(-1);
  const [first] = data?.pages ?? [];
  if (!data || !first || !last || page.next === null) return fresh;
  const { idOf, order } = rows;
  const inPage = new Set(page.items.map(idOf));
  const lastId = idOf(last);
  let foundPage = -1;
  let foundAt = -1;
  data.pages.forEach((held, index) => {
    const at = held.items.findIndex((item) => idOf(item) === lastId);
    if (at >= 0 && foundPage < 0) {
      foundPage = index;
      foundAt = at;
    }
  });
  let tail: unknown[][];
  if (foundPage >= 0) {
    tail = data.pages.map((held, index) =>
      held.items.filter(
        (item, at) => (index > foundPage || (index === foundPage && at > foundAt)) && !inPage.has(idOf(item)),
      ),
    );
  } else {
    const absent = data.pages.map((held) => held.items.filter((item) => !inPage.has(idOf(item))));
    // A held row whose place against the page's last row is not known cannot be placed: start over.
    if (absent.some((items) => items.some((item) => order(item, last) === 0))) return fresh;
    tail = absent.map((items) => items.filter((item) => order(item, last) > 0));
    const overlaps = data.pages.some((held) => held.items.some((item) => inPage.has(idOf(item))));
    if (!overlaps) return fresh;
  }
  if (tail.every((items) => items.length === 0)) return fresh;
  const pages = data.pages.map((held, index) =>
    index === 0
      ? { ...held, items: [...page.items, ...(tail[0] ?? [])] }
      : { ...held, items: tail[index] ?? [] },
  );
  return { pages, pageParams: data.pageParams };
}

/**
 * Reads the first page of one open list on its own and merges it into the held pages (see `mergeFirstPageInto`): the
 * reader scrolled deep into the list stays where they are, and one request is enough.
 */
async function mergeFirstPage(queryClient: QueryClient, queryKey: readonly unknown[], reader: Reader) {
  const hash = hashOf(queryKey);
  await whenIdle(queryClient, queryKey);
  merges.get(hash)?.abort();
  const controller = new AbortController();
  merges.set(hash, controller);
  try {
    const page = await reader.read(controller.signal);
    if (controller.signal.aborted) return;
    setFailed(hash, false);
    queryClient.setQueryData<Lists>(queryKey, (data) =>
      data ? mergeFirstPageInto(data, page, reader) : data,
    );
  } catch {
    if (!controller.signal.aborted) setFailed(hash, true);
  } finally {
    if (merges.get(hash) === controller) merges.delete(hash);
  }
}

/**
 * The first page of every held list of the conversation is read again and merged (see `mergeFirstPage`). A list that
 * no screen shows is dropped instead, so it is read fresh when its tab is next opened.
 */
function refreshFirstPages(queryClient: QueryClient, orgId: string, conversationId: string): void {
  const cache = queryClient.getQueryCache();
  for (const query of cache.findAll({
    queryKey: scopeOf(orgId, conversationId),
    predicate: ({ queryKey }) => isTabKey(queryKey),
  })) {
    const reader = readers.get(hashOf(query.queryKey));
    if (query.getObserversCount() === 0 || !reader) {
      queryClient.removeQueries({ queryKey: query.queryKey, exact: true });
      setFailed(hashOf(query.queryKey), false);
    } else {
      void mergeFirstPage(queryClient, query.queryKey, reader);
    }
  }
}

/** "Try again" after a failed refresh: the first page is read and merged once more. */
export function retryRefresh(queryClient: QueryClient, queryKey: readonly unknown[]): void {
  const reader = readers.get(hashOf(queryKey));
  if (reader) void mergeFirstPage(queryClient, queryKey, reader);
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
 * The message left the lists (deleted, or edited so that it has no file or link any more): the reads of the
 * conversation's lists that are on their way are stopped first (an answer made before the change could bring the row
 * back), then its rows are taken out of the held lists, without a request. Returns true if a row was found.
 */
export function removeMessageFromTabs(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
): boolean {
  const filter = {
    queryKey: scopeOf(orgId, conversationId),
    predicate: ({ queryKey }: { queryKey: readonly unknown[] }) => isTabKey(queryKey),
  };
  const found = queryClient
    .getQueryCache()
    .findAll(filter)
    .some((query) =>
      ((query.state.data as Lists | undefined)?.pages ?? []).some((page) =>
        page.items.some((item) => (item as { messageId: string }).messageId === messageId),
      ),
    );
  // What a removal stops is read again afterwards: a first load that was cancelled and a merge that was aborted.
  const restart: { queryKey: readonly unknown[]; load: boolean }[] = [];
  for (const query of queryClient.getQueryCache().findAll(filter)) {
    const hash = hashOf(query.queryKey);
    const merging = merges.has(hash);
    // A read of the whole list (the first load, or the boundary's page-by-page refresh) is started again; a read of
    // one more page is not, the view asks for it again when it needs it.
    const fetchMore = (query.state.fetchMeta as { fetchMore?: unknown } | null)?.fetchMore;
    const loading = query.state.fetchStatus === 'fetching' && fetchMore === undefined;
    if (merging || loading) restart.push({ queryKey: query.queryKey, load: loading });
    merges.get(hash)?.abort();
    merges.delete(hash);
  }
  void queryClient.cancelQueries(filter).then(() => {
    queryClient.setQueriesData<Lists>(filter, (data) => {
      if (!data) return data;
      const pages = data.pages.map((page) => {
        const items = page.items.filter((item) => (item as { messageId: string }).messageId !== messageId);
        return items.length === page.items.length ? page : { ...page, items };
      });
      return pages.some((page, index) => page !== data.pages[index]) ? { ...data, pages } : data;
    });
    for (const { queryKey, load } of restart) {
      if (load) {
        void queryClient.refetchQueries({ queryKey, exact: true, type: 'active' });
        continue;
      }
      const reader = readers.get(hashOf(queryKey));
      if (reader && queryClient.getQueryData(queryKey) !== undefined)
        void mergeFirstPage(queryClient, queryKey, reader);
    }
  });
  return found;
}

/**
 * The held lists are no longer to be trusted: the ones of the conversation (or, without one, of the whole organization)
 * are thrown away, together with their reads and their "refresh failed" marks. A list a screen shows is read afresh
 * (a list over the plan's history boundary must not stay listed); the others are read when their tab is opened.
 */
export function dropTabLists(
  queryClient: QueryClient,
  orgId: string,
  conversationId?: string,
  remove = false,
): void {
  const filter = {
    queryKey:
      conversationId === undefined ? ['orgs', orgId, 'conversations'] : scopeOf(orgId, conversationId),
    predicate: ({ queryKey }: { queryKey: readonly unknown[] }) => isTabKey(queryKey),
  };
  for (const query of queryClient.getQueryCache().findAll(filter)) {
    const hash = hashOf(query.queryKey);
    merges.get(hash)?.abort();
    merges.delete(hash);
    setFailed(hash, false);
    if (query.getObserversCount() > 0 && !remove) {
      void queryClient.resetQueries({ queryKey: query.queryKey, exact: true });
    } else {
      queryClient.removeQueries({ queryKey: query.queryKey, exact: true });
    }
  }
}

/**
 * The plan's boundary moved: what it hides must not stay listed. A list a screen shows is read again page by page as
 * far as it is held (the rows stay where they are while the pages come in, and the rows past the boundary are gone
 * from the new answer); the lists nobody shows are thrown away.
 */
export function refreshTabListsAfterBoundary(queryClient: QueryClient, orgId: string): void {
  for (const query of queryClient.getQueryCache().findAll({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: ({ queryKey }) => isTabKey(queryKey),
  })) {
    const hash = hashOf(query.queryKey);
    merges.get(hash)?.abort();
    merges.delete(hash);
    setFailed(hash, false);
    if (query.getObserversCount() > 0) {
      void queryClient.refetchQueries({ queryKey: query.queryKey, exact: true });
    } else {
      queryClient.removeQueries({ queryKey: query.queryKey, exact: true });
    }
  }
}

let stopSignOutHook: (() => void) | undefined;
/** Forgets what the module keeps beside the query cache: waiting refreshes, running merges, failure marks (sign-out, tests). */
export function resetTabListState(): void {
  for (const timer of timers.values()) clearTimeout(timer);
  timers.clear();
  for (const controller of merges.values()) controller.abort();
  merges.clear();
  failed.clear();
  for (const listener of failedListeners) listener();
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
