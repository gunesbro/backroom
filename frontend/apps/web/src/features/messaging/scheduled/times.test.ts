import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  fromLocalInput,
  mondayNine,
  nineLocal,
  timeProblem,
  toLocalInput,
  toSendAt,
  tomorrowNine,
  whenParts,
} from './times';

beforeEach(() => {
  // A zone with DST, so the tests below mean the same on every machine.
  vi.stubEnv('TZ', 'Europe/Berlin');
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllEnvs();
});

describe('Scheduled message times', () => {
  it('Tomorrow_FromAnyTime_IsNineOClockOnTheNextCalendarDay', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-05T23:30:00Z')); // 00:30 on the 6th in Berlin
    const time = tomorrowNine(new Date());
    expect(time.getDate()).toBe(7);
    expect(time.getHours()).toBe(9);
    expect(time.getMinutes()).toBe(0);
  });

  it('Tomorrow_AcrossTheSpringForwardNight_StaysNineLocal', () => {
    // 2027-03-28 02:00 -> 03:00 in Berlin: the night before has 23 hours.
    const time = tomorrowNine(new Date('2027-03-27T12:00:00Z'));
    expect(time.getDate()).toBe(28);
    expect(time.getHours()).toBe(9);
    // 09:00 CEST is 07:00 UTC, not 08:00.
    expect(toSendAt(time)).toBe('2027-03-28T07:00:00Z');
  });

  it('Tomorrow_AcrossTheFallBackNight_StaysNineLocal', () => {
    const time = tomorrowNine(new Date('2026-10-24T12:00:00Z'));
    expect(time.getDate()).toBe(25);
    expect(time.getHours()).toBe(9);
    expect(toSendAt(time)).toBe('2026-10-25T08:00:00Z');
  });

  it('Monday_OnAWednesday_IsTheNextMondayAndOnAMondayTheOneAfter', () => {
    expect(mondayNine(new Date('2026-12-02T10:00:00Z')).getDate()).toBe(7); // Wednesday
    expect(mondayNine(new Date('2026-12-07T10:00:00Z')).getDate()).toBe(14); // Monday
    expect(mondayNine(new Date('2026-12-06T10:00:00Z')).getDate()).toBe(7); // Sunday: tomorrow
    expect(mondayNine(new Date('2026-12-02T10:00:00Z')).getHours()).toBe(9);
  });

  it('SendAt_Always_CarriesAnExplicitZoneAndWholeMinutes', () => {
    const sendAt = toSendAt(new Date('2026-12-05T10:15:42.789Z'));
    expect(sendAt).toBe('2026-12-05T10:15:00Z');
    expect(sendAt).toMatch(/Z$/);
  });

  it('Problem_AtTheLimits_FollowsOneMinuteTo120Days', () => {
    const now = new Date('2026-12-05T10:00:00Z');
    expect(timeProblem(new Date(now.getTime() + 59_000), now)).toBe('soon');
    expect(timeProblem(new Date(now.getTime() + 60_000), now)).toBeUndefined();
    expect(timeProblem(new Date(now.getTime() + 120 * 86_400_000), now)).toBeUndefined();
    expect(timeProblem(new Date(now.getTime() + 120 * 86_400_000 + 1000), now)).toBe('far');
    expect(timeProblem(new Date(Number.NaN), now)).toBe('invalid');
  });

  it('LocalInput_RoundTripsAndRefusesImpossibleDates', () => {
    const time = nineLocal(new Date('2026-12-05T10:00:00Z'), 3);
    expect(fromLocalInput(toLocalInput(time)).getTime()).toBe(time.getTime());
    expect(Number.isNaN(fromLocalInput('2026-02-31T10:00').getTime())).toBe(true);
    expect(Number.isNaN(fromLocalInput('').getTime())).toBe(true);
  });

  it('When_ForTodayTomorrowAndLater_NamesTheDayTheWayTheListShowsIt', () => {
    const now = new Date('2026-12-05T10:00:00Z'); // Saturday
    expect(whenParts(new Date('2026-12-05T15:00:00Z'), 'en', now).kind).toBe('today');
    expect(whenParts(new Date('2026-12-06T09:00:00Z'), 'en', now).kind).toBe('tomorrow');
    const monday = whenParts(new Date('2026-12-07T08:00:00Z'), 'tr', now);
    expect(monday).toEqual({ kind: 'weekday', day: 'Pzt', time: '09:00' });
    expect(whenParts(new Date('2027-01-20T08:00:00Z'), 'en', now).kind).toBe('date');
  });
});
