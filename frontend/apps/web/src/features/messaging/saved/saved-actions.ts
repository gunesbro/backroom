import type { QueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import type { Message } from '../api';
import {
  cachedSaved,
  isMessageCached,
  patchSavedLists,
  refreshMessagesHolding,
  refreshSavedLists,
  setMessageSaved,
} from './saved-cache';
import type { SavedApi, SavedState } from './types';

/** A change the person asks for. A reminder keeps the message saved; clearing it keeps the message saved too. */
export type SavedChange =
  { kind: 'save' } | { kind: 'remind'; remindAt: string } | { kind: 'clearReminder' } | { kind: 'unsave' };

/** Why a change failed, as the texts name it. */
export type SavedFailure = 'unavailable' | 'limit' | 'invalid' | 'rateLimited' | 'gone' | 'failed';

export function failureOf(error: unknown): SavedFailure {
  if (!(error instanceof ApiError)) return 'failed';
  switch (error.code) {
    case 'messaging.saved_items_unavailable':
      return 'unavailable';
    case 'messaging.saved_limit':
      return 'limit';
    case 'messaging.saved_invalid':
      return 'invalid';
    case 'messaging.rate_limited':
      return 'rateLimited';
    case 'messaging.message_not_found':
      return 'gone';
    default:
      return error.status === 429 ? 'rateLimited' : 'failed';
  }
}

// Tickets only increase (one counter per client), and the newest ticket of each message is remembered: only the newest
// request of a message may write its answer or its rollback, so a late answer never overwrites a newer change. A message's
// entry lives while any request of it is in flight, so a ticket is never handed out twice.
type InFlight = { newest: number; pending: number };
const inFlight = new WeakMap<QueryClient, Map<string, InFlight>>();
const counters = new WeakMap<QueryClient, number>();
// The messages the person changed here a moment ago: their own SavedChanged echo needs no refetch.
const ECHO_MS = 5_000;
const echoes = new WeakMap<QueryClient, Map<string, number>>();
const MAX_ECHOES = 200;

// The lists are read again once, after the changes and events of a moment (as the followed threads are).
const REFRESH_DELAY_MS = 300;
const REFRESH_MAX_WAIT_MS = 2_000;
const MAX_PENDING_REFRESHES = 20;
const refreshes = new Map<string, { first: number; timer: ReturnType<typeof setTimeout> }>();

/** Reads the person's saved lists of the organization again, once for a burst of calls. */
export function scheduleSavedRefresh(queryClient: QueryClient, orgId: string): void {
  const now = Date.now();
  const waiting = refreshes.get(orgId);
  if (!waiting && refreshes.size >= MAX_PENDING_REFRESHES) return;
  const first = waiting?.first ?? now;
  clearTimeout(waiting?.timer);
  const wait = Math.max(0, Math.min(REFRESH_DELAY_MS, REFRESH_MAX_WAIT_MS - (now - first)));
  refreshes.set(orgId, {
    first,
    timer: setTimeout(() => {
      refreshes.delete(orgId);
      refreshSavedLists(queryClient, orgId);
    }, wait),
  });
}

function mapOf<T>(store: WeakMap<QueryClient, Map<string, T>>, queryClient: QueryClient): Map<string, T> {
  let map = store.get(queryClient);
  if (!map) {
    map = new Map();
    store.set(queryClient, map);
  }
  return map;
}

/** The message a save is about: a reference row ("also send to channel") stands for its reply. */
export function savedTargetId(message: Message): string {
  return message.broadcastOf?.messageId ?? message.id;
}

/** The state the change leads to, from the state before it. */
export function nextSaved(change: SavedChange, before: SavedState | null): SavedState | null {
  switch (change.kind) {
    case 'save':
      return before ?? {};
    case 'remind':
      return { remindAt: change.remindAt };
    case 'clearReminder':
      return {};
    case 'unsave':
      return null;
  }
}

/**
 * Shows the change at once and sends it. A refusal or a failure takes the change back (unless a newer change of the
 * same message was made meanwhile: that one decides); the answer of the server replaces the guess (same rule). The
 * lists are read again either way. Returns what went wrong, or undefined.
 */
export async function changeSaved({
  api,
  queryClient,
  orgId,
  message,
  change,
  now = Date.now,
}: {
  api: SavedApi;
  queryClient: QueryClient;
  orgId: string;
  message: Message;
  change: SavedChange;
  now?: () => number;
}): Promise<SavedFailure | undefined> {
  const id = savedTargetId(message);
  const flights = mapOf(inFlight, queryClient);
  const ticket = (counters.get(queryClient) ?? 0) + 1;
  counters.set(queryClient, ticket);
  const flight = flights.get(id) ?? { newest: ticket, pending: 0 };
  flight.newest = ticket;
  flight.pending += 1;
  flights.set(id, flight);
  const before = cachedSaved(queryClient, orgId, id) ?? message.saved ?? null;
  const guess = nextSaved(change, before);
  setMessageSaved(queryClient, orgId, id, guess);
  patchSavedLists(queryClient, orgId, id, guess);
  const newest = () => flight.newest === ticket;
  try {
    if (change.kind === 'unsave') {
      await api.unsave(orgId, id);
      if (newest()) setMessageSaved(queryClient, orgId, id, null);
    } else {
      const answer = await api.save(
        orgId,
        id,
        change.kind === 'remind' ? change.remindAt : change.kind === 'clearReminder' ? null : undefined,
      );
      const truth: SavedState = answer.remindAt === undefined ? {} : { remindAt: answer.remindAt };
      if (newest()) {
        setMessageSaved(queryClient, orgId, id, truth);
        patchSavedLists(queryClient, orgId, id, truth);
      }
    }
    return undefined;
  } catch (error) {
    if (newest()) {
      if (flight.pending > 1) {
        // Older requests of the message are still out: what 'before' was is not known, so the truth is read again.
        refreshMessagesHolding(queryClient, orgId, id);
      } else {
        setMessageSaved(queryClient, orgId, id, before);
        patchSavedLists(queryClient, orgId, id, before);
      }
    }
    return failureOf(error);
  } finally {
    const last = newest();
    flight.pending -= 1;
    if (flight.pending === 0) flights.delete(id);
    if (last) {
      const recent = mapOf(echoes, queryClient);
      if (recent.size >= MAX_ECHOES) recent.clear();
      recent.set(id, now() + ECHO_MS);
      scheduleSavedRefresh(queryClient, orgId);
    }
  }
}

/**
 * A live `SavedChanged` (the person's own account group, so another device or tab changed something): the lists are read
 * again, and so are the loaded messages that hold the message, which carry the new state. The echo of this client's own
 * change, or of a change still in flight, needs neither.
 */
export function applySavedChanged(
  queryClient: QueryClient,
  event: { orgId: string; messageId: string },
  now: () => number = Date.now,
): void {
  const { orgId, messageId } = event;
  if (inFlight.get(queryClient)?.has(messageId)) return;
  const until = echoes.get(queryClient)?.get(messageId);
  if (until !== undefined && until > now()) return;
  scheduleSavedRefresh(queryClient, orgId);
  if (isMessageCached(queryClient, orgId, messageId)) refreshMessagesHolding(queryClient, orgId, messageId);
}
