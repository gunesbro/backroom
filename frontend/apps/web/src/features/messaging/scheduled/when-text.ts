import type { Locale } from '@backroom/i18n';
import type { ScheduledMessageKey } from './scheduled-messages';
import { whenParts } from './times';

type Translate = (key: ScheduledMessageKey, values?: Readonly<Record<string, string | number>>) => string;

/** "Yarın 10:00", "Pzt 09:00", "12 Eki 09:00": when a message goes, in the device's zone, as the language says it. */
export function whenText(time: Date, locale: Locale, now: Date, t: Translate): string {
  const parts = whenParts(time, locale, now);
  switch (parts.kind) {
    case 'today':
      return t('whenToday', { time: parts.time });
    case 'tomorrow':
      return t('whenTomorrow', { time: parts.time });
    case 'weekday':
      return t('whenWeekday', { day: parts.day, time: parts.time });
    case 'date':
      return t('whenDate', { day: parts.day, time: parts.time });
  }
}
