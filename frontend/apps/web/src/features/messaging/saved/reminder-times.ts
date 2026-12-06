/** The ready choices of a reminder (docs/design: MsgExtras, "Mesajı hatırlat"). */
export type ReminderPreset = 'in20Minutes' | 'in1Hour' | 'tomorrow' | 'nextWeek';

const MINUTE_MS = 60_000;
/** The server takes a reminder from 1 minute to 366 days ahead; the client offers a year, which is always inside. */
export const MIN_REMINDER_MS = MINUTE_MS;
export const MAX_REMINDER_DAYS = 365;

/** 09:00 on a calendar day `days` after `now`'s, in the browser's time zone (the zone the person works in). */
function nineLocal(now: Date, days: number): Date {
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() + days, 9, 0, 0, 0);
}

/** The days from `now` to the next Monday: 7 on a Monday (the next one), 1 on a Sunday. */
function daysToNextMonday(now: Date): number {
  return (8 - now.getDay()) % 7 || 7;
}

/** When a preset fires, counted in the browser's time zone; "next week" is the next Monday 09:00. */
export function reminderTime(preset: ReminderPreset, now: Date): Date {
  switch (preset) {
    case 'in20Minutes':
      return new Date(now.getTime() + 20 * MINUTE_MS);
    case 'in1Hour':
      return new Date(now.getTime() + 60 * MINUTE_MS);
    case 'tomorrow':
      return nineLocal(now, 1);
    case 'nextWeek':
      return nineLocal(now, daysToNextMonday(now));
  }
}

/** The `remindAt` value of the server: an ISO 8601 time in whole minutes with an explicit zone (UTC, `Z`). */
export function remindAtValue(time: Date): string {
  const whole = new Date(time.getTime());
  whole.setSeconds(0, 0);
  return whole.toISOString().replace('.000Z', 'Z');
}

export type CustomReminder =
  { ok: true; remindAt: string } | { ok: false; reason: 'missing' | 'tooSoon' | 'tooFar' };

/** The time chosen in the dialog (a local date `YYYY-MM-DD` and time `HH:mm`), checked against the allowed range. */
export function customReminder(date: string, time: string, now: Date): CustomReminder {
  const dateParts = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  const timeParts = /^(\d{2}):(\d{2})$/.exec(time);
  if (!dateParts || !timeParts) return { ok: false, reason: 'missing' };
  const [year, month, day] = [Number(dateParts[1]), Number(dateParts[2]), Number(dateParts[3])];
  const [hour, minute] = [Number(timeParts[1]), Number(timeParts[2])];
  const at = new Date(year, month - 1, day, hour, minute, 0, 0);
  if (Number.isNaN(at.getTime())) return { ok: false, reason: 'missing' };
  if (at.getTime() - now.getTime() < MIN_REMINDER_MS) return { ok: false, reason: 'tooSoon' };
  if (at.getTime() > customReminderLatest(now).getTime()) return { ok: false, reason: 'tooFar' };
  return { ok: true, remindAt: remindAtValue(at) };
}

/** The latest time a custom reminder may have: a year ahead (the server's limit is a day more). */
export function customReminderLatest(now: Date): Date {
  return new Date(
    now.getFullYear(),
    now.getMonth(),
    now.getDate() + MAX_REMINDER_DAYS,
    now.getHours(),
    now.getMinutes(),
  );
}

/** `YYYY-MM-DD` of a date in the browser's time zone, for a date input's `min` and `max` and its default. */
export function dateInputValue(date: Date): string {
  const month = String(date.getMonth() + 1).padStart(2, '0');
  const day = String(date.getDate()).padStart(2, '0');
  return `${String(date.getFullYear())}-${month}-${day}`;
}
