import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { runSignOutHooks } from '@/shared/sign-out-hooks';
import { clearThumbnailUrls, peekThumbnailUrl, REQUEST_TIMEOUT_MS, thumbnailUrl } from './thumbnail-cache';
import type { FilesApi } from './types';

type Ask = NonNullable<FilesApi['thumbnailUrl']>;

function apiOf(ask: Ask): FilesApi {
  return { thumbnailUrl: ask } as unknown as FilesApi;
}

const answer = (id: string, lifetimeMs = 60_000) => ({
  url: `https://store.example.test/t/${id}?sig=1`,
  expiresAt: new Date(Date.now() + lifetimeMs).toISOString(),
});

beforeEach(() => {
  clearThumbnailUrls();
});
afterEach(() => {
  vi.useRealTimers();
});

describe('thumbnailUrl', () => {
  it('ThumbnailUrl_WhenAskedTwice_CallsTheApiOnce', async () => {
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(id)));
    const api = apiOf(ask);

    const first = await thumbnailUrl(api, 'a', 'o', 'f1', 64);
    const second = await thumbnailUrl(api, 'a', 'o', 'f1', 64);

    expect(second).toBe(first);
    expect(ask).toHaveBeenCalledOnce();
  });

  it('ThumbnailUrl_WhenAskedAtTheSameTime_SharesOneCall', async () => {
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(id)));
    const api = apiOf(ask);

    await Promise.all([thumbnailUrl(api, 'a', 'o', 'f1', 360), thumbnailUrl(api, 'a', 'o', 'f1', 360)]);

    expect(ask).toHaveBeenCalledOnce();
  });

  it('ThumbnailUrl_AfterTheAddressExpired_AsksAgain', async () => {
    vi.useFakeTimers();
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(id)));
    const api = apiOf(ask);
    await thumbnailUrl(api, 'a', 'o', 'f1', 64);

    // The address is dropped five seconds before the server's expiry.
    vi.advanceTimersByTime(54_000);
    expect(peekThumbnailUrl('a', 'o', 'f1', 64)).toBeDefined();
    vi.advanceTimersByTime(2000);
    expect(peekThumbnailUrl('a', 'o', 'f1', 64)).toBeUndefined();
    await thumbnailUrl(api, 'a', 'o', 'f1', 64);

    expect(ask).toHaveBeenCalledTimes(2);
  });

  it('ThumbnailUrl_WhenFresh_SkipsTheHeldAddress', async () => {
    let count = 0;
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(`${id}-${String(++count)}`)));
    const api = apiOf(ask);
    await thumbnailUrl(api, 'a', 'o', 'f1', 64);

    const fresh = await thumbnailUrl(api, 'a', 'o', 'f1', 64, { fresh: true });

    expect(fresh).toContain('f1-2');
    expect(ask).toHaveBeenCalledTimes(2);
  });

  it('ThumbnailUrl_WhenThereIsNone_IsUndefinedAndNotAskedAgainForAWhile', async () => {
    vi.useFakeTimers();
    const ask = vi.fn<Ask>(() => Promise.resolve(undefined));
    const api = apiOf(ask);

    expect(await thumbnailUrl(api, 'a', 'o', 'f1', 64)).toBeUndefined();
    expect(await thumbnailUrl(api, 'a', 'o', 'f1', 64)).toBeUndefined();
    expect(ask).toHaveBeenCalledOnce();

    vi.advanceTimersByTime(31_000);
    await thumbnailUrl(api, 'a', 'o', 'f1', 64);
    expect(ask).toHaveBeenCalledTimes(2);
  });

  it('ThumbnailUrl_WhenTheApiFails_RejectsAndAsksAgainNextTime', async () => {
    const ask = vi
      .fn<Ask>()
      .mockRejectedValueOnce(new ApiError(503, 'cell.unavailable'))
      .mockResolvedValue(answer('f1'));
    const api = apiOf(ask);

    await expect(thumbnailUrl(api, 'a', 'o', 'f1', 64)).rejects.toBeInstanceOf(ApiError);
    expect(await thumbnailUrl(api, 'a', 'o', 'f1', 64)).toBeDefined();
  });

  it('ThumbnailUrl_WithManyFiles_RunsAtMostFourCallsAtOnce', async () => {
    let running = 0;
    let peak = 0;
    const releases: (() => void)[] = [];
    const ask = vi.fn<Ask>(
      (_org, id) =>
        new Promise((resolve) => {
          running += 1;
          peak = Math.max(peak, running);
          releases.push(() => {
            running -= 1;
            resolve(answer(id));
          });
        }),
    );
    const api = apiOf(ask);
    const all = Array.from({ length: 10 }, (_, index) =>
      thumbnailUrl(api, 'a', 'o', `f${String(index)}`, 64),
    );

    for (let round = 0; round < 10; round++) {
      await Promise.resolve();
      await Promise.resolve();
      releases.splice(0).forEach((release) => {
        release();
      });
    }
    await Promise.all(all);

    expect(ask).toHaveBeenCalledTimes(10);
    expect(peak).toBe(4);
  });

  it('ThumbnailUrl_HoldsAtMostTwoHundredAddresses', async () => {
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(id)));
    const api = apiOf(ask);

    for (let index = 0; index < 205; index++) await thumbnailUrl(api, 'a', 'o', `f${String(index)}`, 64);

    expect(peekThumbnailUrl('a', 'o', 'f0', 64)).toBeUndefined();
    expect(peekThumbnailUrl('a', 'o', 'f204', 64)).toBeDefined();
  });

  it('ThumbnailUrl_OnSignOut_IsForgotten', async () => {
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(id)));
    await thumbnailUrl(apiOf(ask), 'a', 'o', 'f1', 64);

    await runSignOutHooks({});

    expect(peekThumbnailUrl('a', 'o', 'f1', 64)).toBeUndefined();
  });

  it('ThumbnailUrl_KeepsOrganizationsApart', async () => {
    const ask = vi.fn<Ask>((org, id) => Promise.resolve(answer(`${org}-${id}`)));
    const api = apiOf(ask);

    await thumbnailUrl(api, 'a', 'o1', 'f1', 64);

    expect(peekThumbnailUrl('a', 'o2', 'f1', 64)).toBeUndefined();
  });

  it('ThumbnailUrl_WhenSignOutHappensDuringTheRequest_StoresNothingAfterwards', async () => {
    let release: (() => void) | undefined;
    const ask = vi.fn<Ask>(
      (_org, id) =>
        new Promise((resolve) => {
          release = () => {
            resolve(answer(id));
          };
        }),
    );
    const pending = thumbnailUrl(apiOf(ask), 'a', 'o', 'f1', 64);
    await Promise.resolve();

    clearThumbnailUrls();
    release?.();
    await pending;

    expect(peekThumbnailUrl('a', 'o', 'f1', 64)).toBeUndefined();
  });

  it('ThumbnailUrl_KeepsAccountsApart', async () => {
    const ask = vi.fn<Ask>((_org, id) => Promise.resolve(answer(id)));
    await thumbnailUrl(apiOf(ask), 'a1', 'o', 'f1', 64);

    expect(peekThumbnailUrl('a2', 'o', 'f1', 64)).toBeUndefined();
  });

  it('ThumbnailUrl_WhenARequestHangs_GivesItsPlaceToTheNextOneAfterTheTimeout', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const ask = vi.fn<Ask>((_org, id, _size, signal) =>
      id.startsWith('hang')
        ? new Promise((_resolve, reject) => {
            signal?.addEventListener('abort', () => {
              reject(new Error('aborted'));
            });
          })
        : Promise.resolve(answer(id)),
    );
    const api = apiOf(ask);
    const hanging = Array.from({ length: 4 }, (_, index) =>
      thumbnailUrl(api, 'a', 'o', `hang${String(index)}`, 64).catch(() => 'failed'),
    );
    const waiting = thumbnailUrl(api, 'a', 'o', 'ok', 64);
    await Promise.resolve();
    expect(ask).toHaveBeenCalledTimes(4);

    await vi.advanceTimersByTimeAsync(REQUEST_TIMEOUT_MS + 1);

    expect(await Promise.all(hanging)).toEqual(['failed', 'failed', 'failed', 'failed']);
    expect(await waiting).toBe(answer('ok').url);
    vi.useRealTimers();
  });

  it('ThumbnailUrl_WhenEveryoneWaitingLeavesBeforeItsTurn_NeverAsks', async () => {
    const releases: (() => void)[] = [];
    const ask = vi.fn<Ask>(
      (_org, id) =>
        new Promise((resolve) => {
          releases.push(() => {
            resolve(answer(id));
          });
        }),
    );
    const api = apiOf(ask);
    const running = Array.from({ length: 4 }, (_, index) =>
      thumbnailUrl(api, 'a', 'o', `r${String(index)}`, 64),
    );
    const controller = new AbortController();
    const queued = thumbnailUrl(api, 'a', 'o', 'queued', 64, { signal: controller.signal });
    controller.abort();
    await expect(queued).rejects.toBeDefined();
    for (const release of releases.splice(0)) release();
    await Promise.all(running);

    expect(ask).toHaveBeenCalledTimes(4);
  });
});
