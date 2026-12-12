import { useCallback, useSyncExternalStore } from 'react';
import {
  useInfiniteQuery,
  useQuery,
  useQueryClient,
  type InfiniteData,
  type QueryClient,
} from '@tanstack/react-query';
import { config } from '@/config';
import { ApiError } from '@/shared/http';
import type { FollowedThread, FollowedThreadPage, Message, MessagingApi, ReadState } from './api';
import { messagesKey, type MessagePages } from './queries';

// The threads the person follows (docs/contracts/phase-2.md, flow 1 "Followed threads"): the list for the "Thread'ler"
// view, and one cheap read of the first unread one for the sidebar's marker. Both live under one scope, so a change
// reads them again together.

/** Everything cached about the organization's followed threads (the lists and the marker). */
export const threadsScopeKey = (orgId: string) => ['orgs', orgId, 'threads'] as const;
export const threadsListKey = (orgId: string, unreadOnly: boolean) =>
  ['orgs', orgId, 'threads', 'list', unreadOnly] as const;
export const threadsMarkerKey = (orgId: string) => ['orgs', orgId, 'threads', 'marker'] as const;
/** A root message shown in the list: kept apart from the conversations' messages (it is read on its own). */
export const threadRootKey = (orgId: string, rootId: string) =>
  ['orgs', orgId, 'thread-roots', rootId] as const;

/** Threads are read again this long after the last change that may have moved them (a trailing debounce). */
export const THREADS_REFRESH_DELAY_MS = 750;
/** A steady stream of changes still makes a read this often at most. */
export const THREADS_REFRESH_MAX_WAIT_MS = 5000;
const pendingRefreshes = new Map<string, { timer: ReturnType<typeof setTimeout>; first: number }>();
const MAX_PENDING_REFRESHES = 50;
/** Organizations whose server answered that threads are off: nothing is read for them again this session. */
const unavailableOrgs = new Set<string>();

/**
 * Reads the followed threads (and the marker) again once a burst of changes has settled: each call moves the read back
 * by the delay, but never past the maximum wait since the first call. The lists go back to their first page, so a view
 * that was scrolled reads one page, not every page it had loaded.
 */
export function scheduleThreadsRefresh(queryClient: QueryClient, orgId: string): void {
  if (unavailableOrgs.has(orgId)) return;
  const now = Date.now();
  const waiting = pendingRefreshes.get(orgId);
  if (!waiting && pendingRefreshes.size >= MAX_PENDING_REFRESHES) return;
  const first = waiting?.first ?? now;
  clearTimeout(waiting?.timer);
  const wait = Math.max(0, Math.min(THREADS_REFRESH_DELAY_MS, THREADS_REFRESH_MAX_WAIT_MS - (now - first)));
  pendingRefreshes.set(orgId, {
    first,
    timer: setTimeout(() => {
      pendingRefreshes.delete(orgId);
      queryClient.setQueriesData<InfiniteData<FollowedThreadPage, string | undefined>>(
        { queryKey: [...threadsScopeKey(orgId), 'list'] },
        (data) =>
          data && data.pages.length > 1
            ? { pages: data.pages.slice(0, 1), pageParams: data.pageParams.slice(0, 1) }
            : data,
      );
      void queryClient.invalidateQueries({ queryKey: threadsScopeKey(orgId) });
    }, wait),
  });
}

/** Drops a pending refresh and what was learned about the server (the workspace of the organization is closing). */
export function cancelThreadsRefresh(orgId: string): void {
  clearTimeout(pendingRefreshes.get(orgId)?.timer);
  pendingRefreshes.delete(orgId);
  unavailableOrgs.delete(orgId);
}

/** The server has threads off: `GET /threads` answers this and the entry is not offered. */
export const isThreadsUnavailable = (error: unknown): boolean =>
  error instanceof ApiError && error.code === 'messaging.threads_unavailable';

/**
 * The sidebar's entry: whether the server has threads on (the first read says so), and whether any followed thread has
 * unread replies. One thread is asked for, so the read is as small as it can be; nothing polls.
 */
