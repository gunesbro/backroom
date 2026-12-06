import type { Locale } from '@backroom/i18n';
import { conversationErrorText } from '../conversation-errors';
import type { MessageKey } from '../messages';
import { refusalKey } from '../send-errors';
import { ApiError } from '@/shared/http';
import type { ScheduledMessageKey } from './scheduled-messages';

type Translate<K extends string> = (key: K, values?: Readonly<Record<string, string | number>>) => string;

/** The server has the scheduled messages feature off. */
export function scheduledUnavailable(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'messaging.scheduled_messages_unavailable';
}

/** Codes of a refused send (body, reply, mention) that a draft's own content can cause. */
const CONTENT_CODES: ReadonlySet<string> = new Set([
  'messaging.message_invalid',
  'messaging.mention_invalid',
  'messaging.mention_limit',
  'messaging.reply_invalid',
  'messaging.message_reply_unavailable',
]);

/**
 * What to tell the person when a scheduled message call failed (a change is undone). A 429 names how long to wait;
 * a refused body gets the text of its reason; anything the contract does not name is the general text. Never carries
 * what the person typed.
 */
export function scheduledErrorText(
  error: unknown,
  t: Translate<ScheduledMessageKey>,
  tMain: Translate<MessageKey>,
  locale: Locale,
): string {
  if (error instanceof ApiError) {
    if (error.code === 'messaging.scheduled_limit') return t('errorLimit');
    if (error.code === 'messaging.scheduled_invalid') {
      // `send_at` and `send_at.range` name the time; a refused quote names its reason like a send does.
      if (error.reason?.startsWith('send_at')) return t('errorInvalid');
      if (error.reason?.startsWith('reply.'))
        return tMain(refusalKey('messaging.reply_invalid', error.reason));
      return tMain('generic');
    }
    if (error.code === 'messaging.scheduled_not_found') return t('errorGone');
    if (error.code === 'messaging.scheduled_messages_unavailable') return t('errorUnavailable');
    if (CONTENT_CODES.has(error.code)) return tMain(refusalKey(error.code, error.reason));
  }

  return conversationErrorText(error, tMain, locale);
}

/** The text that says why a draft failed, from its `failureCode` (`code` or `code.reason`, without `messaging.`). */
export function failureKey(failureCode: string | undefined): ScheduledMessageKey {
  const code = failureCode ?? '';
  if (code === 'conversation_archived') return 'failedArchived';
  if (code === 'conversation_not_found' || code === 'not_an_organization_member') return 'failedAccess';
  if (code === 'delivery_failed') return 'failedDelivery';
  const [head = ''] = code.split('.');
  if (CONTENT_CODES.has(`messaging.${head}`)) return 'failedContent';
  return 'failedOther';
}
