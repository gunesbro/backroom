import { QueryClient } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { clearBoundaryTimers, MAX_BOUNDARY_DELAY_MS, scheduleBoundarySync } from './boundary-event';

// HistoryBoundaryChanged: the sync runs after a random wait of 0 to 30 seconds, once per burst of events.

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return { config: { ...original.config, planLimitsEnabled: true, syncEnabled: true } };
});

let queryClient: QueryClient;
const run = vi.fn(() => Promise.resolve());

beforeEach(() => {
  vi.useFakeTimers();
  queryClient = new QueryClient();
  run.mockClear();
});

afterEach(() => {
  clearBoundaryTimers();
  vi.useRealTimers();
});

describe('scheduleBoundarySync', () => {
  it('Schedule_WithARandomHalf_RunsTheSyncAfterFifteenSecondsAndNotBefore', async () => {
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0.5,
    );

    await vi.advanceTimersByTimeAsync(14_999);
    expect(run).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(run).toHaveBeenCalledExactlyOnceWith('boundary');
  });

  it('Schedule_TheLargestRandom_StaysBelowThirtySeconds', async () => {
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0.999_999,
    );

    await vi.advanceTimersByTimeAsync(MAX_BOUNDARY_DELAY_MS - 1);
    expect(run).toHaveBeenCalledTimes(1);
  });

  it('Schedule_TheSmallestRandom_RunsWithoutWaiting', async () => {
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0,
    );

    await vi.advanceTimersByTimeAsync(0);
    expect(run).toHaveBeenCalledTimes(1);
  });

  it('Schedule_SeveralEventsInTheWait_MakeOneRun', async () => {
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0.1,
    );
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0.9,
    );
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0.9,
    );

    await vi.advanceTimersByTimeAsync(MAX_BOUNDARY_DELAY_MS);
    expect(run).toHaveBeenCalledTimes(1);
    // A later event is a new wait.
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0,
    );
    await vi.advanceTimersByTimeAsync(0);
    expect(run).toHaveBeenCalledTimes(2);
  });

  it('Clear_BeforeTheWaitEnds_NeverRuns', async () => {
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0.5,
    );
    clearBoundaryTimers();

    await vi.advanceTimersByTimeAsync(MAX_BOUNDARY_DELAY_MS);
    expect(run).not.toHaveBeenCalled();
  });
});

describe('the run itself', () => {
  it('Run_TheEngineStartedAfterTheEventWasHeard_UsesTheSyncOfTheMomentTheWaitEnds', async () => {
    let current: { run: typeof run; active: boolean } = {
      run: vi.fn(() => Promise.resolve()),
      active: false,
    };
    const late = vi.fn(() => Promise.resolve());
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => current,
      () => 0.5,
    );
    current = { run: late, active: true };

    await vi.advanceTimersByTimeAsync(15_000);

    expect(late).toHaveBeenCalledExactlyOnceWith('boundary');
  });

  it('Run_NoEngineIsRunning_ReadsTheListsAgainAndForgetsWhatNobodyShows', async () => {
    queryClient.setQueryData(['orgs', 'org-1', 'conversations', 'c1', 'messages'], {
      pages: [],
      pageParams: [],
    });
    queryClient.setQueryData(['orgs', 'org-1', 'thread-roots', 'r1'], { x: 1 });
    const invalidated = vi.spyOn(queryClient, 'invalidateQueries');
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: false }),
      () => 0,
    );

    await vi.advanceTimersByTimeAsync(0);

    expect(run).not.toHaveBeenCalled();
    expect(invalidated).toHaveBeenCalledWith({ queryKey: ['orgs', 'org-1', 'conversations', 'list'] });
    expect(queryClient.getQueryData(['orgs', 'org-1', 'conversations', 'c1', 'messages'])).toBeUndefined();
    expect(queryClient.getQueryData(['orgs', 'org-1', 'thread-roots', 'r1'])).toBeUndefined();
  });

  it('Run_AnyWay_MarksPinsSavedItemsAndThreadsStale', async () => {
    const keys = [
      ['orgs', 'org-1', 'conversations', 'c1', 'pins'],
      ['orgs', 'org-1', 'saved', 'saved'],
      ['orgs', 'org-1', 'threads', 'list', false],
    ];
    for (const key of keys) queryClient.setQueryData(key, { x: 1 });
    scheduleBoundarySync(
      queryClient,
      'org-1',
      () => ({ run, active: true }),
      () => 0,
    );

    await vi.advanceTimersByTimeAsync(0);

    for (const key of keys) expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true);
  });
});
