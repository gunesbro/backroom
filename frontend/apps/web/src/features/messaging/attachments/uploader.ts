import { ApiError } from '@/shared/http';
import { uploadFailure, type UploadFailure } from './upload-errors';
import type { CompletedFile, FilesApi } from './types';

/** Loaded only when the first file is added: the calls of one upload, from the start to a file that is `ready`. */

const OCTET_STREAM = 'application/octet-stream';

/** How long after the upload the scan's answer is asked again, then every `LATER_POLL_MS`, until `GIVE_UP_MS`. */
export const POLL_STEPS_MS: readonly number[] = [1500, 3000, 5000, 8000];
export const LATER_POLL_MS = 10_000;
export const GIVE_UP_MS = 10 * 60_000;

export type UploadProgress =
  | { phase: 'uploading' }
  | { phase: 'checking' }
  | { phase: 'ready'; fileId: string; kind: string }
  | { phase: 'failed'; failure: UploadFailure };

function wait(milliseconds: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(signal.reason as Error);
      return;
    }
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort);
      resolve();
    }, milliseconds);
    function onAbort() {
      clearTimeout(timer);
      reject(signal.reason as Error);
    }
    signal.addEventListener('abort', onAbort, { once: true });
  });
}

/** The scan's answer is read by completing again: a repeat answers the stored file, and a rejected one is unknown (404). */
async function untilReady(
  api: FilesApi,
  orgId: string,
  first: CompletedFile,
  signal: AbortSignal,
): Promise<CompletedFile> {
  let file = first;
  let waited = 0;
  for (let step = 0; file.status !== 'ready'; step++) {
    const pause = POLL_STEPS_MS[step] ?? LATER_POLL_MS;
    if (waited + pause > GIVE_UP_MS) {
      throw new ApiError(0, 'files.scan_pending');
    }
    await wait(pause, signal);
    waited += pause;
    file = await api.complete(orgId, file.id, signal);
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
  try {
    report({ phase: 'uploading' });
    const declared = file.type !== '' ? file.type : OCTET_STREAM;
    const begin = (contentType: string) =>
      api.start(orgId, { conversationId, name, size: file.size, contentType }, signal);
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
    onStarted(started.fileId);
    await api.put(started, file, signal);
    report({ phase: 'checking' });
    const done = await untilReady(api, orgId, await api.complete(orgId, started.fileId, signal), signal);
    report({ phase: 'ready', fileId: done.id, kind: done.kind });
  } catch (error) {
    if (signal.aborted) return;
    report({ phase: 'failed', failure: uploadFailure(error) });
  }
}
