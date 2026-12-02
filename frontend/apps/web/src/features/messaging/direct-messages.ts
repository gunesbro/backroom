import { ApiError } from '@/shared/http';
import type { ConversationKind } from './api';
import type { MessageKey } from './messages';

type Translate = (key: MessageKey, values?: Readonly<Record<string, string | number>>) => string;

/** A DM or a group DM: titled by its people, not by a name, and not managed like a channel. */
export function isDirectKind(kind: ConversationKind | undefined): kind is 'dm' | 'group_dm' {
  return kind === 'dm' || kind === 'group_dm';
}

/** Names a sidebar row shows before it says "+N" (docs/design: Main, "Ayşe, Can, Elif, Mert +2"). */
export const SIDEBAR_NAMES = 4;

/**
 * The names of a DM's other people, in the order the server lists them. A person whose name is not known yet (the
 * members load page by page) is called "Member".
 */
export function participantNames(
  accountIds: readonly string[] | undefined,
  nameOf: (accountId: string) => string | undefined,
  t: Translate,
): string[] {
  return (accountIds ?? []).map((accountId) => nameOf(accountId) ?? t('member'));
}

/**
 * What a DM or group DM is called: the person for a DM, the names joined for a group. `limit` shortens a long group to
 * its first names and "+N"; a conversation with nobody else left (everyone else left a group) is "Group message".
 */
export function directTitle(
  names: readonly string[],
  t: Translate,
  limit?: number,
  kind: 'dm' | 'group_dm' = 'group_dm',
): string {
  if (names.length === 0) return kind === 'dm' ? t('member') : t('groupMessage');
  if (limit === undefined || names.length <= limit) return names.join(', ');
  return `${names.slice(0, limit).join(', ')} +${String(names.length - limit)}`;
}

/** Why `POST /dms` answered 400, from the problem's `reason`. */
export function dmInvalidText(error: unknown, t: Translate): string | undefined {
  if (!(error instanceof ApiError) || error.code !== 'messaging.dm_invalid') return undefined;
  if (error.reason === 'self') return t('dmInvalidSelf');
  if (error.reason === 'count') return t('dmInvalidCount');
  if (error.reason === 'member') return t('dmInvalidMember');
  return t('dmInvalid');
}

/** The direct messages are switched off on the server (404), or the endpoint is not there yet. */
export function dmsUnavailable(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'messaging.direct_messages_unavailable';
}