export function useThreadsMarker(api: MessagingApi, orgId: string, enabled: boolean) {
  const query = useQuery({
    queryKey: threadsMarkerKey(orgId),
    queryFn: async ({ signal }) => {
      try {
        return (await api.listFollowedThreads(orgId, { unread: true, limit: 1 }, signal)).threads.length > 0;
      } catch (error) {
        // Threads are off on this server: nothing reads them (or refreshes them) again this session.
        if (isThreadsUnavailable(error)) unavailableOrgs.add(orgId);
        throw error;
      }
    },
    enabled,
    staleTime: 60_000,
    retry: false,
  });
  return {
    /** Offered once the server has answered, unless it says threads are off (a failed read does not hide it). */
    available: enabled && (query.isSuccess || (query.isError && !isThreadsUnavailable(query.error))),
    unread: query.data === true,
  };
}

/** The followed threads, page by page (keyset), all of them or only those with unread replies. */
export function useFollowedThreads(api: MessagingApi, orgId: string, unreadOnly: boolean) {
  return useInfiniteQuery({
    queryKey: threadsListKey(orgId, unreadOnly),
    queryFn: ({ pageParam, signal }) =>
      api.listFollowedThreads(orgId, { after: pageParam, unread: unreadOnly }, signal),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    staleTime: 30_000,
  });
}

/** At most this many roots are read at once for the list's items. */
export const MAX_ROOT_READS = 3;
let active = 0;
const queue: (() => void)[] = [];

/**
 * Runs `task` when fewer than `MAX_ROOT_READS` of them are running. A slot that frees up goes straight to the next
 * waiter (the count does not drop and rise again), so a late caller cannot slip in front of the queue.
 */
async function limited<T>(task: () => Promise<T>, signal: AbortSignal): Promise<T> {
  if (active >= MAX_ROOT_READS) {
    await new Promise<void>((resolve) => {
      queue.push(resolve);
    });
  } else {
    active += 1;
  }

  try {
    signal.throwIfAborted();
    return await task();
  } finally {
    const next = queue.shift();
    if (next) next();
    else active -= 1;
  }
}

/** The root among the messages already loaded for its conversation, if it is there. */
function loadedRoot(queryClient: QueryClient, orgId: string, item: FollowedThread): Message | undefined {
  const data = queryClient.getQueryData<MessagePages>(messagesKey(orgId, item.conversationId));
  for (const page of data?.pages ?? []) {
    const found = page.messages.find(({ id }) => id === item.rootMessageId);
    if (found) return found;
  }

  return undefined;
}

/**
 * The root of a followed thread, for the list's preview. There is no batch read, so it comes from the messages already
 * loaded for its conversation, or else from one read of just that message (`around` with `limit=1`); the list asks only
 * for the items on screen, and at most three reads run at a time.
 */
export function useThreadRoot(api: MessagingApi, orgId: string, item: FollowedThread, enabled = true) {
  const queryClient = useQueryClient();
  return useQuery({
    queryKey: threadRootKey(orgId, item.rootMessageId),
    queryFn: ({ signal }) => {
      // What is loaded costs no read and takes no slot.
      const loaded = loadedRoot(queryClient, orgId, item);
      if (loaded) return Promise.resolve(loaded);
      return limited(async () => {
        const page = await api.listMessages(
          orgId,
          item.conversationId,
          { around: item.rootMessageId, limit: 1 },
          signal,
        );
        const found = page.messages.find(({ id }) => id === item.rootMessageId);
        if (!found) throw new ApiError(404, 'messaging.message_not_found');
        return found;
      }, signal);
    },
    staleTime: 5 * 60_000,
    retry: false,
    // A root the plan hides is not asked for (it would answer 404).
    enabled,
  });
}

