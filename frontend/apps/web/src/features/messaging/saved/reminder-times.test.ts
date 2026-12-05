import { afterEach, describe, expect, it, vi } from 'vitest';
import { customReminder, customReminderLatest, reminderTime, remindAtValue } from './reminder-times';

afterEach(() => {
  vi.useRealTimers();
});

// Local times (the browser's zone), so the tests hold in any zone the suite runs in.
const local = (year: number, month: number, day: number, hour = 0, minute = 0, second = 0) =>
  new Date(year, month - 1, day, hour, minute, second);
const wall = (date: Date) =>
  [date.getFullYear(), date.getMonth() + 1, date.getDate(), date.getHours(), date.getMinutes()].join('-');

describe('reminderTime', () => {
  it('Preset_In20Minutes_AddsTwentyMinutes', () => {
    const now = local(2026, 12, 2, 10, 15, 30);
    expect(reminderTime('in20Minutes', now).getTime() - now.getTime()).toBe(20 * 60_000);
  });

  it('Preset_In1Hour_AddsAnHour', () => {
    const now = local(2026, 12, 2, 10, 15, 30);
    expect(reminderTime('in1Hour', now).getTime() - now.getTime()).toBe(60 * 60_000);
  });

  it('Preset_Tomorrow_IsNineOClockOnTheNextCalendarDay', () => {
    expect(wall(reminderTime('tomorrow', local(2026, 12, 2, 23, 59)))).toBe('2026-12-3-9-0');
    expect(wall(reminderTime('tomorrow', local(2026, 12, 31, 0, 1)))).toBe('2027-1-1-9-0');
  });

  it('Preset_Tomorrow_WhenItIsBeforeNineToday_StillMeansTheNextDay', () => {
    expect(wall(reminderTime('tomorrow', local(2026, 12, 2, 7, 0)))).toBe('2026-12-3-9-0');
  });

  it.each([
    ['a Monday', local(2026, 12, 7, 8, 0), '2026-12-14-9-0'],
    ['a Tuesday', local(2026, 12, 8, 12, 0), '2026-12-14-9-0'],
    ['a Saturday', local(2026, 12, 12, 12, 0), '2026-12-14-9-0'],
    ['a Sunday', local(2026, 12, 13, 23, 30), '2026-12-14-9-0'],
    ['a Sunday at the end of the year', local(2026, 12, 27, 10, 0), '2026-12-28-9-0'],
  ])('Preset_NextWeek_On%s_IsTheFollowingMondayAtNine', (_name, now, expected) => {
    expect(wall(reminderTime('nextWeek', now))).toBe(expected);
  });
});

describe('remindAtValue', () => {
  it('Value_Always_CarriesAnExplicitZoneAndWholeMinutes', () => {
    const value = remindAtValue(local(2026, 12, 2, 10, 15, 30));
    expect(value).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:00Z$/);
    expect(Date.parse(value)).toBe(local(2026, 12, 2, 10, 15).getTime());
  });
});

describe('customReminder', () => {
  const now = local(2026, 12, 2, 10, 0, 20);

  it('Custom_WithAValidTime_IsSentAsATimeWithAZone', () => {
    const result = customReminder('2026-12-05', '14:30', now);
    expect(result).toEqual({ ok: true, remindAt: remindAtValue(local(2026, 12, 5, 14, 30)) });
    expect(result.ok && result.remindAt.endsWith('Z')).toBe(true);
  });

  it('Custom_LessThanAMinuteAhead_IsTooSoon', () => {
    expect(customReminder('2026-12-02', '10:00', now)).toEqual({ ok: false, reason: 'tooSoon' });
    expect(customReminder('2026-12-02', '09:00', now)).toEqual({ ok: false, reason: 'tooSoon' });
  });

  it('Custom_AMinuteAhead_IsAccepted', () => {
    expect(customReminder('2026-12-02', '10:02', now).ok).toBe(true);
  });

  it('Custom_ASecondPastAYearAhead_IsTooFar', () => {
    const latest = customReminderLatest(now);
    const day = `${String(latest.getFullYear())}-${String(latest.getMonth() + 1).padStart(2, '0')}-${String(latest.getDate()).padStart(2, '0')}`;
    expect(customReminder(day, '00:00', now).ok).toBe(true);
    expect(customReminder(day, '23:59', now)).toEqual({ ok: false, reason: 'tooFar' });
    expect(customReminder('2028-01-01', '09:00', now)).toEqual({ ok: false, reason: 'tooFar' });
  });

  it.each([
    ['', '10:00'],
    ['2026-12-05', ''],
    ['05.12.2026', '10:00'],
  ])('Custom_WithoutADateOrTime_%s_%s_IsMissing', (date, time) => {
    expect(customReminder(date, time, now)).toEqual({ ok: false, reason: 'missing' });
  });
});
