import { formatMessageTime, type Locale } from '@backroom/i18n';

/** The BCP 47 tag each language formats with; explicit, so the result never depends on the machine's locale. */
const TAGS: Readonly<Record<Locale, string>> = { en: 'en-US', tr: 'tr-TR' };
const formats = new Map<string, Intl.DateTimeFormat>();

function dateFormat(locale: Locale, withYear: boolean): Intl.DateTimeFormat {
  const key = `${locale}|${String(withYear)}`;
  let format = formats.get(key);
  if (!format) {
    format = new Intl.DateTimeFormat(TAGS[locale], {
      day: 'numeric',
      month: 'short',
      ...(withYear ? { year: 'numeric' } : {}),
    });
    formats.set(key, format);
  }
  return format;
}

/**
 * When a conversation's newest message was sent, for a list row: the time ("11:52", "11:52 AM") today, otherwise the
 * date ("12 Eki", "Oct 12"; with the year when it is not this year). In the device's time zone.
 */
export function formatRowTime(value: Date, locale: Locale, now: Date): string {
  const sameDay =
    value.getFullYear() === now.getFullYear() &&
    value.getMonth() === now.getMonth() &&
    value.getDate() === now.getDate();
  if (sameDay) return formatMessageTime(value, locale, now);
  return dateFormat(locale, value.getFullYear() !== now.getFullYear()).format(value);
}
