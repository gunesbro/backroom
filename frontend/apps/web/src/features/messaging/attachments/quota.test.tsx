import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { runSignOutHooks } from '@/shared/sign-out-hooks';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from '../composer';
import {
  forgetOrganizationUsage,
  forgetQuotaUsage,
  nextTicket,
  noteQuotaUsage,
  usageParts,
} from './quota-usage';
import type { FilesApi, StartedUpload } from './types';

const flags = vi.hoisted(() => ({ planLimits: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get planLimitsEnabled() {
        return flags.planLimits;
      },
    },
  };
});

const GB = 1024 ** 3;
const MB = 1024 ** 2;

function required<T>(value: T | null | undefined): T {
  if (value === null || value === undefined) throw new Error('Expected a value.');
  return value;
}

/** A failure is shown in the row and told again in the polite status, so its text is found more than once. */
const findFirstText = async (text: string | RegExp) => required((await screen.findAllByText(text))[0]);

const started = (fileId: string, usage?: StartedUpload['usage']): StartedUpload => ({
  fileId,
  uploadUrl: 'https://store.example.test/bucket/key?sig=1',
  method: 'PUT',
  headers: {},
  expiresAt: '2026-12-11T10:15:00Z',
  ...(usage ? { usage } : {}),
});

function fakeFiles(overrides: Partial<FilesApi> = {}) {
  const api = {
    start: vi.fn(() => Promise.resolve(started('file-1'))),
    put: vi.fn(() => Promise.resolve()),
    complete: vi.fn((_org: string, fileId: string) =>
      Promise.resolve({ id: fileId, status: 'ready' as const, kind: 'document', size: 5, name: 'x' }),
    ),
    downloadUrl: vi.fn(),
    remove: vi.fn(() => Promise.resolve()),
    ...overrides,
  } satisfies FilesApi;
  return api;
}

function renderComposer(api: FilesApi, locale: 'en' | 'tr' = 'en', orgId = 'org-1') {
  return render(
    <LocaleProvider locale={locale}>
      <Composer channelName="general" onSend={vi.fn()} attachments={{ api, orgId, conversationId: 'c-1' }} />
    </LocaleProvider>,
  );
}

const choose = (container: HTMLElement, name = 'notes.txt') => {
  const input = required(container.querySelector<HTMLInputElement>('input[type="file"]'));
  fireEvent.change(input, { target: { files: [new File(['hello'], name, { type: 'text/plain' })] } });
};

beforeEach(() => {
  flags.planLimits = true;
  forgetQuotaUsage();
});
afterEach(() => {
  vi.useRealTimers();
  cleanup();
});

describe('usageParts', () => {
  it('UsageParts_InTurkish_FollowsTheUnitAsItIsRead', () => {
    expect(usageParts({ usedBytes: 4.3 * GB, quotaBytes: 5 * GB }, 'tr')).toEqual({
      used: '4,3 GB',
      quota: '5 GB',
      usedSuffix: 'ı',
      quotaSuffix: 'ın',
    });
  });

  it.each([
    [900, 'B', 'ı', 'ın'],
    [900 * 1024, 'KB', 'ı', 'ın'],
    [90 * MB, 'MB', 'ı', 'ın'],
    [9 * GB, 'GB', 'ı', 'ın'],
  ])('UsageParts_ForTheValue%s_Is%s_WithTheSuffixOfItsLastVowel', (bytes, unit, usedSuffix, quotaSuffix) => {
    const parts = usageParts({ usedBytes: bytes, quotaBytes: bytes }, 'tr');

    expect(parts.used.endsWith(unit)).toBe(true);
    expect(parts.usedSuffix).toBe(usedSuffix);
    expect(parts.quotaSuffix).toBe(quotaSuffix);
  });

  it.each([
    [4.96 * GB, '4.9 GB'],
    [5 * GB, '5 GB'],
    [6 * GB, '6 GB'],
  ])('UsageParts_ForUsed%s_NeverReadsAsMoreThanItIs_%s', (used, text) => {
    expect(usageParts({ usedBytes: used, quotaBytes: 5 * GB }, 'en')).toMatchObject({
      used: text,
      quota: '5 GB',
    });
  });

  it('UsageParts_ForTurkishUsedBelowFull_RoundsDownToo', () => {
    expect(usageParts({ usedBytes: 4.96 * GB, quotaBytes: 5 * GB }, 'tr').used).toBe('4,9 GB');
  });

  it('Line_AndRefusal_ShowTheSameFiguresAboveALoweredQuota', async () => {
    const refusal = new ApiError(409, 'files.quota_exceeded', undefined, undefined, {
      usedBytes: 6 * GB,
      quotaBytes: 5 * GB,
    });
    const { container } = renderComposer(fakeFiles({ start: vi.fn(() => Promise.reject(refusal)) }));

    choose(container);

    expect(await findFirstText(/6 GB of 5 GB is used/)).toBeInTheDocument();
    expect(screen.getByText('6 GB of 5 GB used')).toBeInTheDocument();
  });

  it('UsageParts_InEnglish_HasNoSuffixAndAPointForDecimals', () => {
    expect(usageParts({ usedBytes: 4.3 * GB, quotaBytes: 5 * GB }, 'en')).toEqual({
      used: '4.3 GB',
      quota: '5 GB',
      usedSuffix: '',
      quotaSuffix: '',
    });
  });
});

