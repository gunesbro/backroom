import { useInfiniteQuery, useQuery, type QueryClient } from '@tanstack/react-query';
import type { Poll, PollsApi, VoterPage } from './types';

// Explicit keys: one poll per organization and message, its voters under it (so a poll that is dropped drops them).
export const pollKey = (orgId: string, messageId: string) => ['orgs', orgId, 'polls', messageId] as const;
export const votersKey = (orgId: string, messageId: string, optionId: number) =>
  ['orgs', orgId, 'polls', messageId, 'voters', optionId] as const;

export type PollCache = Poll;

/** How long a read poll is used again without asking; live events and the row's own changes keep it current. */
export const POLL_STALE_MS = 60_000;

/**
 * Writes a poll the server answered, unless the cache holds a newer one (a read that was on its way while a vote
 * answered must not bring an older state back).
 */
export function writePoll(queryClient: QueryClient, orgId: string, poll: Poll): void {
  queryClient.setQueryData<Poll>(pollKey(orgId, poll.messageId), (held) =>
    held && held.versionSeq > poll.versionSeq ? held : poll,
  );
}

/** The poll, read once its row has come into view (`enabled`), one query per poll. */
export function usePoll(
  queryClient: QueryClient,
  api: PollsApi,
  orgId: string,
  messageId: string,
  enabled: boolean,
) {
  return useQuery({
    queryKey: pollKey(orgId, messageId),
    queryFn: async ({ signal }) => {
      const read = await api.get(orgId, messageId, signal);
      const held = queryClient.getQueryData<Poll>(pollKey(orgId, messageId));
      return held && held.versionSeq > read.versionSeq ? held : read;
    },
    staleTime: POLL_STALE_MS,
    gcTime: 5 * 60_000,
    retry: false,
    refetchOnWindowFocus: false,
    enabled,
  });
}

/** The voters of one option, newest first, page by page; read only while the list is open. */
export function useVoters(
  api: PollsApi,
  orgId: string,
  messageId: string,
  optionId: number,
  enabled: boolean,
) {
  return useInfiniteQuery({
    queryKey: votersKey(orgId, messageId, optionId),
    queryFn: ({ pageParam, signal }): Promise<VoterPage> =>
      api.voters(orgId, messageId, optionId, pageParam, signal),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    staleTime: 15_000,
    gcTime: 60_000,
    retry: false,
    refetchOnWindowFocus: false,
    enabled,
  });
}

/** The poll as this reader sees it with `optionIds` chosen (a guess, replaced by the server's answer). */
export function withChoice(poll: Poll, optionIds: readonly number[]): Poll {
  const before = new Set(poll.myOptionIds);
  const after = new Set(optionIds);
  const counted = poll.resultsVisible;
  const options = poll.options.map((option) => {
    if (!counted || option.voteCount === undefined) return option;
    const delta = (after.has(option.optionId) ? 1 : 0) - (before.has(option.optionId) ? 1 : 0);
    return delta === 0 ? option : { ...option, voteCount: Math.max(0, option.voteCount + delta) };
  });
  const voterDelta = (after.size > 0 ? 1 : 0) - (before.size > 0 ? 1 : 0);
  return {
    ...poll,
    options,
    myOptionIds: [...optionIds],
    ...(counted && poll.voterCount !== undefined
      ? { voterCount: Math.max(0, poll.voterCount + voterDelta) }
      : {}),
  };
}

/** The newest request per poll: only it writes its answer or takes its guess back. */
const latest = new Map<string, number>();
/** A poll's changes go one after the other, so the server hears them in the order they were made. */
const chains = new Map<string, Promise<unknown>>();
let counter = 0;

/**
 * Votes (`optionIds` not empty) or withdraws (empty) with the choice shown at once. Resolves with the server's poll
 * when this was the newest request, and rejects with the error otherwise; a failed newest request puts back what was
 * there before it and reads the poll again (so a `409 poll_closed` shows the closed poll).
 */
export function changeVote(
  queryClient: QueryClient,
  api: PollsApi,
  orgId: string,
  messageId: string,
  optionIds: readonly number[],
): Promise<Poll | undefined> {
  const key = `${orgId}\u0000${messageId}`;
  const queryKey = pollKey(orgId, messageId);
  const number = ++counter;
  latest.set(key, number);
  const before = queryClient.getQueryData<Poll>(queryKey);
  if (before) queryClient.setQueryData<Poll>(queryKey, withChoice(before, optionIds));
  const run = async (): Promise<Poll | undefined> => {
    try {
      const poll =
        optionIds.length === 0
          ? await api.withdraw(orgId, messageId)
          : await api.vote(orgId, messageId, [...optionIds]);
      if (latest.get(key) !== number) return undefined;
      writePoll(queryClient, orgId, poll);
      return poll;
    } catch (error) {
      if (latest.get(key) === number) {
        // Put back what the person saw before, then read the truth.
        if (before) queryClient.setQueryData<Poll>(queryKey, before);
        void queryClient.invalidateQueries({ queryKey, exact: true });
      }
      throw error;
    }
  };
  const previous = chains.get(key) ?? Promise.resolve();
  const result = previous.then(run, run);
  chains.set(
    key,
    result.catch(() => undefined),
  );
  return result;
}

/** Closes the poll (its creator) and writes the answer. */
export async function closePoll(
  queryClient: QueryClient,
  api: PollsApi,
  orgId: string,
  messageId: string,
): Promise<Poll> {
  const poll = await api.close(orgId, messageId);
  writePoll(queryClient, orgId, poll);
  return poll;
}
