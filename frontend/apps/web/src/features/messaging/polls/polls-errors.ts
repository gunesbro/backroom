import type { Locale } from '@backroom/i18n';
import { ApiError } from '@/shared/http';
import { conversationErrorText } from '../conversation-errors';
import type { MessageKey } from '../messages';
import type { PollMessageKey } from './polls-messages';

type Translate<K extends string> = (key: K, values?: Readonly<Record<string, string | number>>) => string;

/**
 * What to tell the person when a poll call failed, by the server's code and reason; anything else gets the general
 * text of conversations (a 429 names how long to wait, a lost conversation says so). Never carries what was typed.
 */
export function pollErrorText(
  error: unknown,
  t: Translate<PollMessageKey>,
  tMain: Translate<MessageKey>,
  locale: Locale,
): string {
  if (error instanceof ApiError) {
    switch (error.code) {
      case 'messaging.poll_invalid':
        return invalidText(error.reason, t, tMain);
      case 'messaging.poll_vote_invalid':
        return t('errorVote');
      case 'messaging.poll_closed':
        return t('errorClosed');
      case 'messaging.poll_results_hidden':
        return t('errorHidden');
      case 'messaging.poll_not_creator':
        return t('errorNotCreator');
      case 'messaging.poll_not_found':
      case 'messaging.poll_voters_not_found':
        return t('errorGone');
      case 'messaging.polls_unavailable':
        return t('errorUnavailable');
      default:
    }
  }

  return conversationErrorText(error, tMain, locale);
}

function invalidText(
  reason: string | undefined,
  t: Translate<PollMessageKey>,
  tMain: Translate<MessageKey>,
): string {
  switch (reason) {
    case 'question':
      return t('errorQuestion');
    case 'options':
      return t('errorOptionsFew');
    case 'options.text':
      return t('errorOptionLong');
    case 'options.duplicate':
      return t('errorOptionDuplicate');
    case 'closes_at':
      return t('errorEndsReason');
    case 'conversation.thread':
      return t('errorThread');
    default:
      return tMain('generic');
  }
}
