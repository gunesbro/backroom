import type { Locale } from '@backroom/i18n';

const formats = new Map<Locale, Intl.DateTimeFormat>();

/** "21 Eki" / "Oct 21": the day and the short month, in the given locale. */
export function shortDate(value: string, locale: Locale): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  let format = formats.get(locale);
  if (!format) {
    format = new Intl.DateTimeFormat(locale, { day: 'numeric', month: 'short' });
    formats.set(locale, format);
  }
  return format.format(date);
}
