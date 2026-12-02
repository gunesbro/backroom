import type { Locale } from '@backroom/i18n';

/** A count as the person's language writes it (the app's locale, never the browser's). */
export const formatCount = (count: number, locale: Locale): string =>
  new Intl.NumberFormat(locale).format(count);
