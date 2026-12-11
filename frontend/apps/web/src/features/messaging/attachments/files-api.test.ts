import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { createFilesApi, isUploadUrlAllowed } from './files-api';

afterEach(() => {
  vi.restoreAllMocks();
});

const org = (orgId: string) => `https://cell.example.test/api/v1/orgs/${orgId}`;
const token = () => Promise.resolve('cell-token');

describe('isUploadUrlAllowed', () => {
  it.each([
    ['https://store.example.test/bucket/key?sig=1', false, true],
    ['http://localhost:8333/bucket/key?sig=1', true, true],
    ['http://localhost:8333/bucket/key?sig=1', false, false],
    ['http://store.example.test/bucket/key', true, false],
    ['https://user:pass@store.example.test/key', false, false],
    ['javascript:alert(1)', true, false],
    ['not a url', true, false],
  ])('UploadUrl_%s_WhenLoopbackIs%s_AllowedIs%s', (url, loopback, expected) => {
    expect(isUploadUrlAllowed(url, loopback)).toBe(expected);
  });
});

describe('createFilesApi put', () => {
  const upload = {
    fileId: 'f1',
    uploadUrl: 'https://store.example.test/bucket/org/f1?sig=secret',
    method: 'PUT',
    headers: { 'Content-Type': 'text/plain', 'If-None-Match': '*', 'Content-Length': '5', 'X-Evil': '1' },
    expiresAt: '2026-12-11T10:15:00Z',
  };

  it('Put_SendsOnlyTheSignedHeaders_WithoutCredentialsOrReferrer', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 200 }));
    const blob = new Blob(['hello']);

    await createFilesApi(org, token, false).put(upload, blob);

    const [url, init] = fetchSpy.mock.calls[0] ?? [];
    expect(url).toBe(upload.uploadUrl);
    expect(init?.method).toBe('PUT');
    expect(init?.body).toBe(blob);
    expect(init?.credentials).toBe('omit');
    expect(init?.referrerPolicy).toBe('no-referrer');
    const headers = new Headers(init?.headers);
    expect(headers.get('content-type')).toBe('text/plain');
    expect(headers.get('if-none-match')).toBe('*');
    expect(headers.has('x-evil')).toBe(false);
    expect(headers.has('content-length')).toBe(false);
    expect(headers.has('authorization')).toBe(false);
  });

  it('Put_ToAnInsecureAddress_FailsWithoutCallingTheNetwork', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch');
    const bad = { ...upload, uploadUrl: 'http://store.example.test/key' };

    await expect(createFilesApi(org, token, false).put(bad, new Blob(['x']))).rejects.toMatchObject({
      code: 'client.upload_url',
    });
    expect(fetchSpy).not.toHaveBeenCalled();
  });

  it('Put_WhenStorageRefuses_ThrowsAnApiErrorWithoutTheUrl', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('denied', { status: 403 }));

    const failure = await createFilesApi(org, token, false)
      .put(upload, new Blob(['x']))
      .catch((error: unknown) => error);

    expect(failure).toBeInstanceOf(ApiError);
    expect((failure as ApiError).message).not.toContain('secret');
  });
});

describe('createFilesApi download', () => {
  it('Download_AsksTheApiWithTheTokenAndFollowsTheRedirect', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('bytes', { status: 200 }));

    const blob = await createFilesApi(org, token, false).download('org-1', 'file-1');

    expect(await blob.text()).toBe('bytes');
    const [url, init] = fetchSpy.mock.calls[0] ?? [];
    expect(url).toBe('https://cell.example.test/api/v1/orgs/org-1/files/file-1/download');
    expect(init?.redirect).toBe('follow');
    expect(init?.cache).toBe('no-store');
    expect(init?.credentials).toBe('omit');
    expect(new Headers(init?.headers).get('authorization')).toBe('Bearer cell-token');
  });

  it.each([
    [404, 'files.not_found'],
    [409, 'client.download_failed'],
    [500, 'client.download_failed'],
  ])('Download_When%sIsAnswered_Throws%s', async (status, code) => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status }));

    await expect(createFilesApi(org, token, false).download('org-1', 'file-1')).rejects.toMatchObject({
      code,
    });
  });
});
