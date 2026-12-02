import { useInfiniteQuery, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import type { FollowedThread, Message, MessagingApi, ReadState } from './api';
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

/** Threads are read again this long after the last change that may have moved them (a burst makes one read). */
export const THREADS_REFRESH_DELAY_MS = 750;
const refreshTimers = new Map<string, ReturnType<typeof setTimeout>>();
const MAX_REFRESH_TIMERS = 50;

/** Reads the followed threads (and the marker) again soon, once for a burst of live events or reads. */
export function scheduleThreadsRefresh(queryClient: QueryClient, orgId: string): void {
  if (refreshTimers.has(orgId) || refreshTimers.size >= MAX_REFRESH_TIMERS) return;
  refreshTimers.set(
    orgId,
    setTimeout(() => {
      refreshTimers.delete(orgId);
      void queryClient.invalidateQueries({ queryKey: threadsScopeKey(orgId) });
    }, THREADS_REFRESH_DELAY_MS),
  );
}

/** Drops a pending refresh (the workspace of the organization is closing). */
export function cancelThreadsRefresh(orgId: string): void {
  clearTimeout(refreshTimers.get(orgId));
  refreshTimers.delete(orgId);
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
    queryFn: async ({ signal }) =>
      (await api.listFollowedThreads(orgId, { unread: true, limit: 1 }, signal)).threads.length > 0,
    enabled,
    staleTime: 60_000,
    retry: false,
  });
  return {
    /** Shown unless the server says threads are off (a failed read does not hide it). */
    available: enabled && !isThreadsUnavailable(query.error),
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
const MAX_ROOT_READS = 3;
let running = 0;
const waiting: (() => void)[] = [];

/** Runs `task` when fewer than `MAX_ROOT_READS` of them are running: a long list does not ask for every root at once. */
async function limited<T>(task: () => Promise<T>, signal: AbortSignal): Promise<T> {
  if (running >= MAX_ROOT_READS) {
    await new Promise<void>((resolve) => {
      waiting.push(resolve);
    });
  }

  running += 1;
  try {
    signal.throwIfAborted();
    return await task();
  } finally {
    running -= 1;
    waiting.shift()?.();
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
export function useThreadRoot(api: MessagingApi, orgId: string, item: FollowedThread) {
  const queryClient = useQueryClient();
  return useQuery({
    queryKey: threadRootKey(orgId, item.rootMessageId),
    queryFn: ({ signal }) =>
      limited(async () => {
        const loaded = loadedRoot(queryClient, orgId, item);
        if (loaded) return loaded;
        const page = await api.listMessages(
          orgId,
          item.conversationId,
          { around: item.rootMessageId, limit: 1 },
          signal,
        );
        const found = page.messages.find(({ id }) => id === item.rootMessageId);
        if (!found) throw new ApiError(404, 'messaging.message_not_found');
        return found;
      }, signal),
    staleTime: 5 * 60_000,
    retry: false,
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
