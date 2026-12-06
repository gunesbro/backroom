import { useInfiniteQuery, useQuery, type QueryClient } from '@tanstack/react-query';
import { conversationScopeKey } from '../queries';
import type { Poll, PollsApi, VoterPage } from './types';

// Explicit keys, under the conversation's scope (so the cleanup that drops a conversation the person lost access to
// drops its polls and their voters too): one poll per message, its voters under it.
export const pollKey = (orgId: string, conversationId: string, messageId: string) =>
  [...conversationScopeKey(orgId, conversationId), 'polls', messageId] as const;
export const votersKey = (orgId: string, conversationId: string, messageId: string, optionId: number) =>
  [...pollKey(orgId, conversationId, messageId), 'voters', optionId] as const;

export type PollCache = Poll;

/** How long a read poll is used again without asking; live events and the row's own changes keep it current. */
export const POLL_STALE_MS = 60_000;

/**
 * Writes a poll the server answered, unless the cache holds a newer one (a read that was on its way while a vote
 * answered must not bring an older state back).
 */
export function writePoll(queryClient: QueryClient, orgId: string, poll: Poll): void {
  queryClient.setQueryData<Poll>(pollKey(orgId, poll.conversationId, poll.messageId), (held) =>
    held && held.versionSeq > poll.versionSeq ? held : poll,
  );
}

/** The poll, read once its row has come into view (`enabled`), one query per poll. */
export function usePoll(
  queryClient: QueryClient,
  api: PollsApi,
  orgId: string,
  conversationId: string,
  messageId: string,
  enabled: boolean,
) {
  return useQuery({
    queryKey: pollKey(orgId, conversationId, messageId),
    queryFn: async ({ signal }) => {
      const read = await api.get(orgId, messageId, signal);
      const held = queryClient.getQueryData<Poll>(pollKey(orgId, conversationId, messageId));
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
  conversationId: string,
  messageId: string,
  optionId: number,
  enabled: boolean,
) {
  return useInfiniteQuery({
    queryKey: votersKey(orgId, conversationId, messageId, optionId),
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

/** How long a single-choice vote waits for a change of mind before it is sent (the guess shows at once). */
export const VOTE_DEBOUNCE_MS = 300;

/** Drops what the votes in flight remember (sign-out, leaving the organization). */
export function forgetVotes(): void {
  latest.clear();
  chains.clear();
}

/**
 * Votes (`optionIds` not empty) or withdraws (empty) with the choice shown at once. Resolves with the server's poll
 * when this was the newest request, and with nothing when a newer one took over (its answer, or its error, is the one
 * that counts). A failed newest request puts back what was there before it, reads the poll again (so a
 * `409 poll_closed` shows the closed poll) and rejects. With `debounce` the request waits a moment and is not sent at all
 * if a newer one came meanwhile.
 */
export function changeVote(
  queryClient: QueryClient,
  api: PollsApi,
  orgId: string,
  conversationId: string,
  messageId: string,
  optionIds: readonly number[],
  { debounce = false }: { debounce?: boolean } = {},
): Promise<Poll | undefined> {
  const key = `${orgId}\u0000${messageId}`;
  const queryKey = pollKey(orgId, conversationId, messageId);
  const number = ++counter;
  latest.set(key, number);
  const before = queryClient.getQueryData<Poll>(queryKey);
  // A read on its way would bring the old state over the guess: it is dropped, keeping what the cache holds.
  void queryClient.cancelQueries({ queryKey, exact: true }, { revert: false });
  if (before) queryClient.setQueryData<Poll>(queryKey, withChoice(before, optionIds));
  const run = async (): Promise<Poll | undefined> => {
    try {
      if (debounce) {
        await new Promise<void>((resolve) => setTimeout(resolve, VOTE_DEBOUNCE_MS));
        if (latest.get(key) !== number) return undefined;
      }
      const poll =
        optionIds.length === 0
          ? await api.withdraw(orgId, messageId)
          : await api.vote(orgId, messageId, [...optionIds]);
      if (latest.get(key) !== number) return undefined;
      writePoll(queryClient, orgId, poll);
      return poll;
    } catch (error) {
      // An older request's error is moot: the newer one decides what the person sees.
      if (latest.get(key) !== number) return undefined;
      // Put back what the person saw before, then read the truth.
      if (before) queryClient.setQueryData<Poll>(queryKey, before);
      void queryClient.invalidateQueries({ queryKey, exact: true });
      throw error;
    } finally {
      if (latest.get(key) === number) latest.delete(key);
    }
  };
  const previous = chains.get(key) ?? Promise.resolve();
  const result = previous.then(run, run);
  const tail = result.then(
    () => undefined,
    () => undefined,
  );
  chains.set(key, tail);
  void tail.then(() => {
    if (chains.get(key) === tail) chains.delete(key);
  });
  return result;
}

/** Closes the poll (its creator) and writes the answer; a refusal reads the poll again, so the row shows what it is now. */
export async function closePoll(
  queryClient: QueryClient,
  api: PollsApi,
  orgId: string,
  conversationId: string,
  messageId: string,
): Promise<Poll> {
  try {
    const poll = await api.close(orgId, messageId);
    writePoll(queryClient, orgId, poll);
    return poll;
  } catch (error) {
    void queryClient.invalidateQueries({ queryKey: pollKey(orgId, conversationId, messageId), exact: true });
    throw error;
  }
}

/** How many polls have a vote on its way or waiting for the next one; zero once everything settled (for tests). */
export const votesInFlight = (): number => latest.size + chains.size;