describe('The quota line of the composer', () => {
  it('Line_BelowEightyPercent_IsNotShown', async () => {
    const api = fakeFiles({
      start: vi.fn(() => Promise.resolve(started('file-1', { usedBytes: 3.9 * GB, quotaBytes: 5 * GB }))),
    });
    const { container } = renderComposer(api);

    choose(container);

    await screen.findByText(/Ready/);
    expect(screen.queryByText(/used$/)).toBeNull();
  });

  it('Line_AtEightyPercent_ShowsTheUsageInEnglishWithoutALiveRegion', async () => {
    const api = fakeFiles({
      start: vi.fn(() => Promise.resolve(started('file-1', { usedBytes: 4 * GB, quotaBytes: 5 * GB }))),
    });
    const { container } = renderComposer(api);

    choose(container);

    const line = await screen.findByText('4 GB of 5 GB used');
    expect(line.closest('[role="status"], [aria-live]')).toBeNull();
  });

  it('Line_InTurkish_IsTheContractsSentenceWithRealNumbers', async () => {
    const api = fakeFiles({
      start: vi.fn(() => Promise.resolve(started('file-1', { usedBytes: 4.3 * GB, quotaBytes: 5 * GB }))),
    });
    const { container } = renderComposer(api, 'tr');

    choose(container);

    expect(await screen.findByText("5 GB'ın 4,3 GB'ı kullanılıyor")).toBeInTheDocument();
  });

  it('Line_WhenTheOrganizationHasNoQuota_GoesAway', async () => {
    const api = fakeFiles();
    noteQuotaUsage('org-1', { usedBytes: 5 * GB, quotaBytes: 5 * GB });
    const { container } = renderComposer(api);
    expect(await screen.findByText('5 GB of 5 GB used')).toBeInTheDocument();

    choose(container);

    await waitFor(() => {
      expect(screen.queryByText('5 GB of 5 GB used')).toBeNull();
    });
  });

  it('Line_IsKeptPerOrganizationAndForgottenOnSignOut', async () => {
    noteQuotaUsage('org-2', { usedBytes: 5 * GB, quotaBytes: 5 * GB });
    renderComposer(fakeFiles(), 'en', 'org-1');
    expect(screen.queryByText(/used$/)).toBeNull();
    cleanup();
    renderComposer(fakeFiles(), 'en', 'org-2');
    expect(await screen.findByText('5 GB of 5 GB used')).toBeInTheDocument();

    await act(async () => {
      await runSignOutHooks({});
    });

    expect(screen.queryByText(/used$/)).toBeNull();
  });

  it('Line_Accessibility_HasNoViolations', async () => {
    noteQuotaUsage('org-1', { usedBytes: 4.5 * GB, quotaBytes: 5 * GB });
    const { container } = renderComposer(fakeFiles());
    await screen.findByText('4.5 GB of 5 GB used');

    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);
  });
});

