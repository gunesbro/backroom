import type { QueryClient } from '@tanstack/react-query';
import { forgetVotes, pollKey, type PollCache } from './poll-queries';

// The client rule of `PollChanged` (docs/contracts/phase-2.md, "Fan-out of PollChanged"): a poll on screen is read
// again, debounced with jitter, and only when the event's number is newer than the poll held; a poll that is not on
// screen is marked stale and read when it comes into view. Nothing polls.

/** The least and the extra wait before a poll on screen is read again (about 0.5 to 1.5 s). */
export const REFETCH_MIN_MS = 500;
export const REFETCH_JITTER_MS = 1000;

const id = (orgId: string, messageId: string) => `${orgId}\u0000${messageId}`;

/** How many rows show each poll now (a poll can be on screen in the list and a panel at once). */
const onScreen = new Map<string, number>();
const timers = new Map<string, ReturnType<typeof setTimeout>>();
/** The newest number heard for a poll whose read is waiting. */
const wanted = new Map<string, number>();

export function setPollOnScreen(orgId: string, messageId: string, shown: boolean): void {
  const key = id(orgId, messageId);
  const count = (onScreen.get(key) ?? 0) + (shown ? 1 : -1);
  if (count > 0) onScreen.set(key, count);
  else onScreen.delete(key);
}

export const isPollOnScreen = (orgId: string, messageId: string): boolean =>
  onScreen.has(id(orgId, messageId));

/** Drops what waits (sign-out, leaving the organization). */
export function clearPollReads(): void {
  for (const timer of timers.values()) clearTimeout(timer);
  timers.clear();
  wanted.clear();
  forgetVotes();
}

/**
 * The poll changed to `versionSeq` (a live event, or a message page that carries it). Does nothing when the poll is
 * not held or the number is not newer.
 */
export function notePollVersion(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  versionSeq: number,
  random: () => number = Math.random,
): void {
  const queryKey = pollKey(orgId, conversationId, messageId);
  const held = queryClient.getQueryData<PollCache>(queryKey);
  // Not loaded: it is read when its row comes into view.
  if (!held || held.versionSeq >= versionSeq) return;
  const key = id(orgId, messageId);
  if (!isPollOnScreen(orgId, messageId)) {
    void queryClient.invalidateQueries({ queryKey, exact: true, refetchType: 'none' });
    return;
  }

  wanted.set(key, Math.max(wanted.get(key) ?? 0, versionSeq));
  // One read per window; the newest number heard decides if it is still needed.
  if (timers.has(key)) return;
  timers.set(
    key,
    setTimeout(
      () => {
        timers.delete(key);
        const target = wanted.get(key) ?? 0;
        wanted.delete(key);
        const now = queryClient.getQueryData<PollCache>(queryKey);
        if (!now || now.versionSeq >= target) return;
        void queryClient.invalidateQueries({
          queryKey,
          exact: true,
          refetchType: isPollOnScreen(orgId, messageId) ? 'active' : 'none',
        });
      },
      REFETCH_MIN_MS + Math.floor(random() * REFETCH_JITTER_MS),
    ),
  );
}
