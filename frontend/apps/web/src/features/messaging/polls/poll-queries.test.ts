import { QueryClient } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { forgetConversation } from '../live-cache';
import { ORG, fakePolls, pollOf } from './poll-fixtures';
import {
  VOTE_DEBOUNCE_MS,
  changeVote,
  closePoll,
  pollKey,
  votersKey,
  votesInFlight,
  writePoll,
} from './poll-queries';
import type { Poll } from './types';

const KEY = pollKey(ORG, 'c-1', 'm-poll');
const client = () => new QueryClient({ defaultOptions: { queries: { retry: false } } });
const deferred = <T>() => {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
};

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

describe('changeVote', () => {
  it('Vote_ChangedAgainWithinTheDebounce_SendsOnlyTheLastChoiceAndShowsEachAtOnce', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf());
    queryClient.setQueryData(KEY, pollOf());
    const first = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [1], { debounce: true });
    expect(queryClient.getQueryData<Poll>(KEY)?.myOptionIds).toEqual([1]);
    await vi.advanceTimersByTimeAsync(100);
    const second = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [2], { debounce: true });
    expect(queryClient.getQueryData<Poll>(KEY)?.myOptionIds).toEqual([2]);
    await vi.advanceTimersByTimeAsync(100);
    const third = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [3], { debounce: true });
    await vi.advanceTimersByTimeAsync(VOTE_DEBOUNCE_MS * 3);
    expect(await first).toBeUndefined();
    expect(await second).toBeUndefined();
    expect((await third)?.myOptionIds).toEqual([3]);
    expect(api.vote).toHaveBeenCalledTimes(1);
    expect(api.vote).toHaveBeenCalledWith(ORG, 'm-poll', [3]);
  });

  it('Vote_WhenTheOlderAnswerComesAfterANewerGuess_DoesNotPutTheOlderOneBack', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf());
    queryClient.setQueryData(KEY, pollOf());
    const [firstCall, secondCall] = [deferred<Poll>(), deferred<Poll>()] as const;
    api.vote.mockImplementationOnce(() => firstCall.promise).mockImplementationOnce(() => secondCall.promise);
    const first = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [1]);
    const second = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [1, 2]);
    // The changes go one after the other: the second is sent only when the first has been answered.
    await vi.advanceTimersByTimeAsync(0);
    expect(api.vote).toHaveBeenCalledTimes(1);
    firstCall.resolve(pollOf({ versionSeq: 4, myOptionIds: [1] }));
    expect(await first).toBeUndefined();
    expect(queryClient.getQueryData<Poll>(KEY)?.myOptionIds).toEqual([1, 2]);
    await vi.advanceTimersByTimeAsync(0);
    secondCall.resolve(pollOf({ versionSeq: 5, myOptionIds: [1, 2] }));
    expect((await second)?.versionSeq).toBe(5);
    expect(queryClient.getQueryData<Poll>(KEY)?.versionSeq).toBe(5);
  });

  it('Vote_WhenAnOlderRequestFailsButTheNewerWorks_RaisesNoError', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf());
    queryClient.setQueryData(KEY, pollOf());
    api.vote.mockRejectedValueOnce(new ApiError(500, 'internal'));
    const first = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [1]);
    const second = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [2]);
    await expect(first).resolves.toBeUndefined();
    await expect(second).resolves.toMatchObject({ myOptionIds: [2] });
  });

  it('Vote_WhenTheNewestFails_PutsTheOldChoiceBackReadsAgainAndRaisesTheError', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf({ myOptionIds: [1] }));
    queryClient.setQueryData(KEY, pollOf({ myOptionIds: [1] }));
    api.vote.mockRejectedValueOnce(new ApiError(409, 'messaging.poll_closed'));
    const result = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [2]);
    const caught = expect(result).rejects.toMatchObject({ code: 'messaging.poll_closed' });
    await vi.advanceTimersByTimeAsync(0);
    await caught;
    expect(queryClient.getQueryData<Poll>(KEY)?.myOptionIds).toEqual([1]);
    expect(queryClient.getQueryState(KEY)?.isInvalidated).toBe(true);
  });

  it('Vote_WhileAReadIsOnItsWay_KeepsTheGuessAndDropsTheOldRead', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf());
    const read = deferred<Poll>();
    const reading = queryClient.query({ queryKey: KEY, queryFn: () => read.promise, staleTime: 0 });
    void reading.catch(() => undefined);
    queryClient.setQueryData(KEY, pollOf());
    void queryClient.refetchQueries({ queryKey: KEY });
    const voting = changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [2]);
    // The read that was on its way answers with the state from before the vote.
    read.resolve(pollOf({ versionSeq: 3, myOptionIds: [] }));
    await vi.advanceTimersByTimeAsync(0);
    expect(queryClient.getQueryData<Poll>(KEY)?.myOptionIds).toEqual([2]);
    await voting;
  });

  it('Vote_AfterEverythingSettled_LeavesNothingBehind', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf());
    queryClient.setQueryData(KEY, pollOf());
    await changeVote(queryClient, api, ORG, 'c-1', 'm-poll', [1]);
    await changeVote(queryClient, api, ORG, 'c-1', 'm-poll', []);
    await vi.advanceTimersByTimeAsync(0);
    expect(votesInFlight()).toBe(0);
  });
});

describe('closePoll', () => {
  it('Close_WhenRefused_ReadsThePollAgain', async () => {
    const queryClient = client();
    const { api } = fakePolls(pollOf());
    queryClient.setQueryData(KEY, pollOf());
    api.close.mockRejectedValueOnce(new ApiError(409, 'messaging.poll_closed'));
    await expect(closePoll(queryClient, api, ORG, 'c-1', 'm-poll')).rejects.toBeInstanceOf(ApiError);
    expect(queryClient.getQueryState(KEY)?.isInvalidated).toBe(true);
  });
});

describe('Keys', () => {
  it('Forget_WhenAccessToTheConversationEnds_DropsItsPollsAndVoters', () => {
    const queryClient = client();
    queryClient.setQueryData(KEY, pollOf());
    queryClient.setQueryData(votersKey(ORG, 'c-1', 'm-poll', 1), { pages: [], pageParams: [] });
    queryClient.setQueryData(pollKey(ORG, 'c-2', 'm-other'), pollOf({ conversationId: 'c-2' }));
    forgetConversation(queryClient, ORG, 'c-1');
    expect(queryClient.getQueryData(KEY)).toBeUndefined();
    expect(queryClient.getQueryData(votersKey(ORG, 'c-1', 'm-poll', 1))).toBeUndefined();
    expect(queryClient.getQueryData(pollKey(ORG, 'c-2', 'm-other'))).toBeDefined();
  });

  it('Write_WhenTheCacheHoldsANewerPoll_KeepsIt', () => {
    const queryClient = client();
    queryClient.setQueryData(KEY, pollOf({ versionSeq: 9 }));
    writePoll(queryClient, ORG, pollOf({ versionSeq: 4 }));
    expect(queryClient.getQueryData<Poll>(KEY)?.versionSeq).toBe(9);
  });
});
