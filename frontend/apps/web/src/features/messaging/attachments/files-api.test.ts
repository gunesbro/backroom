import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { createFilesApi, isUploadUrlAllowed } from './files-api';
import { uploadFailure } from './upload-errors';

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

/** An XMLHttpRequest that records what was sent and lets the test finish it. */
class FakeXhr {
  static last: FakeXhr | undefined;
  method = '';
  url = '';
  headers = new Map<string, string>();
  withCredentials = true;
  body: unknown;
  aborted = false;
  status = 0;
  upload: {
    onprogress: ((event: { lengthComputable: boolean; loaded: number; total: number }) => void) | null;
  } = {
    onprogress: null,
  };
  onload: (() => void) | null = null;
  onerror: (() => void) | null = null;
  onabort: (() => void) | null = null;
  constructor() {
    FakeXhr.last = this;
  }
  open(method: string, url: string) {
    this.method = method;
    this.url = url;
  }
  setRequestHeader(name: string, value: string) {
    this.headers.set(name.toLowerCase(), value);
  }
  send(body: unknown) {
    this.body = body;
  }
  abort() {
    this.aborted = true;
    this.onabort?.();
  }
}

describe('createFilesApi start', () => {
  it('Start_WhenTheServerAnswers409WithTheUsage_FailsWithTheUsageForTheTray', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(
          new Response(
            JSON.stringify({
              type: 'about:blank',
              title: 'Quota',
              status: 409,
              code: 'files.quota_exceeded',
              usedBytes: 5_000_000_000,
              quotaBytes: 5_368_709_120,
            }),
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          ),
        ),
      ),
    );

    const error = await createFilesApi(org, token, false)
      .start('org-1', { conversationId: 'c', name: 'a.txt', size: 5, contentType: 'text/plain' })
      .catch((caught: unknown) => caught);

    expect(uploadFailure(error)).toEqual({
      key: 'quotaExceededUsage',
      usage: { usedBytes: 5_000_000_000, quotaBytes: 5_368_709_120 },
      final: false,
    });
    vi.unstubAllGlobals();
  });
});