describe('A refused upload (409 files.quota_exceeded)', () => {
  const refusal = () =>
    new ApiError(409, 'files.quota_exceeded', undefined, undefined, {
      usedBytes: 4.9 * GB,
      quotaBytes: 5 * GB,
    });

  it('Upload_WhenOverQuota_NamesTheUsageKeepsTheFileAndStartsANewUploadOnRetry', async () => {
    const start = vi
      .fn<FilesApi['start']>()
      .mockRejectedValueOnce(refusal())
      .mockResolvedValue(started('file-2'));
    const api = fakeFiles({ start });
    const { container } = renderComposer(api);

    choose(container);

    expect(
      await findFirstText(/There is not enough storage space left: 4\.9 GB of 5 GB is used\./),
    ).toBeInTheDocument();
    expect(screen.getByText('notes.txt')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Remove notes.txt' })).toBeInTheDocument();
    // The line of the composer follows what the refusal said.
    expect(screen.getByText('4.9 GB of 5 GB used')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));

    await screen.findByText(/Ready/);
    expect(start).toHaveBeenCalledTimes(2);
    expect(api.put).toHaveBeenCalledOnce();
  });

  it('Upload_WhenOverQuotaInTurkish_NamesTheUsageWithTheRightSuffixes', async () => {
    const { container } = renderComposer(fakeFiles({ start: vi.fn(() => Promise.reject(refusal())) }), 'tr');

    choose(container);

    expect(
      await findFirstText(/Depolama alanı yetmiyor: 5 GB'ın 4,9 GB'ı kullanılıyor\./),
    ).toBeInTheDocument();
  });

  it('Upload_WhenOverQuotaWithoutNumbers_SaysThereIsNoSpaceLeft', async () => {
    const { container } = renderComposer(
      fakeFiles({ start: vi.fn(() => Promise.reject(new ApiError(409, 'files.quota_exceeded'))) }),
    );

    choose(container);

    expect(await findFirstText(/no storage space left/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument();
  });
});

describe('A pending upload that expired', () => {
  it('Upload_WhenCompleteAnswersUnknownAfterALongPause_SaysItTookTooLongNotBlocked', async () => {
    const complete = vi
      .fn<FilesApi['complete']>()
      .mockRejectedValueOnce(new ApiError(404, 'files.not_found'))
      .mockImplementation((_org, fileId) =>
        Promise.resolve({ id: fileId, status: 'ready', kind: 'document', size: 5, name: 'x' }),
      );
    const start = vi
      .fn<FilesApi['start']>()
      .mockResolvedValueOnce(started('file-1'))
      .mockResolvedValue(started('file-2'));
    const api = fakeFiles({ start, complete });
    const { container } = renderComposer(api);

    choose(container);

    expect(
      await findFirstText(/The upload took too long and was cancelled\. Try again\./),
    ).toBeInTheDocument();
    expect(screen.queryByText(/blocked by the security check/)).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));

    await screen.findByText(/Ready/);
    expect(start).toHaveBeenCalledTimes(2);
    expect(api.put).toHaveBeenCalledTimes(2);
  });
});

describe('The remembered usage', () => {
  it('Note_WhenTheAnswerBelongsToAnOlderStart_IsIgnored', async () => {
    const older = nextTicket();
    const newer = nextTicket();
    noteQuotaUsage('org-1', { usedBytes: 4.5 * GB, quotaBytes: 5 * GB }, newer);
    noteQuotaUsage('org-1', { usedBytes: 4 * GB, quotaBytes: 5 * GB }, older);
    renderComposer(fakeFiles());

    expect(await screen.findByText('4.5 GB of 5 GB used')).toBeInTheDocument();
  });

  it('Forget_AfterADelete_HidesTheLineAndAnAnswerAlreadyOnItsWayIsStillAccepted', async () => {
    noteQuotaUsage('org-1', { usedBytes: 4.5 * GB, quotaBytes: 5 * GB });
    const inFlight = nextTicket();
    renderComposer(fakeFiles());
    expect(await screen.findByText('4.5 GB of 5 GB used')).toBeInTheDocument();

    act(() => {
      forgetOrganizationUsage('org-1');
    });
    await waitFor(() => {
      expect(screen.queryByText(/used$/)).toBeNull();
    });
    // The start sent before the delete answers after it: its numbers are still the newest news.
    act(() => {
      noteQuotaUsage('org-1', { usedBytes: 4.2 * GB, quotaBytes: 5 * GB }, inFlight);
    });

    expect(await screen.findByText('4.2 GB of 5 GB used')).toBeInTheDocument();
  });

  it('Remove_OfAnUploadedFile_ForgetsTheUsageUntilTheNextStart', async () => {
    const { container } = renderComposer(
      fakeFiles({
        start: vi.fn(() => Promise.resolve(started('file-1', { usedBytes: 4.5 * GB, quotaBytes: 5 * GB }))),
      }),
    );
    choose(container);
    expect(await screen.findByText('4.5 GB of 5 GB used')).toBeInTheDocument();
    await screen.findByText(/Ready/);

    fireEvent.click(screen.getByRole('button', { name: 'Remove notes.txt' }));

    await waitFor(() => {
      expect(screen.queryByText(/used$/)).toBeNull();
    });
  });

  it('Unmount_WithUnsentFiles_ForgetsTheUsage', async () => {
    const { container, unmount } = renderComposer(
      fakeFiles({
        start: vi.fn(() => Promise.resolve(started('file-1', { usedBytes: 4.5 * GB, quotaBytes: 5 * GB }))),
      }),
    );
    choose(container);
    await screen.findByText(/Ready/);
    unmount();
    renderComposer(fakeFiles());

    expect(screen.queryByText(/used$/)).toBeNull();
  });

  it('Line_WhenPlanLimitsAreOff_StaysHidden', () => {
    flags.planLimits = false;
    noteQuotaUsage('org-1', { usedBytes: 5 * GB, quotaBytes: 5 * GB });

    renderComposer(fakeFiles());

    expect(screen.queryByText(/used$/)).toBeNull();
  });
});

