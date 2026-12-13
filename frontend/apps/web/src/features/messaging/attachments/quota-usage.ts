import { useSyncExternalStore } from 'react';
import type { Locale } from '@backroom/i18n';
import { onSignOut } from '@/shared/sign-out-hooks';
import { sizeParts, sizePartsDown } from './format';

/** What counts toward the organization's file quota (`usedBytes` includes the bytes of uploads not yet completed). */
export type QuotaUsage = { usedBytes: number; quotaBytes: number };

/** From this share of the quota on, the composer says how much is used. */
const SHOW_FROM = 0.8;
/** Organizations a person works in at the same time are few; the map never grows past this. */
const MAX_ORGANIZATIONS = 20;

// The last usage the server told, per organization, in memory only: never stored, gone on sign-out and on reload.
const known = new Map<string, QuotaUsage>();
const listeners = new Set<() => void>();
// The order of the requests: a start takes a ticket before it is sent, and an answer is accepted unless a start sent
// later was already noted.
const tickets = new Map<string, number>();
let lastTicket = 0;

/** Takes the next place in the order of requests (call it before sending a start). */
export function nextTicket(): number {
  lastTicket += 1;
  return lastTicket;
}

/**
 * Files of the organization were deleted, so the remembered usage is stale: the line goes away until the next start
 * answer brings true numbers. The order of requests is kept, so an answer already on its way is still accepted. (The
 * order in which starts were sent is not the order in which the server committed them; the next start corrects any
 * difference.)
 */
export function forgetOrganizationUsage(orgId: string): void {
  if (known.delete(orgId)) changed();
}

// Registered only while something is remembered, so a sign-out with nothing to forget stays synchronous.
let stopSignOutHook: (() => void) | undefined;

function changed() {
  for (const listener of listeners) listener();
}

/** Remembers the usage an upload start (or a refusal) reported; `undefined` means the organization has no quota. */
export function noteQuotaUsage(orgId: string, usage: QuotaUsage | undefined, ticket = nextTicket()): void {
  // An answer to a start older than the last one noted describes an older state: it is ignored.
  if (ticket < (tickets.get(orgId) ?? 0)) return;
  tickets.set(orgId, ticket);
  if (!usage) {
    if (known.delete(orgId)) changed();
    return;
  }
  const before = known.get(orgId);
  if (before?.usedBytes === usage.usedBytes && before.quotaBytes === usage.quotaBytes) return;
  known.delete(orgId);
  known.set(orgId, usage);
  stopSignOutHook ??= onSignOut(forgetQuotaUsage);
  // Oldest first: a Map keeps insertion order.
  for (const key of known.keys()) {
    if (known.size <= MAX_ORGANIZATIONS) break;
    known.delete(key);
  }
  changed();
}

/** A usage read from a server answer, or `undefined` when it is not two sensible numbers. */
export function parseQuotaUsage(value: unknown): QuotaUsage | undefined {
  if (typeof value !== 'object' || value === null) return undefined;
  const { usedBytes, quotaBytes } = value as Record<string, unknown>;
  if (
    typeof usedBytes === 'number' &&
    typeof quotaBytes === 'number' &&
    Number.isFinite(usedBytes) &&
    Number.isFinite(quotaBytes) &&
    usedBytes >= 0 &&
    quotaBytes > 0
  ) {
    return { usedBytes, quotaBytes };
  }
  return undefined;
}

/** Forgets everything (sign-out, tests). */
export function forgetQuotaUsage(): void {
  known.clear();
  tickets.clear();
  stopSignOutHook?.();
  stopSignOutHook = undefined;
  changed();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** The usage to show for the organization: only at 80 % or more of the quota, otherwise `undefined`. */
export function useQuotaUsageToShow(orgId: string): QuotaUsage | undefined {
  const usage = useSyncExternalStore(
    subscribe,
    () => known.get(orgId),
    () => undefined,
  );
  return usage && usage.usedBytes >= usage.quotaBytes * SHOW_FROM ? usage : undefined;
}

/**
 * The numbers of the usage line, in the locale. Every unit is read as a word that ends in the back vowel a (gigabayt,
 * megabayt, kilobayt, bayt), so the Turkish suffixes are always "ın" and "ı" ("5 GB'ın", "4,3 GB'ı"), whatever the digits.
 */
export function usageParts(
  usage: QuotaUsage,
  locale: Locale,
): { used: string; quota: string; quotaSuffix: string; usedSuffix: string } {
  const used = sizePartsDown(usage.usedBytes, locale);
  const quota = sizeParts(usage.quotaBytes, locale);
  const text = (part: { key: string; value: string }) =>
    `${part.value} ${part.key === 'sizeBytes' ? 'B' : part.key === 'sizeKb' ? 'KB' : part.key === 'sizeMb' ? 'MB' : 'GB'}`;
  return {
    used: text(used),
    quota: text(quota),
    quotaSuffix: locale === 'tr' ? 'ın' : '',
    usedSuffix: locale === 'tr' ? 'ı' : '',
  };
}
