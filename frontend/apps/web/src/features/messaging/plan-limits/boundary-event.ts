import type { QueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import { conversationsKey } from '../queries';
import { savedScopeKey } from '../saved/saved-cache';
import { threadsScopeKey } from '../threads-list';
import { allDmsScopeKey } from '../all-dms/list';
import type { MessageSync } from '../sync/use-sync';
import { planLimitsKey } from './use-plan-limits';

// The client rule of `HistoryBoundaryChanged` (docs/contracts/phase-2.md, flow 12, "Plan change"): the event is only a
// signal. The client reruns its sync after a random delay of 0 to 30 seconds, so an organization's clients do not all
// ask at once; the sync returns the new boundary of each conversation, which drops what is hidden now and reads history
// again where the boundary moved back. Several events within the delay make one run.

/** The longest wait before the sync that follows the event. */
export const MAX_BOUNDARY_DELAY_MS = 30_000;

const timers = new Map<string, ReturnType<typeof setTimeout>>();

/** Drops the waiting runs (leaving the organization, sign-out). */
export function clearBoundaryTimers(): void {
  for (const timer of timers.values()) clearTimeout(timer);
  timers.clear();
}

export function scheduleBoundarySync(
  queryClient: QueryClient,
  orgId: string,
  sync: Pick<MessageSync, 'run'>,
  random: () => number = Math.random,
): void {
  if (!config.planLimitsEnabled || timers.has(orgId)) return;
  const delay = Math.floor(random() * MAX_BOUNDARY_DELAY_MS);
  timers.set(
    orgId,
    setTimeout(() => {
      timers.delete(orgId);
      void run(queryClient, orgId, sync);
    }, delay),
  );
}

async function run(queryClient: QueryClient, orgId: string, sync: Pick<MessageSync, 'run'>): Promise<void> {
  // The day count shown in the notice may have changed.
  void queryClient.invalidateQueries({ queryKey: planLimitsKey(orgId) });
  // What the boundary may have newly hidden is read again wherever it is held in memory: pins, saved items and reminders,
  // followed threads (their roots). The bell is not in the web app yet.
  void queryClient.invalidateQueries({ queryKey: savedScopeKey(orgId) });
  void queryClient.invalidateQueries({ queryKey: threadsScopeKey(orgId) });
  void queryClient.invalidateQueries({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: (query) => query.queryKey[4] === 'pins',
  });
  if (config.syncEnabled) {
    // The sync carries each conversation's boundary and applies it (screen and device cache).
    await sync.run('manual');
    return;
  }

  // Without the local cache nothing holds history across a start: the lists and the loaded history are read again.
  void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
  void queryClient.invalidateQueries({ queryKey: [...allDmsScopeKey(orgId)] });
  queryClient.removeQueries({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: (query) => query.queryKey[4] === 'messages' && query.getObserversCount() === 0,
  });
  await queryClient.invalidateQueries({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: (query) => query.queryKey[4] === 'messages',
  });
}
