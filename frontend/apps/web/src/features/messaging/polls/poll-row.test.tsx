import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Locale } from '@backroom/i18n';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { CREATOR, ORG, VIEWER, fakePolls, pollMessage, pollOf } from './poll-fixtures';
import {
  clearPollReads,
  isPollOnScreen,
  notePollVersion,
  REFETCH_JITTER_MS,
  REFETCH_MIN_MS,
} from './poll-live';
import { pollKey } from './poll-queries';
import { PollRow } from './poll-row';
import { PollsContext } from './polls-context';
import type { Poll } from './types';

// Intersection of the rows under test: absent from the test engine, so a test that needs to move a row off screen
// installs this and drives it.
type Observer = { callback: IntersectionObserverCallback; element: Element };
const observers: Observer[] = [];
class FakeObserver {
  constructor(private readonly callback: IntersectionObserverCallback) {}
  observe(element: Element) {
    observers.push({ callback: this.callback, element });
  }
  disconnect() {
    const at = observers.findIndex((o) => o.callback === this.callback);
    if (at >= 0) observers.splice(at, 1);
  }
  unobserve() {}
  takeRecords() {
    return [];
  }
}
const intersect = (isIntersecting: boolean) => {
  act(() => {
    for (const { callback, element } of observers) {
      callback(
        [{ isIntersecting, target: element } as IntersectionObserverEntry],
        {} as IntersectionObserver,
      );
    }
  });
};

function setup(
  poll: Poll,
  {
    locale = 'en',
    viewer = VIEWER,
    authorAccountId = CREATOR,
  }: { locale?: Locale; viewer?: string; authorAccountId?: string } = {},
) {
  const fake = fakePolls(poll);
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const view = render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <PollsContext.Provider
          value={{
            api: fake.api,
            orgId: ORG,
            conversationId: 'c-1',
            ownAccountId: viewer,
            nameOf: (id) => `Person ${id}`,
          }}
        >
          <PollRow message={pollMessage({ authorAccountId })} />
        </PollsContext.Provider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
  return { ...fake, queryClient, view };
}

beforeEach(() => {
  vi.useRealTimers();
});
afterEach(() => {
  cleanup();
  clearPollReads();
  vi.unstubAllGlobals();
  observers.length = 0;
});

