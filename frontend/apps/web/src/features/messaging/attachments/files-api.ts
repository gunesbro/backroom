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
    put: async (upload, blob, signal) => {
      if (!isUploadUrlAllowed(upload.uploadUrl, allowLoopbackHttp))
        throw new ApiError(0, 'client.upload_url');
      const headers = new Headers();
      for (const [name, value] of Object.entries(upload.headers)) {
        // The browser sets the length itself; anything else the signature does not cover is not sent.
        if (PUT_HEADERS.has(name.toLowerCase()) && name.toLowerCase() !== 'content-length') {
          headers.set(name, value);
        }
      }
      const response = await fetch(upload.uploadUrl, {
        method: 'PUT',
        headers,
        body: blob,
        // No cookies, no referrer and no token go to the store: the URL is the credential.
        credentials: 'omit',
        referrerPolicy: 'no-referrer',
        signal: signal ?? null,
      });
      if (!response.ok) {
        await response.body?.cancel();
        // 412: the key already has an object (a repeat of a finished upload); anything else is a failed upload.
        throw new ApiError(response.status, 'client.upload_failed');
      }
    },
    complete: (orgId, fileId, signal) =>
      requestJson(`${file(orgId, fileId)}/complete`, getAccessToken, { method: 'POST', signal }),
    download: async (orgId, fileId, signal) => {
      // The API answers 302 to a 60-second signed URL; fetch follows it and drops the token on the other origin.
      const response = await fetch(`${file(orgId, fileId)}/download`, {
        headers: { Authorization: `Bearer ${await getAccessToken()}` },
        credentials: 'omit',
        referrerPolicy: 'no-referrer',
        cache: 'no-store',
        redirect: 'follow',
        signal: signal ?? null,
      });
      if (!response.ok) {
        await response.body?.cancel();
        throw new ApiError(
          response.status,
          response.status === 404 ? 'files.not_found' : 'client.download_failed',
        );
      }
      return response.blob();
    },
    remove: (orgId, fileId) => requestJson(file(orgId, fileId), getAccessToken, { method: 'DELETE' }),
  };
}
