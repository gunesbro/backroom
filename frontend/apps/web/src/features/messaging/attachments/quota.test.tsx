import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { runSignOutHooks } from '@/shared/sign-out-hooks';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from '../composer';
import { forgetQuotaUsage, noteQuotaUsage, usageParts } from './quota-usage';
import type { FilesApi, StartedUpload } from './types';

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return { config: { ...original.config, planLimitsEnabled: true } };
});

const GB = 1024 ** 3;
const MB = 1024 ** 2;

function required<T>(value: T | null | undefined): T {
  if (value === null || value === undefined) throw new Error('Expected a value.');
  return value;
}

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
    [900, 'B', 'i', 'in'],
    [900 * 1024, 'KB', 'ı', 'ın'],
    [90 * MB, 'MB', 'ı', 'ın'],
    [9 * GB, 'GB', 'ı', 'ın'],
  ])('UsageParts_ForTheValue%s_Is%s_WithTheSuffixOfItsLastVowel', (bytes, unit, usedSuffix, quotaSuffix) => {
    const parts = usageParts({ usedBytes: bytes, quotaBytes: bytes }, 'tr');

    expect(parts.used.endsWith(unit)).toBe(true);
    expect(parts.usedSuffix).toBe(usedSuffix);
    expect(parts.quotaSuffix).toBe(quotaSuffix);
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
      await screen.findByText(/There is not enough storage space left: 4\.9 GB of 5 GB is used\./),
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
      await screen.findByText(/Depolama alanı yetmiyor: 5 GB'ın 4,9 GB'ı kullanılıyor\./),
    ).toBeInTheDocument();
  });

  it('Upload_WhenOverQuotaWithoutNumbers_SaysThereIsNoSpaceLeft', async () => {
    const { container } = renderComposer(
      fakeFiles({ start: vi.fn(() => Promise.reject(new ApiError(409, 'files.quota_exceeded'))) }),
    );

    choose(container);

    expect(await screen.findByText(/no storage space left/)).toBeInTheDocument();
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
      await screen.findByText(/The upload took too long and was cancelled\. Try again\./),
    ).toBeInTheDocument();
    expect(screen.queryByText(/blocked by the security check/)).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));

    await screen.findByText(/Ready/);
    expect(start).toHaveBeenCalledTimes(2);
    expect(api.put).toHaveBeenCalledTimes(2);
  });
});