/** The person's position in a thread as the cached lists know it (to start a thread panel from it), if they do. */
export function knownThreadPosition(
  queryClient: QueryClient,
  orgId: string,
  threadId: string,
): Pick<ReadState, 'lastReadSeq' | 'version'> | undefined {
  const lists = queryClient.getQueriesData<{ pages: { threads: FollowedThread[] }[] }>({
    queryKey: [...threadsScopeKey(orgId), 'list'],
  });
  for (const [, data] of lists) {
    for (const page of data?.pages ?? []) {
      const found = page.threads.find((item) => item.threadId === threadId);
      if (found) return { lastReadSeq: found.readState.lastReadSeq, version: found.readState.version };
    }
  }

  return undefined;
}

/** The loaded root a live event names (by its id, or by its thread's), if the conversation's messages hold it. */
function cachedRoot(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  match: { rootId?: string; threadId?: string },
): Message | undefined {
  const data = queryClient.getQueryData<MessagePages>(messagesKey(orgId, conversationId));
  for (const page of data?.pages ?? []) {
    const found = page.messages.find((message) =>
      match.rootId === undefined ? message.thread?.threadId === match.threadId : message.id === match.rootId,
    );
    if (found) return found;
  }

  return undefined;
}

/** The client knows the person does not follow this thread (its loaded root says so): its events move nothing here. */
export function isKnownUnfollowed(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  match: { rootId?: string; threadId?: string },
): boolean {
  return cachedRoot(queryClient, orgId, conversationId, match)?.thread?.following === false;
}

/** Whether this id is a thread the client knows: one of the followed threads, or the thread of a loaded root. */
export function isKnownThread(queryClient: QueryClient, orgId: string, threadId: string): boolean {
  const lists = queryClient.getQueriesData<InfiniteData<FollowedThreadPage, string | undefined>>({
    queryKey: [...threadsScopeKey(orgId), 'list'],
  });
  for (const [, data] of lists) {
    if (data?.pages.some((page) => page.threads.some((item) => item.threadId === threadId))) return true;
  }

  const loaded = queryClient.getQueriesData<MessagePages>({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: ({ queryKey }) => queryKey[4] === 'messages',
  });
  return loaded.some(([, data]) =>
    data?.pages.some((page) => page.messages.some((message) => message.thread?.threadId === threadId)),
  );
}

/** The conversation was lost (left, removed): its threads leave the lists and their roots leave the cache. */
export function forgetConversationThreads(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
): void {
  const lists = queryClient.getQueriesData<InfiniteData<FollowedThreadPage, string | undefined>>({
    queryKey: [...threadsScopeKey(orgId), 'list'],
  });
  for (const [key, data] of lists) {
    if (!data) continue;
    for (const page of data.pages) {
      for (const item of page.threads) {
        if (item.conversationId === conversationId) {
          queryClient.removeQueries({ queryKey: threadRootKey(orgId, item.rootMessageId) });
        }
      }
    }

    queryClient.setQueryData<InfiniteData<FollowedThreadPage, string | undefined>>(key, {
      ...data,
      pages: data.pages.map((page) => ({
        ...page,
        threads: page.threads.filter((item) => item.conversationId !== conversationId),
      })),
    });
  }

  void queryClient.invalidateQueries({ queryKey: threadsMarkerKey(orgId) });
}

/** Whether a followed thread of the cached lists is marked `rootHidden` (Phase 2 step 20): the plan hides its root message. */
export function useIsRootHidden(orgId: string, threadId: string | undefined): boolean {
  const queryClient = useQueryClient();
  const read = useCallback(() => {
    if (!config.planLimitsEnabled || threadId === undefined) return false;
    const lists = queryClient.getQueriesData<{ pages: { threads: FollowedThread[] }[] }>({
      queryKey: [...threadsScopeKey(orgId), 'list'],
    });
    return lists.some(([, data]) =>
      data?.pages.some((page) =>
        page.threads.some((item) => item.threadId === threadId && item.rootHidden === true),
      ),
    );
  }, [queryClient, orgId, threadId]);
  // The lists change under the panel (a sync, an event, a read): the answer follows them.
  return useSyncExternalStore((notify) => queryClient.getQueryCache().subscribe(notify), read, read);
}