describe('createFilesApi put', () => {
  const upload = {
    fileId: 'f1',
    uploadUrl: 'https://store.example.test/bucket/org/f1?sig=secret',
    method: 'PUT',
    headers: {
      'Content-Type': 'text/plain',
      'If-None-Match': '*',
      'Content-Length': '5',
      'Content-Disposition': "attachment; filename*=UTF-8''g%C3%BCnl%C3%BCk-%C5%9Frapor.pdf",
    },
    expiresAt: '2026-12-11T10:15:00Z',
  };

  beforeEach(() => {
    FakeXhr.last = undefined;
    vi.stubGlobal('XMLHttpRequest', FakeXhr);
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });
  const sent = () => {
    const request = FakeXhr.last;
    if (!request) throw new Error('No request was made.');
    return request;
  };

  it('Put_SendsEveryReturnedHeaderUnchangedExceptTheLength_WithoutCredentials', async () => {
    const blob = new Blob(['hello']);
    const done = createFilesApi(org, token, false).put(upload, blob);

    const request = sent();
    request.status = 200;
    request.onload?.();
    await done;

    expect(request.method).toBe('PUT');
    expect(request.url).toBe(upload.uploadUrl);
    expect(request.body).toBe(blob);
    expect(request.withCredentials).toBe(false);
    expect(request.headers.get('content-type')).toBe('text/plain');
    expect(request.headers.get('if-none-match')).toBe('*');
    expect(request.headers.get('content-disposition')).toBe(
      "attachment; filename*=UTF-8''g%C3%BCnl%C3%BCk-%C5%9Frapor.pdf",
    );
    expect(request.headers.has('content-length')).toBe(false);
    expect(request.headers.has('authorization')).toBe(false);
  });

  it('Put_ReportsTheShareSentSoFar', async () => {
    const progress = vi.fn();
    const done = createFilesApi(org, token, false).put(upload, new Blob(['hello']), undefined, progress);

    const request = sent();
    request.upload.onprogress?.({ lengthComputable: true, loaded: 25, total: 100 });
    request.upload.onprogress?.({ lengthComputable: false, loaded: 50, total: 0 });
    request.status = 200;
    request.onload?.();
    await done;

    expect(progress.mock.calls).toEqual([[0.25]]);
  });

  it('Put_WhenCancelled_AbortsTheRequestAndRejects', async () => {
    const controller = new AbortController();
    const done = createFilesApi(org, token, false).put(upload, new Blob(['x']), controller.signal);
    const assertion = expect(done).rejects.toBeDefined();

    controller.abort();
    await assertion;

    expect(sent().aborted).toBe(true);
  });

  it('Put_ToAnInsecureAddress_FailsWithoutAnyRequest', async () => {
    const bad = { ...upload, uploadUrl: 'http://store.example.test/key' };

    await expect(createFilesApi(org, token, false).put(bad, new Blob(['x']))).rejects.toMatchObject({
      code: 'client.upload_url',
    });
    expect(FakeXhr.last).toBeUndefined();
  });

  it('Put_WhenStorageRefuses_ThrowsAnApiErrorWithoutTheUrl', async () => {
    const done = createFilesApi(org, token, false).put(upload, new Blob(['x']));
    const request = sent();
    request.status = 403;
    request.onload?.();

    const failure = await done.catch((error: unknown) => error);

    expect(failure).toBeInstanceOf(ApiError);
    expect((failure as ApiError).message).not.toContain('secret');
  });

  it('Put_WhenTheNetworkFails_ThrowsAnApiError', async () => {
    const done = createFilesApi(org, token, false).put(upload, new Blob(['x']));
    sent().onerror?.();

    await expect(done).rejects.toMatchObject({ code: 'client.upload_failed' });
  });
});

describe('createFilesApi downloadUrl', () => {
  it('DownloadUrl_AsksTheApiForJsonWithTheToken', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(
        JSON.stringify({ url: 'https://store.example.test/b/k?sig=1', expiresAt: '2026-12-11T10:01:00Z' }),
        {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        },
      ),
    );

    const answer = await createFilesApi(org, token, false).downloadUrl('org-1', 'file-1');

    expect(answer).toEqual({
      url: 'https://store.example.test/b/k?sig=1',
      expiresAt: '2026-12-11T10:01:00Z',
    });
    const [url, init] = fetchSpy.mock.calls[0] ?? [];
    expect(url).toBe('https://cell.example.test/api/v1/orgs/org-1/files/file-1/download');
    expect(init?.method).toBe('GET');
    const headers = new Headers(init?.headers);
    expect(headers.get('accept')).toBe('application/json');
    expect(headers.get('authorization')).toBe('Bearer cell-token');
  });

  it.each(['http://store.example.test/b/k', 'javascript:alert(1)', 'not a url', undefined])(
    'DownloadUrl_WhenTheAnswerIs%s_IsRefusedAndNeverHandedOn',
    async (bad) => {
      vi.spyOn(globalThis, 'fetch').mockResolvedValue(
        new Response(JSON.stringify({ url: bad }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );

      await expect(createFilesApi(org, token, false).downloadUrl('org-1', 'file-1')).rejects.toMatchObject({
        code: 'client.download_failed',
      });
    },
  );

  it('DownloadUrl_WhenTheFileIsGone_ThrowsNotFound', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(JSON.stringify({ code: 'files.not_found', title: 'x', status: 404 }), {
        status: 404,
        headers: { 'Content-Type': 'application/problem+json' },
      }),
    );

    await expect(createFilesApi(org, token, false).downloadUrl('org-1', 'file-1')).rejects.toBeInstanceOf(
      ApiError,
    );
  });
});
