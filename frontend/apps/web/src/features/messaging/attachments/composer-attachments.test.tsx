import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from '../composer';
import type { FilesApi, StartedUpload } from './types';
import { MAX_FILE_BYTES } from './format';
import { noteFileOutcome } from './file-events';

function required<T>(value: T | null | undefined): T {
  if (value === null || value === undefined) throw new Error('Expected a value.');
  return value;
}

/** A failure is shown in the row and told again in the polite status, so its text is found more than once. */
const findFirstText = async (text: string | RegExp) => required((await screen.findAllByText(text))[0]);

const started = (fileId: string): StartedUpload => ({
  fileId,
  uploadUrl: 'https://store.example.test/bucket/key?sig=1',
  method: 'PUT',
  headers: { 'Content-Type': 'text/plain' },
  expiresAt: '2026-12-11T10:15:00Z',
});

function fakeFiles(overrides: Partial<FilesApi> = {}) {
  let next = 0;
  const api = {
    start: vi.fn(() => Promise.resolve(started(`file-${String(++next)}`))),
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

const textFile = (name = 'notes.txt', size = 5, type = 'text/plain') => {
  const file = new File(['x'.repeat(Math.min(size, 16))], name, { type });
  if (size > 16) Object.defineProperty(file, 'size', { value: size });
  return file;
};

function renderComposer(
  api: FilesApi,
  extra: Partial<React.ComponentProps<typeof Composer>> = {},
  locale: 'en' | 'tr' = 'en',
) {
  const onSend = vi.fn();
  const view = render(
    <LocaleProvider locale={locale}>
      <Composer
        channelName="general"
        onSend={onSend}
        attachments={{ api, orgId: 'org-1', conversationId: 'c-1' }}
        {...extra}
      />
    </LocaleProvider>,
  );
  return { onSend, ...view };
}

const attachButton = (name = 'Attach file') => screen.getByRole('button', { name });
const sendButton = () => screen.getByRole('button', { name: 'Send' });
const fileInput = (container: HTMLElement) =>
  required(container.querySelector<HTMLInputElement>('input[type="file"]'));
const choose = (container: HTMLElement, ...files: File[]) => {
  fireEvent.change(fileInput(container), { target: { files } });
};

beforeEach(() => {
  // Real timers; the scan poll tests switch to fake ones themselves.
});
afterEach(() => {
  vi.useRealTimers();
  cleanup();
});

describe('Composer attachments', () => {
  it('Attach_WhenAttachmentsAreOff_IsAPassiveButton', () => {
    render(
      <LocaleProvider locale="en">
        <Composer channelName="general" onSend={vi.fn()} />
      </LocaleProvider>,
    );

    expect(attachButton()).toHaveAttribute('aria-disabled', 'true');
  });

  it('Attach_WhenOn_IsARealButtonThatOpensTheFilePicker', () => {
    const { container } = renderComposer(fakeFiles());
    const click = vi.spyOn(fileInput(container), 'click').mockImplementation(() => undefined);

    fireEvent.click(attachButton());

    expect(click).toHaveBeenCalledOnce();
    expect(attachButton()).not.toHaveAttribute('aria-disabled');
    expect(attachButton()).toHaveAttribute('title', 'Attach file · Up to 100 MB per file');
  });

  it('Upload_OfAFile_StartsPutsCompletesAndThenSendsTheFileWithTheMessage', async () => {
    const api = fakeFiles();
    const { container, onSend } = renderComposer(api);

    choose(container, textFile('notes.txt', 5));

    expect(await screen.findByText('notes.txt')).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByText(/Ready/)).toBeInTheDocument();
    });
    expect(api.start).toHaveBeenCalledWith('org-1', {
      conversationId: 'c-1',
      name: 'notes.txt',
      size: 5,
      contentType: 'text/plain',
    });
    expect(api.put).toHaveBeenCalledOnce();
    expect(api.complete).toHaveBeenCalledWith('org-1', 'file-1', expect.any(AbortSignal));

    // Files alone are a message.
    fireEvent.click(sendButton());
    expect(onSend).toHaveBeenCalledExactlyOnceWith('', undefined, [
      { fileId: 'file-1', name: 'notes.txt', size: 5, kind: 'document', hasThumbnail: false },
    ]);
    // The tray is empty after the send.
    expect(screen.queryByText('notes.txt')).not.toBeInTheDocument();
  });

  it('Send_WhileAFileIsStillUploading_IsDisabledWithAProgressBar', async () => {
    let finish: () => void = () => undefined;
    const api = fakeFiles({ put: vi.fn(() => new Promise<void>((resolve) => (finish = resolve))) });
    const { container } = renderComposer(api);

    choose(container, textFile());
    const bar = await screen.findByRole('progressbar');
    expect(bar).toHaveAccessibleName('notes.txt');
    expect(bar).not.toHaveAttribute('value');
    expect(sendButton()).toBeDisabled();
    expect(screen.getByText(/Uploading…/)).toBeInTheDocument();

    finish();
    await waitFor(() => {
      expect(sendButton()).toBeEnabled();
    });
  });

  it('Upload_WhileBytesGoOut_ShowsThePercentOnTheProgressBar', async () => {
    let finish: () => void = () => undefined;
    const api = fakeFiles({
      put: vi.fn(
        (
          _upload: StartedUpload,
          _blob: Blob,
          _signal?: AbortSignal,
          onProgress?: (fraction: number) => void,
        ) => {
          onProgress?.(0.4);
          return new Promise<void>((resolve) => (finish = resolve));
        },
      ),
    });
    const { container } = renderComposer(api);

    choose(container, textFile());

    const bar = await screen.findByRole('progressbar');
    await waitFor(() => {
      expect(bar).toHaveAttribute('value', '40');
    });
    expect(bar).toHaveAttribute('max', '100');
    finish();
  });

  it('Upload_WhenTheBrowserTypeIsNotAllowed_IsStartedAgainAsOctetStream', async () => {
    const api = fakeFiles({
      start: vi
        .fn<FilesApi['start']>()
        .mockRejectedValueOnce(new ApiError(400, 'files.type_not_allowed'))
        .mockResolvedValue(started('file-9')),
    });
    const { container } = renderComposer(api);

    choose(container, textFile('thing.xyz', 5, 'application/x-weird'));

    await waitFor(() => {
      expect(screen.getByText(/Ready/)).toBeInTheDocument();
    });
    expect(api.start).toHaveBeenLastCalledWith(
      'org-1',
      expect.objectContaining({ contentType: 'application/octet-stream' }),
    );
  });

  const scanning = { id: 'file-1', status: 'scanning' as const, kind: 'document', size: 5, name: 'n' };

  it('Upload_WhileTheScanRuns_ShowsCheckingUntilTheReadyEventArrives', async () => {
    const complete = vi.fn<FilesApi['complete']>().mockResolvedValue(scanning);
    const { container } = renderComposer(fakeFiles({ complete }));

    choose(container, textFile());

    expect(await screen.findByText(/Checking…/)).toBeInTheDocument();
    expect(sendButton()).toBeDisabled();
    act(() => {
      noteFileOutcome('file-1', 'ready');
    });
    await waitFor(() => {
      expect(screen.getByText(/Ready/)).toBeInTheDocument();
    });
    expect(complete).toHaveBeenCalledOnce();
    expect(sendButton()).toBeEnabled();
  });

  it('Upload_WhenTheEventIsMissed_AsksAgainAfter30SecondsAndThenEvery30', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const complete = vi
      .fn<FilesApi['complete']>()
      .mockResolvedValueOnce(scanning)
      .mockResolvedValueOnce(scanning)
      .mockResolvedValue({ ...scanning, status: 'ready' });
    const { container } = renderComposer(fakeFiles({ complete }));

    choose(container, textFile());
    expect(await screen.findByText(/Checking…/)).toBeInTheDocument();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(29_000);
    });
    expect(complete).toHaveBeenCalledTimes(1);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1500);
    });
    expect(complete).toHaveBeenCalledTimes(2);
    expect(screen.getByText(/Checking…/)).toBeInTheDocument();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(30_000);
    });
    expect(complete).toHaveBeenCalledTimes(3);
    expect(screen.getByText(/Ready/)).toBeInTheDocument();
  });

  it('Upload_WhenTheScanNeverAnswers_GivesUpAfterTenMinutesWithARetry', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const complete = vi.fn<FilesApi['complete']>().mockResolvedValue(scanning);
    const { container } = renderComposer(fakeFiles({ complete }));

    choose(container, textFile());
    await screen.findByText(/Checking…/);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(10 * 60_000);
    });

    expect(await findFirstText(/security check is taking longer than usual/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument();
    // Slow: one read per 30 seconds, not one per second.
    expect(complete.mock.calls.length).toBeLessThanOrEqual(21);
  });

  it('Upload_WhenTheRejectedEventArrives_ShowsItAndKeepsSendingOff', async () => {
    const complete = vi.fn<FilesApi['complete']>().mockResolvedValue(scanning);
    const { container } = renderComposer(fakeFiles({ complete }));

    choose(container, textFile());
    await screen.findByText(/Checking…/);
    act(() => {
      noteFileOutcome('file-1', 'rejected');
    });

    expect(await findFirstText(/This file was blocked by the security check\./)).toBeInTheDocument();
    expect(sendButton()).toBeDisabled();
    // Nothing to try again: the answer would be the same.
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Remove notes.txt' }));
    expect(screen.queryByText('notes.txt')).not.toBeInTheDocument();
  });

  it('Upload_WhenAPollFindsTheFileGone_ShowsItAsBlocked', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const complete = vi
      .fn<FilesApi['complete']>()
      .mockResolvedValueOnce(scanning)
      .mockRejectedValue(new ApiError(404, 'files.not_found'));
    const { container } = renderComposer(fakeFiles({ complete }));

    choose(container, textFile());
    await screen.findByText(/Checking…/);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(30_100);
    });

    expect(await findFirstText(/This file was blocked by the security check\./)).toBeInTheDocument();
  });

  it('Upload_WhenRateLimited_SaysHowLongToWaitAndOffersToTryAgain', async () => {
    const start = vi
      .fn<FilesApi['start']>()
      .mockRejectedValueOnce(new ApiError(429, 'files.rate_limited', 30))
      .mockResolvedValue(started('file-2'));
    const api = fakeFiles({ start });
    const { container } = renderComposer(api);

    choose(container, textFile());

    expect(await findFirstText(/Too many uploads\. Try again in 30 seconds\./)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => {
      expect(screen.getByText(/Ready/)).toBeInTheDocument();
    });
    expect(start).toHaveBeenCalledTimes(2);
  });

  it.each([
    [new ApiError(413, 'files.too_large'), /notes\.txt is larger than 100 MB\./],
    [new ApiError(400, 'files.name_invalid'), /file name cannot be used/],
    [new ApiError(409, 'files.quota_exceeded'), /no storage space left/],
    [new ApiError(403, 'auth.forbidden'), /cannot upload files here/],
  ])('Upload_WhenTheServerAnswers%s_ShowsItsText', async (error, text) => {
    const { container } = renderComposer(fakeFiles({ start: vi.fn(() => Promise.reject(error)) }));

    choose(container, textFile());

    expect(await findFirstText(text)).toBeInTheDocument();
    expect(sendButton()).toBeDisabled();
  });

  it('Upload_WhenCancelled_AbortsTheRequestAndDeletesTheFile', async () => {
    let signal: AbortSignal | undefined;
    const api = fakeFiles({
      put: vi.fn((_upload: StartedUpload, _blob: Blob, abort?: AbortSignal) => {
        signal = abort;
        return new Promise<void>(() => undefined);
      }),
    });
    const { container } = renderComposer(api);

    choose(container, textFile());
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel upload of notes.txt' }));

    expect(signal?.aborted).toBe(true);
    expect(api.remove).toHaveBeenCalledWith('org-1', 'file-1');
    expect(screen.queryByText('notes.txt')).not.toBeInTheDocument();
    expect(api.complete).not.toHaveBeenCalled();
  });

  it('Cancel_WhileTheStartIsStillOnItsWay_DeletesTheFileTheServerMadeAfterwards', async () => {
    let answer: (upload: StartedUpload) => void = () => undefined;
    const api = fakeFiles({
      start: vi.fn(() => new Promise<StartedUpload>((resolve) => (answer = resolve))),
    });
    const { container } = renderComposer(api);

    choose(container, textFile());
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel upload of notes.txt' }));
    expect(api.remove).not.toHaveBeenCalled();
    await act(async () => {
      answer(started('file-late'));
      await Promise.resolve();
    });

    expect(api.remove).toHaveBeenCalledExactlyOnceWith('org-1', 'file-late');
    expect(api.put).not.toHaveBeenCalled();
    expect(screen.queryByText('notes.txt')).not.toBeInTheDocument();
  });

  it('Remove_OfAReadyFile_DeletesTheUnattachedFileAndSendsNothingForIt', async () => {
    const api = fakeFiles();
    const { container, onSend } = renderComposer(api);
    choose(container, textFile());
    await screen.findByText(/Ready/);

    fireEvent.click(screen.getByRole('button', { name: 'Remove notes.txt' }));

    expect(api.remove).toHaveBeenCalledWith('org-1', 'file-1');
    expect(sendButton()).toBeDisabled();
    expect(onSend).not.toHaveBeenCalled();
  });

  it('Add_OfAnEmptyFile_IsRefusedWithoutAnyCall', () => {
    const api = fakeFiles();
    const { container } = renderComposer(api);

    choose(container, textFile('empty.txt', 0));

    expect(screen.getAllByText('empty.txt is empty.').length).toBeGreaterThan(0);
    expect(api.start).not.toHaveBeenCalled();
  });

  it('Add_OfAFileOver100MB_IsRefusedWithoutAnyCall', () => {
    const api = fakeFiles();
    const { container } = renderComposer(api);

    choose(container, textFile('big.zip', MAX_FILE_BYTES + 1, 'application/zip'));

    expect(screen.getAllByText('big.zip is larger than 100 MB.').length).toBeGreaterThan(0);
    expect(api.start).not.toHaveBeenCalled();
  });

  it('Add_OfAFileOfExactly100MB_IsAccepted', async () => {
    const api = fakeFiles();
    const { container } = renderComposer(api);

    choose(container, textFile('max.zip', MAX_FILE_BYTES, 'application/zip'));

    await waitFor(() => {
      expect(api.start).toHaveBeenCalledOnce();
    });
  });

  it('Add_OfMoreThanTenFiles_TakesTenAndSaysSo', async () => {
    const api = fakeFiles();
    const { container } = renderComposer(api);

    choose(container, ...Array.from({ length: 12 }, (_, index) => textFile(`f${String(index)}.txt`)));

    await waitFor(() => {
      expect(api.start).toHaveBeenCalledTimes(10);
    });
    expect(screen.getAllByText('A message can carry at most 10 files.').length).toBeGreaterThan(0);
    expect(screen.getAllByRole('listitem')).toHaveLength(10);
  });

  it('Drop_OfFiles_AddsThemAndShowsTheHintWhileDragging', async () => {
    const api = fakeFiles();
    const { container } = renderComposer(api);
    const form = required(container.querySelector('form'));
    const file = textFile('dropped.txt');

    fireEvent.dragEnter(form, { dataTransfer: { types: ['Files'] } });
    expect(screen.getByText('Drop files to attach them')).toBeInTheDocument();
    fireEvent.drop(form, { dataTransfer: { types: ['Files'], files: [file] } });

    expect(screen.queryByText('Drop files to attach them')).not.toBeInTheDocument();
    expect(await screen.findByText('dropped.txt')).toBeInTheDocument();
    expect(api.start).toHaveBeenCalledOnce();
  });

  it('Drag_OfPlainText_IsLeftAlone', () => {
    const { container } = renderComposer(fakeFiles());

    fireEvent.dragEnter(required(container.querySelector('form')), {
      dataTransfer: { types: ['text/plain'] },
    });

    expect(screen.queryByText('Drop files to attach them')).not.toBeInTheDocument();
  });

  it('Paste_OfAScreenshot_AddsItAsAFile', async () => {
    const api = fakeFiles();
    renderComposer(api);
    const image = new File(['png'], 'image.png', { type: 'image/png' });

    fireEvent.paste(screen.getByRole('textbox'), { clipboardData: { types: ['Files'], files: [image] } });

    expect(await screen.findByText('image.png')).toBeInTheDocument();
    expect(api.start).toHaveBeenCalledWith(
      'org-1',
      expect.objectContaining({ name: 'image.png', contentType: 'image/png' }),
    );
  });

  it('Paste_OfTextWithAFile_StaysText', () => {
    const api = fakeFiles();
    renderComposer(api);
    const image = new File(['png'], 'image.png', { type: 'image/png' });

    fireEvent.paste(screen.getByRole('textbox'), {
      clipboardData: { types: ['text/plain', 'Files'], files: [image] },
    });

    expect(api.start).not.toHaveBeenCalled();
  });

  it('Send_WithTextAndFiles_PassesBoth', async () => {
    const { container, onSend } = renderComposer(fakeFiles());
    choose(container, textFile());
    await screen.findByText(/Ready/);

    const input = screen.getByRole('textbox');
    fireEvent.change(input, { target: { value: 'see this' } });
    fireEvent.keyDown(input, { key: 'Enter' });

    expect(onSend).toHaveBeenCalledExactlyOnceWith('see this', undefined, [
      expect.objectContaining({ fileId: 'file-1' }),
    ]);
  });

  it('Schedule_WithFilesInTheTray_IsOffWithAnExplanation', async () => {
    const schedule = { onSchedule: vi.fn(() => Promise.resolve(undefined)) };
    const { container } = renderComposer(fakeFiles(), { schedule });
    choose(container, textFile());
    await screen.findByText(/Ready/);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: 'later' } });

    expect(screen.getByText(/Scheduled messages cannot carry files yet/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Schedule/i })).toBeDisabled();
  });

  it('Unmount_WithUnsentFiles_AbortsUploadsAndDeletesTheUploadedOnes', async () => {
    const api = fakeFiles();
    const { container, unmount } = renderComposer(api);
    choose(container, textFile());
    await screen.findByText(/Ready/);

    unmount();

    expect(api.remove).toHaveBeenCalledWith('org-1', 'file-1');
  });

  it('Texts_InTurkish_AreTheDesignOnes', async () => {
    const { container } = renderComposer(fakeFiles(), {}, 'tr');

    expect(screen.getByRole('button', { name: 'Dosya ekle' })).toHaveAttribute(
      'title',
      'Dosya ekle · Dosya başına en fazla 100 MB',
    );
    choose(container, textFile('rapor.txt', 2516582));
    expect(await screen.findByText(/2,4 MB/)).toBeInTheDocument();
    await screen.findByText(/Hazır/);
    expect(screen.getByRole('button', { name: 'rapor.txt dosyasını kaldır' })).toBeInTheDocument();
  });

  it('Tray_Accessibility_HasNoViolationsAndAnnouncesPolitely', async () => {
    const { container } = renderComposer(fakeFiles());
    choose(container, textFile());
    await screen.findByText(/Ready/);

    // The change of state is told in a polite status, not an alert.
    const statuses = screen
      .getAllByRole('status')
      .filter((node) => node.textContent === 'notes.txt is ready.');
    expect(statuses).toHaveLength(1);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);
  });

  it('Tray_IsOperableByKeyboardAlone', async () => {
    const { container } = renderComposer(fakeFiles());
    choose(container, textFile());
    await screen.findByText(/Ready/);

    const remove = screen.getByRole('button', { name: 'Remove notes.txt' });
    remove.focus();
    expect(remove).toHaveFocus();
    // A native button: Enter and Space activate it with no extra handler.
    expect(remove.tagName).toBe('BUTTON');
    expect(remove).toHaveAttribute('type', 'button');
  });
});
