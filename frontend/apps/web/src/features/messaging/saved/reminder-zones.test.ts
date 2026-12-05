import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { customReminder, reminderTime, remindAtValue } from './reminder-times';

// The presets count in the browser's zone: these cases fix the zone (Node applies a changed TZ at runtime) and assert the
// instant that goes into the request, across a daylight saving change and a zone with a half hour offset.
const zone = (name: string) => {
  vi.stubEnv('TZ', name);
};
beforeEach(() => {
  zone('UTC');
});
afterEach(() => {
  vi.unstubAllEnvs();
});

const utc = (iso: string) => new Date(iso);
const sent = (preset: Parameters<typeof reminderTime>[0], now: string) =>
  remindAtValue(reminderTime(preset, utc(now)));

describe('America/New_York (daylight saving starts on 2026-03-08)', () => {
  it('Zone_IsAppliedAtRuntime', () => {
    zone('America/New_York');
    expect(new Date('2026-12-01T12:00:00Z').getTimezoneOffset()).toBe(300);
    expect(new Date('2026-07-01T12:00:00Z').getTimezoneOffset()).toBe(240);
  });

  it.each([
    ['tomorrow', '2026-03-06T20:00:00Z', '2026-03-07T14:00:00Z'],
    ['tomorrow', '2026-03-07T20:00:00Z', '2026-03-08T13:00:00Z'],
    ['nextWeek', '2026-03-06T20:00:00Z', '2026-03-09T13:00:00Z'],
    ['nextWeek', '2026-03-09T13:30:00Z', '2026-03-16T13:00:00Z'],
    ['nextWeek', '2026-12-13T20:00:00Z', '2026-12-14T14:00:00Z'],
    ['in20Minutes', '2026-03-08T06:50:00Z', '2026-03-08T07:10:00Z'],
    ['in1Hour', '2026-03-08T06:30:00Z', '2026-03-08T07:30:00Z'],
  ] as const)('Preset_%s_At_%s_Sends_%s', (preset, now, expected) => {
    zone('America/New_York');
    expect(sent(preset, now)).toBe(expected);
  });

  it('Custom_AcrossTheChange_SendsTheInstantOfTheLocalTime', () => {
    zone('America/New_York');
    const now = utc('2026-03-01T12:00:00Z');
    expect(customReminder('2026-03-07', '09:00', now)).toEqual({
      ok: true,
      remindAt: '2026-03-07T14:00:00Z',
    });
    expect(customReminder('2026-03-08', '09:00', now)).toEqual({
      ok: true,
      remindAt: '2026-03-08T13:00:00Z',
    });
  });
});

describe('Asia/Kolkata (UTC+05:30, no daylight saving)', () => {
  it.each([
    ['tomorrow', '2026-12-07T10:00:00Z', '2026-12-08T03:30:00Z'],
    ['nextWeek', '2026-12-07T10:00:00Z', '2026-12-14T03:30:00Z'],
    ['nextWeek', '2026-12-13T10:00:00Z', '2026-12-14T03:30:00Z'],
    ['in20Minutes', '2026-12-07T10:00:00Z', '2026-12-07T10:20:00Z'],
  ] as const)('Preset_%s_At_%s_Sends_%s', (preset, now, expected) => {
    zone('Asia/Kolkata');
    expect(sent(preset, now)).toBe(expected);
  });

  it('Custom_SendsTheInstantOfTheLocalTime', () => {
    zone('Asia/Kolkata');
    expect(customReminder('2026-12-10', '09:30', utc('2026-12-07T10:00:00Z'))).toEqual({
      ok: true,
      remindAt: '2026-12-10T04:00:00Z',
    });
  });

  it('Preset_Tomorrow_NearMidnightUtc_FollowsTheLocalDay', () => {
    // 2026-12-07T19:00Z is already 00:30 on the 8th in Kolkata, so "tomorrow" is the 9th.
    zone('Asia/Kolkata');
    expect(sent('tomorrow', '2026-12-07T19:00:00Z')).toBe('2026-12-09T03:30:00Z');
  });
});
