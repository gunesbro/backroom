import { QueryClient, type InfiniteData } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { FollowedThreadPage } from './api';
import {
  THREADS_REFRESH_DELAY_MS,
  THREADS_REFRESH_MAX_WAIT_MS,
  cancelThreadsRefresh,
  scheduleThreadsRefresh,
  threadsListKey,
  threadsMarkerKey,
} from './threads-list';

const ORG = 'org-1';
const page = (next: string | null): FollowedThreadPage => ({ threads: [], next });

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  cancelThreadsRefresh(ORG);
  vi.useRealTimers();
});

function client() {
  const queryClient = new QueryClient();
  queryClient.setQueryData<InfiniteData<FollowedThreadPage, string | undefined>>(threadsListKey(ORG, false), {
    pages: [page('c1'), page('c2'), page(null)],
    pageParams: [undefined, 'c1', 'c2'],
  });
  queryClient.setQueryData(threadsMarkerKey(ORG), true);
  const invalidate = vi.spyOn(queryClient, 'invalidateQueries');
  return { queryClient, invalidate };
}

describe('scheduleThreadsRefresh', () => {
  it('Refresh_AfterABurst_RunsOnceAfterTheLastCall', () => {
    const { queryClient, invalidate } = client();

    for (let at = 0; at < 20; at += 1) {
      scheduleThreadsRefresh(queryClient, ORG);
      vi.advanceTimersByTime(100);
    }
    expect(invalidate).not.toHaveBeenCalled();
    vi.advanceTimersByTime(THREADS_REFRESH_DELAY_MS);

    expect(invalidate).toHaveBeenCalledTimes(1);
  });

  it('Refresh_ForAnEndlessStream_RunsAtLeastEveryMaxWait', () => {
    const { queryClient, invalidate } = client();

    for (let at = 0; at < 120; at += 1) {
      scheduleThreadsRefresh(queryClient, ORG);
      vi.advanceTimersByTime(100);
    }

    expect(invalidate.mock.calls.length).toBeGreaterThanOrEqual(2);
    expect(THREADS_REFRESH_MAX_WAIT_MS).toBeGreaterThan(THREADS_REFRESH_DELAY_MS);
  });

  it('Refresh_OfAListWithThreePages_GoesBackToTheFirstPage', () => {
    const { queryClient } = client();

    scheduleThreadsRefresh(queryClient, ORG);
    vi.advanceTimersByTime(THREADS_REFRESH_DELAY_MS);

    const data = queryClient.getQueryData<InfiniteData<FollowedThreadPage, string | undefined>>(
      threadsListKey(ORG, false),
    );
    expect(data?.pages).toHaveLength(1);
    expect(data?.pageParams).toEqual([undefined]);
    expect(data?.pages[0]?.next).toBe('c1');
    expect(queryClient.getQueryState(threadsListKey(ORG, false))?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(threadsMarkerKey(ORG))?.isInvalidated).toBe(true);
  });
});
