import { ApiError } from '@/shared/http';
import { uploadFailure, type UploadFailure } from './upload-errors';
import { onFileOutcome, type FileOutcome } from './file-events';
import { nextTicket, noteQuotaUsage, parseQuotaUsage, forgetOrganizationUsage } from './quota-usage';
import type { CompletedFile, FilesApi } from './types';

/** Loaded only when the first file is added: the calls of one upload, from the start to a file that is `ready`. */

const OCTET_STREAM = 'application/octet-stream';

/** The scan's outcome comes as a live event; this slow poll only covers a missed one: after 30 s, then every 30 s. */
export const POLL_MS = 30_000;
export const GIVE_UP_MS = 10 * 60_000;

export type UploadProgress =
  | { phase: 'uploading'; progress?: number }
  | { phase: 'checking' }
  | { phase: 'ready'; fileId: string; kind: string }
  | { phase: 'failed'; failure: UploadFailure };

/** Waits `milliseconds`; `cancel` ends the wait early without rejecting, an abort of `signal` rejects. */
function pause(milliseconds: number, signal: AbortSignal): { done: Promise<'tick'>; cancel: () => void } {
  let cancel: () => void = () => undefined;
  const done = new Promise<'tick'>((resolve, reject) => {
    if (signal.aborted) {
      reject(signal.reason as Error);
      return;
    }
    const timer = setTimeout(() => {
      cleanup();
      resolve('tick');
    }, milliseconds);
    const onAbort = () => {
      cleanup();
      reject(signal.reason as Error);
    };
    function cleanup() {
      clearTimeout(timer);
      signal.removeEventListener('abort', onAbort);
    }
    signal.addEventListener('abort', onAbort, { once: true });
    cancel = cleanup;
  });
  return { done, cancel };
}

/**
 * Waits for the scan: the live event of the file ends it at once; meanwhile the answer is also read by completing
 * again (a repeat answers the stored file, and a rejected one is unknown, 404), slowly.
 */
async function untilReady(
  api: FilesApi,
  orgId: string,
  first: CompletedFile,
  outcome: Promise<FileOutcome>,
  signal: AbortSignal,
): Promise<CompletedFile> {
  let file = first;
  for (let waited = 0; file.status !== 'ready'; waited += POLL_MS) {
    if (waited + POLL_MS > GIVE_UP_MS) throw new ApiError(0, 'files.scan_pending');
    const wait = pause(POLL_MS, signal);
    const result = await Promise.race([outcome, wait.done]);
    wait.cancel();
    if (result === 'rejected') throw new ApiError(404, 'files.not_found');
    file = result === 'ready' ? { ...file, status: 'ready' } : await api.complete(orgId, file.id, signal);
  }
  return file;
}

/**
 * Uploads one file. `report` is told each phase; the promise settles when the file is ready, failed or cancelled (a
 * cancel through `signal` rejects and reports nothing more). `fileId` is reported as soon as the server knows the file,
 * so a cancelled upload can still be deleted.
 */
export async function uploadFile({
  api,
  orgId,
  conversationId,
  file,
  name,
  signal,
  report,
  onStarted,
}: {
  api: FilesApi;
  orgId: string;
  conversationId: string;
  file: File;
  name: string;
  signal: AbortSignal;
  report: (progress: UploadProgress) => void;
  onStarted: (fileId: string) => void;
}): Promise<void> {
  let stopListening: () => void = () => undefined;
  const ticket = nextTicket();
  try {
    report({ phase: 'uploading' });
    const declared = file.type !== '' ? file.type : OCTET_STREAM;
    const begin = (contentType: string) =>
      // Without the signal: a cancel must not hide the answer, or the file the server made would be nobody's.
      api.start(orgId, { conversationId, name, size: file.size, contentType });
    let started;
    try {
      started = await begin(declared);
    } catch (error) {
      // The browser's type is not on the server's list: it is an unknown file, which the server sniffs itself.
      if (error instanceof ApiError && error.code === 'files.type_not_allowed' && declared !== OCTET_STREAM) {
        started = await begin(OCTET_STREAM);
      } else {
        throw error;
      }
    }
    if (signal.aborted) {
      // Cancelled while the start was on its way: the file exists now and nothing will use it.
      void api
        .remove(orgId, started.fileId)
        .then(() => {
          forgetOrganizationUsage(orgId);
        })
        .catch(() => undefined);
      return;
    }
    noteQuotaUsage(orgId, parseQuotaUsage(started.usage), ticket);
    onStarted(started.fileId);
    // Listen from here on, so an outcome that comes before the first wait is not missed.
    let heard: (value: FileOutcome) => void = () => undefined;
    const outcome = new Promise<FileOutcome>((resolve) => {
      heard = resolve;
    });
    stopListening = onFileOutcome(started.fileId, heard);
    await api.put(started, file, signal, (progress) => {
      report({ phase: 'uploading', progress });
    });
    report({ phase: 'checking' });
    let first;
    try {
      first = await api.complete(orgId, started.fileId, signal);
    } catch (error) {
      // Unknown right after the bytes went out: a pending upload that waited too long (a sleeping laptop) has expired.
      // A file the scan blocked is only unknown later, while waiting. Trying again starts a new upload.
      if (error instanceof ApiError && error.code === 'files.not_found') {
        report({ phase: 'failed', failure: { key: 'expired', final: false } });
        return;
      }
      throw error;
    }
    const done = await untilReady(api, orgId, first, outcome, signal);
    report({ phase: 'ready', fileId: done.id, kind: done.kind });
  } catch (error) {
    if (signal.aborted) return;
    // A full quota tells the usage: the line of the composer follows it.
    if (error instanceof ApiError && error.code === 'files.quota_exceeded') {
      noteQuotaUsage(orgId, parseQuotaUsage(error.extensions), ticket);
    }
    report({ phase: 'failed', failure: uploadFailure(error) });
  } finally {
    stopListening();
  }
}
