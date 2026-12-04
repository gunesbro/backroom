import type { Locale } from '@backroom/i18n';
import { ApiError } from '@/shared/http';
import { conversationErrorText } from './conversation-errors';
import { dmInvalidText, dmsUnavailable } from './direct-messages';
import type { MessageKey } from './messages';
import { isRefusedContent, refusalKey } from './send-errors';

type Translate = (key: MessageKey, values?: Readonly<Record<string, string | number>>) => string;

/** The index of the target an answer names (`target`, a number in the problem's extensions), if it names one. */
export function failedTargetIndex(error: unknown): number | undefined {
  if (!(error instanceof ApiError)) return undefined;
  const target = error.extensions?.['target'];
  return typeof target === 'number' && Number.isInteger(target) && target >= 0 ? target : undefined;
}

/**
 * What to tell the person when a forward failed (docs/contracts/phase-2.md, "Server details (step 16)"). `targetName`
 * names the target at an index of the request, so the person can remove the one that failed; every answer about a
 * target reads the same whether it is unknown, unreadable or unpostable.
 */
export function forwardErrorText(
  error: unknown,
  t: Translate,
  locale: Locale,
  targetName: (index: number) => string | undefined,
): string {
  if (!(error instanceof ApiError)) return t('generic');
  const index = failedTargetIndex(error);
  const name = index === undefined ? undefined : targetName(index);
  if (isRefusedContent(error.code)) return t(refusalKey(error.code, error.reason));
  switch (error.code) {
    case 'messaging.forward_invalid':
      if (error.reason === 'kind') return t('forwardKind');
      return error.reason === 'targets' ? t('forwardTargetsInvalid') : t('generic');
    case 'messaging.message_not_found':
      return t('forwardOriginalGone');
    case 'messaging.forward_unavailable':
      return t('forwardUnavailable');
    case 'messaging.forward_limit': {
      const remaining = error.extensions?.['remaining'];
      return typeof remaining === 'number' && remaining > 0
        ? t('forwardLimitSome', { remaining })
        : t('forwardLimitNone');
    }
    case 'messaging.conversation_not_found':
      return name === undefined ? t('forwardTargetGoneUnnamed') : t('forwardTargetGone', { name });
    case 'messaging.dm_invalid': {
      const reason = dmInvalidText(error, t) ?? t('dmInvalid');
      return name === undefined ? reason : t('forwardTargetProblem', { name, problem: reason });
    }
    default:
      break;
  }

  if (dmsUnavailable(error)) return t('dmUnavailable');
  return conversationErrorText(error, t, locale);
}
