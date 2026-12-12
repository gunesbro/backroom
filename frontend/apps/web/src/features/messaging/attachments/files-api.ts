import { ApiError, requestJson, type AccessTokenSource } from '@/shared/http';
import type { FilesApi, StartedUpload } from './types';

/** A presigned URL is used only on https, or on a loopback address in a build that allows it (development). */
const LOOPBACK_HOSTS = new Set(['localhost', '127.0.0.1', '[::1]']);

export function isUploadUrlAllowed(value: string, allowLoopbackHttp: boolean): boolean {
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return false;
  }
  if (url.username || url.password) return false;
  if (url.protocol === 'https:') return true;
  return url.protocol === 'http:' && allowLoopbackHttp && LOOPBACK_HOSTS.has(url.hostname);
}

/** Headers the server may ask the client to send on the PUT: the ones its signature covers, nothing else. */
const PUT_HEADERS: ReadonlySet<string> = new Set(['content-type', 'if-none-match', 'content-length']);

/**
 * The file calls of one cell. `org` builds the organization's base URL (it names an `about:blank` origin for an address a
 * token must not go to, so every request fails before a token is asked for).
 */
export function createFilesApi(
  org: (orgId: string) => string,
  getAccessToken: AccessTokenSource,
  allowLoopbackHttp: boolean,
): FilesApi {
  const file = (orgId: string, fileId: string) => `${org(orgId)}/files/${encodeURIComponent(fileId)}`;
  return {
    start: (orgId, input, signal) =>
      requestJson<StartedUpload>(`${org(orgId)}/files/uploads`, getAccessToken, {
        method: 'POST',
        body: input,
        signal,
      }),
    put: (upload, blob, signal, onProgress) => {
      if (!isUploadUrlAllowed(upload.uploadUrl, allowLoopbackHttp)) {
        return Promise.reject(new ApiError(0, 'client.upload_url'));
      }
      // XMLHttpRequest, because only it reports how much of the body has gone out (fetch cannot).
      return new Promise<void>((resolve, reject) => {
        const request = new XMLHttpRequest();
        const abort = () => {
          request.abort();
        };
        const finish = (error?: ApiError) => {
          signal?.removeEventListener('abort', abort);
          if (error) reject(error);
          else resolve();
        };
        if (signal?.aborted) {
          reject(signal.reason as Error);
          return;
        }
        request.open('PUT', upload.uploadUrl);
        for (const [name, value] of Object.entries(upload.headers)) {
          // The browser sets the length itself; anything else the signature does not cover is not sent.
          if (PUT_HEADERS.has(name.toLowerCase()) && name.toLowerCase() !== 'content-length') {
            request.setRequestHeader(name, value);
          }
        }
        // No cookies and no token go to the store: the URL is the credential.
        request.withCredentials = false;
        request.upload.onprogress = (event) => {
          if (event.lengthComputable && event.total > 0)
            onProgress?.(Math.min(1, event.loaded / event.total));
        };
        request.onload = () => {
          finish(
            request.status >= 200 && request.status < 300
              ? undefined
              : new ApiError(request.status, 'client.upload_failed'),
          );
        };
        request.onerror = () => {
          finish(new ApiError(0, 'client.upload_failed'));
        };
        request.onabort = () => {
          signal?.removeEventListener('abort', abort);
          reject(signal?.reason as Error);
        };
        signal?.addEventListener('abort', abort, { once: true });
        request.send(blob);
      });
    },
    complete: (orgId, fileId, signal) =>
      requestJson(`${file(orgId, fileId)}/complete`, getAccessToken, { method: 'POST', signal }),
    downloadUrl: async (orgId, fileId, signal) => {
      const answer = await requestJson<{ url?: unknown; expiresAt?: unknown }>(
        `${file(orgId, fileId)}/download`,
        getAccessToken,
        {
          signal,
        },
      );
      // The URL goes to the browser, so it must be one we would upload to: https, or loopback http in development.
      if (typeof answer.url !== 'string' || !isUploadUrlAllowed(answer.url, allowLoopbackHttp)) {
        throw new ApiError(0, 'client.download_failed');
      }
      return { url: answer.url, expiresAt: typeof answer.expiresAt === 'string' ? answer.expiresAt : '' };
    },
    remove: (orgId, fileId) => requestJson(file(orgId, fileId), getAccessToken, { method: 'DELETE' }),
  };
}
