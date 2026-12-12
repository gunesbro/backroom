import { useLocale, useTranslate } from '@/shared/locale';
import { planLimitsMessages } from './plan-limits-messages';

/**
 * The note at the top of a conversation whose older messages the plan hides (flow 12, "Admin view and transparency").
 * A plain paragraph in the reading order: a screen reader finds it when it reads the log from its start, and nothing
 * moves the focus to it or announces it by itself. `days` is the organization's visible history in days, when known.
 */
export function HistoryBoundaryNotice({ days }: { days: number | null | undefined }) {
  const t = useTranslate(planLimitsMessages);
  const locale = useLocale();
  return (
    <p className="bm-log__status bm-log__boundary" data-testid="history-boundary-notice">
      {days === undefined || days === null
        ? t('boundaryNoticeUnknown')
        : t('boundaryNotice', { days: new Intl.NumberFormat(locale).format(days) })}
    </p>
  );
}
