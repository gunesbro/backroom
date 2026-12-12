import { onSignOut } from '@/shared/sign-out-hooks';
import type { FilesApi } from './types';

export type ThumbnailSize = 64 | 360;

type Entry = { url: string; validUntil: number };

/** At most this many signed addresses are held; the oldest go first. */
const MAX_ENTRIES = 200;
/** At most this many address requests run at once; the rest wait their turn. */
const MAX_PARALLEL = 4;
/** An address is dropped this long before the server's expiry, so a picture is never started with one about to lapse. */
const SAFETY_MS = 5000;
/** How long a file without a thumbnail (a 404) is not asked for again. */
const MISSING_MS = 30_000;
/** Used when the server's expiry cannot be read (the server says 60 seconds). */
const FALLBACK_LIFETIME_MS = 30_000;
/** A request that has not answered by then gives its place to the next one. */
export const REQUEST_TIMEOUT_MS = 10_000;
/** After a temporary failure (not "no thumbnail") the address is asked for again, this long after each one. */
export const RETRY_DELAYS_MS: readonly number[] = [2000, 6000];
const MAX_MISSING = 200;

// Signed addresses are short-lived credentials, valid for the person who asked: held in memory only (never in
// IndexedDB or the query cache), never logged, kept apart by account and organization, and gone on sign-out. A request
// that was on its way at sign-out stores nothing when it ends (the generation has moved on).
const entries = new Map<string, Entry>();
const missing = new Map<string, number>();
type Flight = {
  promise: Promise<string | undefined>;
  waiters: number;
  controller: AbortController;
  started: boolean;
};
const inflight = new Map<string, Flight>();
type Waiting = { grant: () => void };
const waiting: Waiting[] = [];
let running = 0;
let generation = 0;
let stopSignOutHook: (() => void) | undefined;

const keyOf = (accountId: string, orgId: string, fileId: string, size: ThumbnailSize) =>
  `${accountId}/${orgId}/${fileId}/${String(size)}`;

/** Forgets every address and lets requests that are still on their way end without storing anything (sign-out, tests). */
export function clearThumbnailUrls(): void {
  generation += 1;
  entries.clear();
  missing.clear();
  for (const flight of inflight.values()) flight.controller.abort();
  inflight.clear();
  stopSignOutHook?.();
  stopSignOutHook = undefined;
}

/** The address held for the thumbnail if it is still good, else undefined. Asks nobody. */
export function peekThumbnailUrl(
  accountId: string,
  orgId: string,
  fileId: string,
  size: ThumbnailSize,
): string | undefined {
  const key = keyOf(accountId, orgId, fileId, size);
  const entry = entries.get(key);
  if (!entry) return undefined;
  if (Date.now() >= entry.validUntil) {
    entries.delete(key);
    return undefined;
  }
  // Used now: it moves to the newest place.
  entries.delete(key);
  entries.set(key, entry);
  return entry.url;
}

function remember(key: string, url: string, expiresAt: string): void {
  const expiry = Date.parse(expiresAt);
  const validUntil = Number.isFinite(expiry) ? expiry - SAFETY_MS : Date.now() + FALLBACK_LIFETIME_MS;
  entries.delete(key);
  entries.set(key, { url, validUntil });
  stopSignOutHook ??= onSignOut(clearThumbnailUrls);
  for (const oldest of entries.keys()) {
    if (entries.size <= MAX_ENTRIES) break;
    entries.delete(oldest);
  }
}

function noteMissing(key: string): void {
  missing.delete(key);
  missing.set(key, Date.now() + MISSING_MS);
  for (const oldest of missing.keys()) {
    if (missing.size <= MAX_MISSING) break;
    missing.delete(oldest);
  }
}

