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

// One counter per message and client: only the newest request of a message may write its answer or its rollback, so
// a late answer never overwrites a newer change. An entry lives only while a request of the message is in flight.
const tickets = new WeakMap<QueryClient, Map<string, number>>();
// The messages the person changed here a moment ago: their own `SavedChanged` echo needs no refetch.
const ECHO_MS = 5_000;
const echoes = new WeakMap<QueryClient, Map<string, number>>();
const MAX_ECHOES = 200;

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
  const ids = id === message.id ? [id] : [id, message.id];
  const counters = mapOf(tickets, queryClient);
  const ticket = (counters.get(id) ?? 0) + 1;
  counters.set(id, ticket);
  const before = cachedSaved(queryClient, orgId, id) ?? message.saved ?? null;
  const guess = nextSaved(change, before);
  for (const each of ids) setMessageSaved(queryClient, orgId, each, guess);
  patchSavedLists(queryClient, orgId, id, guess);
  const newest = () => counters.get(id) === ticket;
  try {
    if (change.kind === 'unsave') {
      await api.unsave(orgId, id);
      if (newest()) for (const each of ids) setMessageSaved(queryClient, orgId, each, null);
    } else {
      const answer = await api.save(
        orgId,
        id,
        change.kind === 'remind' ? change.remindAt : change.kind === 'clearReminder' ? null : undefined,
      );
      const truth: SavedState = answer.remindAt === undefined ? {} : { remindAt: answer.remindAt };
      if (newest()) {
        for (const each of ids) setMessageSaved(queryClient, orgId, each, truth);
        patchSavedLists(queryClient, orgId, id, truth);
      }
    }
    return undefined;
  } catch (error) {
    if (newest()) {
      for (const each of ids) setMessageSaved(queryClient, orgId, each, before);
      patchSavedLists(queryClient, orgId, id, before);
    }
    return failureOf(error);
  } finally {
    if (newest()) {
      counters.delete(id);
      const recent = mapOf(echoes, queryClient);
      if (recent.size >= MAX_ECHOES) recent.clear();
      recent.set(id, now() + ECHO_MS);
    }
    refreshSavedLists(queryClient, orgId);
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
  refreshSavedLists(queryClient, orgId);
  if (tickets.get(queryClient)?.has(messageId)) return;
  const until = echoes.get(queryClient)?.get(messageId);
  if (until !== undefined && until > now()) return;
  if (isMessageCached(queryClient, orgId, messageId)) refreshMessagesHolding(queryClient, orgId, messageId);
}