describe('Retry after a failure', () => {
  const expiredOnce = () =>
    vi
      .fn<FilesApi['complete']>()
      .mockRejectedValueOnce(new ApiError(404, 'files.not_found'))
      .mockImplementation((_org, fileId) =>
        Promise.resolve({ id: fileId, status: 'ready', kind: 'document', size: 5, name: 'x' }),
      );

  it('Retry_DeletesTheOldFileAndStartsTheNewUploadOnlyAfterTheDeleteSettled', async () => {
    let settle: () => void = () => undefined;
    const remove = vi.fn(
      () =>
        new Promise<void>((resolve) => {
          settle = resolve;
        }),
    );
    const start = vi
      .fn<FilesApi['start']>()
      .mockResolvedValueOnce(started('file-1'))
      .mockResolvedValue(started('file-2'));
    const { container } = renderComposer(fakeFiles({ start, complete: expiredOnce(), remove }));
    choose(container);
    await findFirstText(/took too long/);

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));

    expect(remove).toHaveBeenCalledWith('org-1', 'file-1');
    await act(async () => {
      await Promise.resolve();
    });
    expect(start).toHaveBeenCalledTimes(1);
    await act(async () => {
      settle();
      await Promise.resolve();
    });
    await screen.findByText(/Ready/);
    expect(start).toHaveBeenCalledTimes(2);
  });

  it('Retry_ClickedRightWhenTheFailureIsOnScreen_IsNotLost', async () => {
    const start = vi
      .fn<FilesApi['start']>()
      .mockRejectedValueOnce(new ApiError(503, 'cell.unavailable'))
      .mockResolvedValue(started('file-1'));
    const { container } = renderComposer(fakeFiles({ start }));

    // The click comes from a mutation observer, in the microtask right after the commit that shows the button: the
    // effects of that commit have not run yet, and the click must still see the failed state.
    const observer = new MutationObserver(() => {
      const button = screen.queryByRole('button', { name: 'Try again' });
      if (button) {
        observer.disconnect();
        fireEvent.click(button);
      }
    });
    observer.observe(container, { childList: true, subtree: true });
    choose(container);

    await screen.findByText(/Ready/);
    expect(start).toHaveBeenCalledTimes(2);
  });

  it('Retry_WhenTheDeleteNeverSettles_StartsAfterThreeSeconds', async () => {
    const remove = vi.fn(() => new Promise<void>(() => undefined));
    const start = vi
      .fn<FilesApi['start']>()
      .mockResolvedValueOnce(started('file-1'))
      .mockResolvedValue(started('file-2'));
    const { container } = renderComposer(fakeFiles({ start, complete: expiredOnce(), remove }));
    choose(container);
    const retry = await screen.findByRole('button', { name: 'Try again' });

    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    fireEvent.click(retry);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(2999);
    });
    expect(start).toHaveBeenCalledTimes(1);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1);
    });

    expect(start).toHaveBeenCalledTimes(2);
  });

  it('Retry_WhenTheItemIsRemovedWhileWaiting_StartsNothing', async () => {
    const remove = vi.fn(() => new Promise<void>(() => undefined));
    const start = vi.fn<FilesApi['start']>().mockResolvedValue(started('file-1'));
    const { container } = renderComposer(fakeFiles({ start, complete: expiredOnce(), remove }));
    choose(container);
    await findFirstText(/took too long/);

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    fireEvent.click(screen.getByRole('button', { name: /Cancel upload of notes\.txt/ }));
    await act(async () => {
      await Promise.resolve();
    });

    expect(start).toHaveBeenCalledTimes(1);
  });

  it('Failure_Announced_NamesTheReasonAndIsClearedOnRetryToBeAnnouncedAgain', async () => {
    const refusal = new ApiError(409, 'files.quota_exceeded', undefined, undefined, {
      usedBytes: 4.9 * GB,
      quotaBytes: 5 * GB,
    });
    const { container } = renderComposer(fakeFiles({ start: vi.fn(() => Promise.reject(refusal)) }));
    const status = () =>
      screen
        .getAllByRole('status')
        .map((node) => node.textContent)
        .join('|');
    choose(container);
    await waitFor(() => {
      expect(status()).toContain(
        'notes.txt could not be uploaded. There is not enough storage space left: 4.9 GB of 5 GB is used.',
      );
    });

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));

    expect(status()).not.toContain('could not be uploaded');
    await waitFor(() => {
      expect(status()).toContain('could not be uploaded. There is not enough storage space left');
    });
  });
});
