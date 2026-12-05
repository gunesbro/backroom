import { Icon } from '@backroom/ui';
import { useLocale, useTranslate } from '@/shared/locale';
import { scheduledMessages } from './scheduled-messages';
import type { RecipientHours } from './types';

const TAGS = { en: 'en-US', tr: 'tr-TR' } as const;

/**
 * The warning above a DM's composer (docs/design: MsgExtras, section 2): who is outside working hours, with their
 * local time when it is one person, and the two things to do. It never shows a time zone (the server sends none).
 */
export function OffHoursBanner({
  outside,
  nameOf,
}: {
  outside: readonly RecipientHours[];
  nameOf: (accountId: string) => string;
}) {
  const t = useTranslate(scheduledMessages);
  const locale = useLocale();
  const [only] = outside;
  if (!only) return null;
  const single = outside.length === 1;
  const names = outside.map((entry) => nameOf(entry.accountId));
  const lead =
    single && only.localTime
      ? t('bannerOne', { name: names[0] ?? '', time: only.localTime })
      : single
        ? t('bannerOneNoTime', { name: names[0] ?? '' })
        : t('bannerMany', {
            names: new Intl.ListFormat(TAGS[locale], { style: 'long', type: 'conjunction' }).format(names),
          });
  return (
    <p className="bm-offhours">
      <Icon name="warning" size={16} />
      <span>
        <b>{lead}</b> {t(single ? 'bannerTail' : 'bannerTailMany')}
      </span>
    </p>
  );
}