function acquire(signal: AbortSignal): Promise<void> {
  if (running < MAX_PARALLEL) {
    running += 1;
    return Promise.resolve();
  }
  return new Promise<void>((resolve, reject) => {
    const place: Waiting = {
      grant: () => {
        signal.removeEventListener('abort', leave);
        running += 1;
        resolve();
      },
    };
    const leave = () => {
      const at = waiting.indexOf(place);
      if (at >= 0) waiting.splice(at, 1);
      reject(signal.reason as Error);
    };
    waiting.push(place);
    signal.addEventListener('abort', leave, { once: true });
  });
}

function release(): void {
  running -= 1;
  waiting.shift()?.grant();
}

/** Runs `work` in one of the four places; a request that hangs gives its place up after the timeout. */
async function turn<T>(controller: AbortController, work: (signal: AbortSignal) => Promise<T>): Promise<T> {
  await acquire(controller.signal);
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      work(controller.signal),
      new Promise<never>((_, reject) => {
        timer = setTimeout(() => {
          controller.abort(new Error('The thumbnail request timed out.'));
          reject(new Error('The thumbnail request timed out.'));
        }, REQUEST_TIMEOUT_MS);
      }),
    ]);
  } finally {
    clearTimeout(timer);
    release();
  }
}

/**
 * The signed address of a thumbnail (`GET .../thumbnails/{size}`, valid 60 seconds), or undefined when the file has none.
 * Held addresses are reused until shortly before they expire; equal requests share one call, at most four run at once,
 * and a request that waits for its place is dropped when everyone who asked for it has left (`signal`). `fresh` skips
 * the held address (the picture failed to load with it). A failure other than "none" rejects.
 */
export function thumbnailUrl(
  api: FilesApi,
  accountId: string,
  orgId: string,
  fileId: string,
  size: ThumbnailSize,
  { fresh = false, signal }: { fresh?: boolean; signal?: AbortSignal } = {},
): Promise<string | undefined> {
  const key = keyOf(accountId, orgId, fileId, size);
  if (!fresh) {
    const held = peekThumbnailUrl(accountId, orgId, fileId, size);
    if (held) return Promise.resolve(held);
    const until = missing.get(key);
    if (until !== undefined && Date.now() < until) return Promise.resolve(undefined);
  }
  const ask = api.thumbnailUrl;
  if (!ask) return Promise.resolve(undefined);
  let flight = inflight.get(key);
  if (!flight) {
    const controller = new AbortController();
    const mine = generation;
    const created: Flight = {
      controller,
      waiters: 0,
      started: false,
      promise: turn(controller, (requestSignal) => {
        created.started = true;
        return ask(orgId, fileId, size, requestSignal);
      })
        .then((answer) => {
          if (mine !== generation) return undefined;
          if (answer === undefined) {
            entries.delete(key);
            noteMissing(key);
            return undefined;
          }
          missing.delete(key);
          remember(key, answer.url, answer.expiresAt);
          return answer.url;
        })
        .finally(() => {
          if (inflight.get(key) === created) inflight.delete(key);
        }),
    };
    // A request nobody waits for any more is not an error anyone reads.
    created.promise.catch(() => undefined);
    inflight.set(key, created);
    flight = created;
  }
  const shared = flight;
  shared.waiters += 1;
  return new Promise<string | undefined>((resolve, reject) => {
    const leave = () => {
      shared.waiters -= 1;
      // Nobody is left and it has not started: it gives up its place in the queue.
      if (shared.waiters === 0 && !shared.started) shared.controller.abort(signal?.reason);
      reject((signal?.reason ?? new Error('Aborted')) as Error);
    };
    if (signal?.aborted) {
      leave();
      return;
    }
    signal?.addEventListener('abort', leave, { once: true });
    shared.promise.then(
      (value) => {
        signal?.removeEventListener('abort', leave);
        resolve(value);
      },
      (error: unknown) => {
        signal?.removeEventListener('abort', leave);
        reject(error instanceof Error ? error : new Error('The thumbnail request failed.'));
      },
    );
  });
}
