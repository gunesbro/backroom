import type { Locale } from '@backroom/i18n';

// Times of scheduled messages. Presets and the custom time are the person's own wall clock (the browser's time zone,
// the zone the status menu also uses); what goes to the server is an instant with an explicit zone (`Z`), whole minutes.

/** The server accepts a send time from 1 minute to 120 days ahead (docs/contracts/phase-2.md, step 18). */
export const MIN_AHEAD_MS = 60_000;
export const MAX_AHEAD_DAYS = 120;
const MAX_AHEAD_MS = MAX_AHEAD_DAYS * 86_400_000;

/** The BCP 47 tag each language formats with; explicit, so the result never depends on the machine's locale. */
const TAGS: Readonly<Record<Locale, string>> = { en: 'en-US', tr: 'tr-TR' };

/** 09:00 on the calendar day `days` after `now`'s, in the browser's zone (built from calendar fields, so a DST change never shifts it). */
export function nineLocal(now: Date, days: number): Date {
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() + days, 9, 0, 0, 0);
}

export const tomorrowNine = (now: Date): Date => nineLocal(now, 1);

/** 09:00 on the next Monday after today (a Monday asks for the one a week later). */
export function mondayNine(now: Date): Date {
  const untilMonday = (8 - now.getDay()) % 7 || 7;
  return nineLocal(now, untilMonday);
}

/** Whether two instants fall on the same calendar day in the browser's zone. */
export function sameDay(a: Date, b: Date): boolean {
  return a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
}

/** The `sendAt` the server takes: an ISO 8601 instant in UTC (`Z`), no seconds. */
export function toSendAt(time: Date): string {
  const copy = new Date(time.getTime());
  copy.setSeconds(0, 0);
  return copy.toISOString().replace('.000Z', 'Z');
}

/** Why a time cannot be scheduled, or undefined when it can. */
export function timeProblem(time: Date, now: Date): 'invalid' | 'soon' | 'far' | undefined {
  if (Number.isNaN(time.getTime())) return 'invalid';
  const ahead = time.getTime() - now.getTime();
  if (ahead < MIN_AHEAD_MS) return 'soon';
  if (ahead > MAX_AHEAD_MS) return 'far';
  return undefined;
}

const pad = (value: number) => String(value).padStart(2, '0');

/** The value of a `datetime-local` input for a time in the browser's zone: `YYYY-MM-DDTHH:mm`. */
export function toLocalInput(time: Date): string {
  return `${String(time.getFullYear())}-${pad(time.getMonth() + 1)}-${pad(time.getDate())}T${pad(time.getHours())}:${pad(time.getMinutes())}`;
}

const LOCAL_INPUT = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})$/;

/** The time a `datetime-local` value names (browser's zone); an Invalid Date when it names none. */
export function fromLocalInput(value: string): Date {
  const parts = LOCAL_INPUT.exec(value);
  if (!parts) return new Date(Number.NaN);
  const [, year, month, day, hour, minute] = parts.map(Number);
  const time = new Date(year ?? 0, (month ?? 1) - 1, day ?? 1, hour ?? 0, minute ?? 0, 0, 0);
  // A date like 31 February rolls over in `Date`: it names no time.
  return time.getMonth() === (month ?? 1) - 1 && time.getDate() === day ? time : new Date(Number.NaN);
}

const formats = new Map<string, Intl.DateTimeFormat>();
function format(locale: Locale, kind: 'time' | 'weekday' | 'date' | 'dateYear'): Intl.DateTimeFormat {
  const key = `${locale}|${kind}`;
  let found = formats.get(key);
  if (!found) {
    const options: Intl.DateTimeFormatOptions =
      kind === 'time'
        ? { hour: locale === 'tr' ? '2-digit' : 'numeric', minute: '2-digit' }
        : kind === 'weekday'
          ? { weekday: 'short' }
          : kind === 'date'
            ? { day: 'numeric', month: 'short' }
            : { day: 'numeric', month: 'short', year: 'numeric' };
    found = new Intl.DateTimeFormat(TAGS[locale], options);
    formats.set(key, found);
  }
  return found;
}

/** The clock time ("10:00", "10:00 AM") in the device's zone. */
export const clockTime = (time: Date, locale: Locale): string => format(locale, 'time').format(time);

export type WhenParts =
  | { kind: 'today' | 'tomorrow'; time: string }
  | { kind: 'weekday'; day: string; time: string }
  | { kind: 'date'; day: string; time: string };

/**
 * When a message goes, as parts the language's text puts together: today and tomorrow by name, the next days by
 * weekday ("Pzt 09:00"), later ones by date (with the year when it is not this year). The device's zone.
 */
export function whenParts(time: Date, locale: Locale, now: Date): WhenParts {
  const clock = clockTime(time, locale);
  if (sameDay(time, now)) return { kind: 'today', time: clock };
  if (sameDay(time, nineLocal(now, 1))) return { kind: 'tomorrow', time: clock };
  const days = Math.round((nineLocal(time, 0).getTime() - nineLocal(now, 0).getTime()) / 86_400_000);
  if (days > 1 && days < 7)
    return { kind: 'weekday', day: format(locale, 'weekday').format(time), time: clock };
  return {
    kind: 'date',
    day: format(locale, time.getFullYear() === now.getFullYear() ? 'date' : 'dateYear').format(time),
    time: clock,
  };
}