describe('Poll row: reading and showing', () => {
  it('Render_BeforeItIsRead_ShowsTheQuestionFromTheMessage', async () => {
    const { api } = setup(pollOf());
    expect(screen.getByText('Which day for the team dinner?')).toBeTruthy();
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(api.get).toHaveBeenCalledTimes(1);
  });

  it('Render_WhenResultsAreVisible_ShowsPercentagesAndTheCountOfPeople', async () => {
    setup(pollOf());
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(screen.getByText('67%')).toBeTruthy();
    expect(screen.getByText('33%')).toBeTruthy();
    expect(screen.getByText(/3 people voted/)).toBeTruthy();
    expect(screen.getByRole('radio', { name: 'Wednesday' }).getAttribute('aria-describedby')).toBeTruthy();
  });

  it('Render_WhenResultsAreHidden_ShowsNoCountsAndSaysWhenTheyShow', async () => {
    setup(
      pollOf({
        resultsVisibility: 'after_voting',
        resultsVisible: false,
        voterCount: undefined,
        options: [
          { optionId: 1, text: 'Wednesday' },
          { optionId: 2, text: 'Thursday' },
        ],
      }),
    );
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(screen.queryByText(/%/)).toBeNull();
    expect(screen.queryByText(/people voted/)).toBeNull();
    expect(screen.getByText(/Results show once you vote/)).toBeTruthy();
  });

  it('Render_WhenResultsShowOnlyAfterClosing_SaysSo', async () => {
    setup(pollOf({ resultsVisibility: 'after_closing', resultsVisible: false, voterCount: undefined }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(screen.getByText(/Results show when the poll closes/)).toBeTruthy();
  });

  it('Render_WhenClosed_DisablesTheOptionsAndShowsTheClosedMark', async () => {
    setup(pollOf({ closed: true, closedAt: '2026-12-02T10:00:00Z', myOptionIds: [2] }));
    const wednesday = await screen.findByRole('radio', { name: 'Wednesday' });
    expect((wednesday as HTMLInputElement).disabled).toBe(true);
    expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Thursday' }).checked).toBe(true);
    expect(screen.getByText('Closed')).toBeTruthy();
    expect(screen.getByText(/Closed Dec/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Withdraw my vote' })).toBeNull();
  });

  it('Render_InTurkish_UsesTheDesignsTexts', async () => {
    setup(pollOf({ multiple: true, anonymous: true }), { locale: 'tr' });
    await screen.findByRole('checkbox', { name: 'Wednesday' });
    expect(screen.getByText('Birden fazla seçim')).toBeTruthy();
    expect(screen.getByText('Anonim')).toBeTruthy();
    expect(screen.getByText(/3 kişi oy verdi/)).toBeTruthy();
    expect(screen.getByText(/Kapanış:/)).toBeTruthy();
  });

  it('Render_WithoutThePollsContext_ShowsOnlyTheQuestion', () => {
    render(
      <LocaleProvider>
        <PollRow message={pollMessage()} />
      </LocaleProvider>,
    );
    expect(screen.getByText('Which day for the team dinner?')).toBeTruthy();
    expect(screen.queryByRole('radio')).toBeNull();
  });

  it('Render_WhenTheReadFails_OffersToTryAgain', async () => {
    const fake = fakePolls(pollOf());
    fake.api.get.mockRejectedValueOnce(new ApiError(500, 'internal'));
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <LocaleProvider>
        <QueryClientProvider client={queryClient}>
          <PollsContext.Provider
            value={{
              api: fake.api,
              orgId: ORG,
              conversationId: 'c-1',
              ownAccountId: VIEWER,
              nameOf: (id) => id,
            }}
          >
            <PollRow message={pollMessage()} />
          </PollsContext.Provider>
        </QueryClientProvider>
      </LocaleProvider>,
    );
    fireEvent.click(await screen.findByRole('button', { name: 'Try again' }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(fake.api.get).toHaveBeenCalledTimes(2);
  });

  it('Axe_ForAnOpenPollWithResults_FindsNothing', async () => {
    const { view } = setup(pollOf({ myOptionIds: [1] }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    const result = await axe.run(view.container, { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations).toEqual([]);
  });
});

describe('Poll row: voting', () => {
  it('Vote_ForAnOptionOfASingleChoicePoll_SendsItAndShowsTheServersCounts', async () => {
    const { api } = setup(pollOf());
    fireEvent.click(await screen.findByRole('radio', { name: 'Thursday' }));
    // The choice shows at once.
    expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Thursday' }).checked).toBe(true);
    await waitFor(() => {
      expect(api.vote).toHaveBeenCalledExactlyOnceWith(ORG, 'm-poll', [2]);
    });
    await waitFor(() => {
      expect(screen.getByText(/4 people voted/)).toBeTruthy();
    });
    expect(screen.getAllByText('50%')).toHaveLength(2);
  });

  it('Vote_ForAnotherOption_ChangesTheChoice', async () => {
    const { api } = setup(pollOf({ myOptionIds: [1] }));
    fireEvent.click(await screen.findByRole('radio', { name: 'Friday' }));
    await waitFor(() => {
      expect(api.vote).toHaveBeenCalledExactlyOnceWith(ORG, 'm-poll', [3]);
    });
    await waitFor(() => {
      expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Friday' }).checked).toBe(true);
    });
    expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Wednesday' }).checked).toBe(false);
  });

  it('Vote_OnAMultipleChoicePoll_SendsTheWholeSetEachTime', async () => {
    const { api } = setup(pollOf({ multiple: true }));
    fireEvent.click(await screen.findByRole('checkbox', { name: 'Wednesday' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Friday' }));
    await waitFor(() => {
      expect(api.vote).toHaveBeenCalledTimes(2);
    });
    expect(api.vote.mock.calls.map((call) => call[2])).toEqual([[1], [1, 3]]);
  });

  it('Vote_UncheckingTheLastOption_WithdrawsTheVote', async () => {
    const { api } = setup(pollOf({ multiple: true, myOptionIds: [2] }));
    fireEvent.click(await screen.findByRole('checkbox', { name: 'Thursday' }));
    await waitFor(() => {
      expect(api.withdraw).toHaveBeenCalledTimes(1);
    });
    expect(api.vote).not.toHaveBeenCalled();
  });

  it('Withdraw_WithTheButton_SendsItAndSaysSo', async () => {
    const { api } = setup(pollOf({ myOptionIds: [2], voterCount: 3 }));
    fireEvent.click(await screen.findByRole('button', { name: 'Withdraw my vote' }));
    await waitFor(() => {
      expect(api.withdraw).toHaveBeenCalledTimes(1);
    });
    await waitFor(() => {
      expect(screen.getByRole('status').textContent).toBe('Your vote was withdrawn.');
    });
    expect(screen.queryByRole('button', { name: 'Withdraw my vote' })).toBeNull();
  });

  it('Vote_WhenTheResultsWereHidden_ShowThemAfterTheAnswer', async () => {
    const { api } = setup(
      pollOf({
        resultsVisibility: 'after_voting',
        resultsVisible: false,
        voterCount: undefined,
        options: [
          { optionId: 1, text: 'Wednesday' },
          { optionId: 2, text: 'Thursday' },
        ],
      }),
    );
    api.vote.mockImplementation(() =>
      Promise.resolve(
        pollOf({
          versionSeq: 4,
          myOptionIds: [1],
          voterCount: 1,
          options: [
            { optionId: 1, text: 'Wednesday', voteCount: 1 },
            { optionId: 2, text: 'Thursday', voteCount: 0 },
          ],
        }),
      ),
    );
    fireEvent.click(await screen.findByRole('radio', { name: 'Wednesday' }));
    await screen.findByText(/1 person voted/);
    expect(screen.getByText('100%')).toBeTruthy();
  });

  it('Vote_WhenThePollClosedMeanwhile_ShowsTheReasonAndReadsThePollAgain', async () => {
    const { api, state } = setup(pollOf());
    await screen.findByRole('radio', { name: 'Wednesday' });
    api.vote.mockRejectedValueOnce(new ApiError(409, 'messaging.poll_closed'));
    state.poll = { ...state.poll, versionSeq: 9, closed: true, closedAt: '2026-12-02T10:00:00Z' };
    fireEvent.click(screen.getByRole('radio', { name: 'Thursday' }));
    await screen.findByText('This poll is closed.');
    await waitFor(() => {
      expect(api.get).toHaveBeenCalledTimes(2);
    });
    await waitFor(() => {
      expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Thursday' }).disabled).toBe(true);
    });
    expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Thursday' }).checked).toBe(false);
  });

  it('Vote_WhenTheRateLimitHits_PutsTheOldChoiceBackAndSaysHowLongToWait', async () => {
    const { api } = setup(pollOf({ myOptionIds: [1] }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    api.vote.mockRejectedValueOnce(new ApiError(429, 'messaging.rate_limited', 30));
    fireEvent.click(screen.getByRole('radio', { name: 'Friday' }));
    await screen.findByRole('alert');
    expect(screen.getByRole('alert').textContent).toMatch(/30 seconds|1 minute/);
    await waitFor(() => {
      expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Wednesday' }).checked).toBe(true);
    });
  });
});

describe('Poll row: voters', () => {
  it('Voters_OfAnAnonymousPoll_NeverOffersAList', async () => {
    const { api } = setup(pollOf({ anonymous: true, myOptionIds: [1] }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(screen.queryByRole('button', { name: /Who voted/ })).toBeNull();
    expect(api.voters).not.toHaveBeenCalled();
  });

  it('Voters_WhenHiddenResults_AreNotOffered', async () => {
    setup(
      pollOf({
        resultsVisible: false,
        voterCount: undefined,
        options: [
          { optionId: 1, text: 'A' },
          { optionId: 2, text: 'B' },
        ],
      }),
    );
    await screen.findByRole('radio', { name: 'A' });
    expect(screen.queryByRole('button', { name: /Who voted/ })).toBeNull();
  });

  it('Voters_OfAnOption_LoadWhenOpenedAndPageOn', async () => {
    const { api } = setup(pollOf({ myOptionIds: [1] }));
    api.voters
      .mockResolvedValueOnce({
        items: [
          { accountId: VIEWER, votedAt: '2026-12-02T10:00:00Z' },
          { accountId: 'a-2', votedAt: '2026-12-02T09:00:00Z' },
        ],
        next: 'cursor-1',
      })
      .mockResolvedValueOnce({ items: [{ accountId: 'a-3', votedAt: '2026-12-02T08:00:00Z' }], next: null });
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(api.voters).not.toHaveBeenCalled();
    const [open] = screen.getAllByRole('button', { name: /Who voted/ });
    fireEvent.click(open as HTMLElement);
    const list = await screen.findByRole('list', { name: 'Voters for Wednesday' });
    expect(
      within(list)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual(['You', 'Person a-2']);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    await waitFor(() => {
      expect(within(list).getAllByRole('listitem')).toHaveLength(3);
    });
    expect(api.voters).toHaveBeenLastCalledWith(ORG, 'm-poll', 1, 'cursor-1', expect.anything());
  });

  it('Voters_WhenTheServerSaysResultsAreHidden_ShowsThatAndNoNames', async () => {
    const { api } = setup(pollOf());
    api.voters.mockRejectedValue(new ApiError(403, 'messaging.poll_results_hidden'));
    await screen.findByRole('radio', { name: 'Wednesday' });
    fireEvent.click(screen.getAllByRole('button', { name: /Who voted/ })[0] as HTMLElement);
    await screen.findByText('The results are not visible yet.');
  });
});

describe('Poll row: closing', () => {
  it('Close_ByTheCreator_AsksThenClosesThePoll', async () => {
    const { api } = setup(pollOf(), { viewer: CREATOR });
    fireEvent.click(await screen.findByRole('button', { name: 'Close the poll' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('Close the poll?')).toBeTruthy();
    expect(api.close).not.toHaveBeenCalled();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Close the poll' }));
    await waitFor(() => {
      expect(api.close).toHaveBeenCalledTimes(1);
    });
    await screen.findByText('Closed');
    expect(screen.getByRole<HTMLInputElement>('radio', { name: 'Wednesday' }).disabled).toBe(true);
    expect(screen.queryByRole('button', { name: 'Close the poll' })).toBeNull();
  });

  it('Close_OfAnAnonymousPoll_WarnsThatTheMappingIsDeleted', async () => {
    setup(pollOf({ anonymous: true }), { viewer: CREATOR });
    fireEvent.click(await screen.findByRole('button', { name: 'Close the poll' }));
    expect(await screen.findByText(/who voted for what is deleted/)).toBeTruthy();
  });

  it('Close_ForSomeoneElse_IsNotOffered', async () => {
    setup(pollOf());
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(screen.queryByRole('button', { name: 'Close the poll' })).toBeNull();
  });

  it('Close_WhenTheServerRefuses_ShowsTheReason', async () => {
    const { api } = setup(pollOf(), { viewer: CREATOR });
    api.close.mockRejectedValueOnce(new ApiError(403, 'messaging.poll_not_creator'));
    fireEvent.click(await screen.findByRole('button', { name: 'Close the poll' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Close the poll' }));
    await screen.findByText('Only the person who created the poll can close it.');
  });
});

describe('Poll row: live changes', () => {
  const heard = (queryClient: QueryClient, versionSeq: number, random = 0) => {
    notePollVersion(queryClient, ORG, 'c-1', 'm-poll', versionSeq, () => random);
  };

  it('PollChanged_ForAPollOnScreenWithANewerNumber_ReadsItOnceAfterTheJitter', async () => {
    const { api, state, queryClient } = setup(pollOf());
    await screen.findByRole('radio', { name: 'Wednesday' });
    vi.useFakeTimers();
    state.poll = pollOf({
      versionSeq: 5,
      voterCount: 4,
      options: [
        { optionId: 1, text: 'Wednesday', voteCount: 3 },
        { optionId: 2, text: 'Thursday', voteCount: 1 },
        { optionId: 3, text: 'Friday', voteCount: 0 },
      ],
    });
    heard(queryClient, 5);
    heard(queryClient, 4);
    heard(queryClient, 5);
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS - 1);
    expect(api.get).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(api.get).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(REFETCH_JITTER_MS * 2);
    expect(api.get).toHaveBeenCalledTimes(2);
    vi.useRealTimers();
    await screen.findByText(/4 people voted/);
    expect(screen.getByText('The poll results changed.')).toBeTruthy();
  });

  it('PollChanged_WithTheNumberAlreadyHeld_ReadsNothing', async () => {
    const { api, queryClient } = setup(pollOf({ versionSeq: 3 }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    vi.useFakeTimers();
    heard(queryClient, 3);
    heard(queryClient, 2);
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    expect(api.get).toHaveBeenCalledTimes(1);
  });

  it('PollChanged_ForYourOwnVote_IsNotNewerAndReadsNothing', async () => {
    const { api, queryClient } = setup(pollOf());
    fireEvent.click(await screen.findByRole('radio', { name: 'Thursday' }));
    await waitFor(() => {
      expect(api.vote).toHaveBeenCalledTimes(1);
    });
    await screen.findByText(/4 people voted/);
    const held = queryClient.getQueryData<Poll>(pollKey(ORG, 'c-1', 'm-poll'));
    vi.useFakeTimers();
    heard(queryClient, held?.versionSeq ?? 0);
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    expect(api.get).toHaveBeenCalledTimes(1);
  });

  it('PollChanged_ForAPollNotOnScreen_MarksItStaleAndReadsWhenItComesBack', async () => {
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    const { api, state, queryClient } = setup(pollOf());
    // Nothing is read before the row has been on screen.
    expect(api.get).not.toHaveBeenCalled();
    intersect(true);
    await screen.findByRole('radio', { name: 'Wednesday' });
    intersect(false);
    vi.useFakeTimers();
    state.poll = pollOf({ versionSeq: 6 });
    heard(queryClient, 6);
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    expect(api.get).toHaveBeenCalledTimes(1);
    expect(queryClient.getQueryState(pollKey(ORG, 'c-1', 'm-poll'))?.isInvalidated).toBe(true);
    vi.useRealTimers();
    intersect(true);
    await waitFor(() => {
      expect(api.get).toHaveBeenCalledTimes(2);
    });
  });

  it('PollChanged_ForAPollThatWasNeverRead_ReadsNothing', () => {
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    const { api, queryClient } = setup(pollOf());
    heard(queryClient, 9);
    expect(api.get).not.toHaveBeenCalled();
  });

  it('PollChanged_WithTheSameResultsAsBefore_AnnouncesNothing', async () => {
    // A reaction or a pin on the message moves its number but not what the reader sees.
    const { api, state, queryClient } = setup(pollOf());
    await screen.findByRole('radio', { name: 'Wednesday' });
    vi.useFakeTimers();
    state.poll = pollOf({ versionSeq: 7 });
    heard(queryClient, 7);
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    expect(api.get).toHaveBeenCalledTimes(2);
    vi.useRealTimers();
    await waitFor(() => {
      expect(queryClient.getQueryData<Poll>(pollKey(ORG, 'c-1', 'm-poll'))?.versionSeq).toBe(7);
    });
    expect(screen.getByRole('status').textContent).toBe('');
  });

  it('Vote_OfTheReader_AnnouncesNothingAboutChangedResults', async () => {
    setup(pollOf());
    fireEvent.click(await screen.findByRole('radio', { name: 'Thursday' }));
    await screen.findByText(/4 people voted/);
    expect(screen.getByRole('status').textContent).toBe('');
  });

  it('Close_WhenTheServerAnswers409_ShowsItAndReadsThePollAgain', async () => {
    const { api, state } = setup(pollOf(), { viewer: CREATOR });
    fireEvent.click(await screen.findByRole('button', { name: 'Close the poll' }));
    const dialog = await screen.findByRole('dialog');
    api.close.mockRejectedValueOnce(new ApiError(409, 'messaging.poll_closed'));
    state.poll = { ...state.poll, versionSeq: 9, closed: true, closedAt: '2026-12-02T10:00:00Z' };
    fireEvent.click(within(dialog).getByRole('button', { name: 'Close the poll' }));
    await screen.findByText('This poll is closed.');
    await waitFor(() => {
      expect(api.get).toHaveBeenCalledTimes(2);
    });
    await screen.findByText('Closed');
  });

  it('OnScreen_WithTheObserver_IsRegisteredWhileShownAndForgottenOnUnmount', async () => {
    vi.stubGlobal('IntersectionObserver', FakeObserver);
    const { view } = setup(pollOf());
    expect(isPollOnScreen(ORG, 'm-poll')).toBe(false);
    intersect(true);
    await screen.findByRole('radio', { name: 'Wednesday' });
    expect(isPollOnScreen(ORG, 'm-poll')).toBe(true);
    intersect(false);
    expect(isPollOnScreen(ORG, 'm-poll')).toBe(false);
    intersect(true);
    expect(isPollOnScreen(ORG, 'm-poll')).toBe(true);
    view.unmount();
    expect(isPollOnScreen(ORG, 'm-poll')).toBe(false);
    expect(observers).toHaveLength(0);
  });

  it('MessagePage_WithANewerNumber_ReadsThePollForARowOnScreen', async () => {
    const { api, state, queryClient, view } = setup(pollOf({ versionSeq: 3 }));
    await screen.findByRole('radio', { name: 'Wednesday' });
    state.poll = pollOf({ versionSeq: 8 });
    vi.useFakeTimers();
    view.rerender(
      <LocaleProvider locale="en">
        <QueryClientProvider client={queryClient}>
          <PollsContext.Provider
            value={{ api, orgId: ORG, conversationId: 'c-1', ownAccountId: VIEWER, nameOf: (id) => id }}
          >
            <PollRow message={pollMessage({ versionSeq: 8 })} />
          </PollsContext.Provider>
        </QueryClientProvider>
      </LocaleProvider>,
    );
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    expect(api.get).toHaveBeenCalledTimes(2);
  });
});
