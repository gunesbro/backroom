import { describe, expect, it } from 'vitest';
import { formatRowTime } from './row-time';

const NOW = new Date(2026, 11, 5, 15, 0);

describe('formatRowTime', () => {
  it('FormatRowTime_Today_IsTheTime', () => {
    expect(formatRowTime(new Date(2026, 11, 5, 11, 52), 'tr', NOW)).toBe('11:52');
    expect(formatRowTime(new Date(2026, 11, 5, 11, 52), 'en', NOW)).toBe('11:52 AM');
  });

  it('FormatRowTime_EarlierThisYear_IsTheShortDateInTheLocale', () => {
    expect(formatRowTime(new Date(2026, 9, 12, 8, 0), 'tr', NOW)).toBe('12 Eki');
    expect(formatRowTime(new Date(2026, 9, 12, 8, 0), 'en', NOW)).toBe('Oct 12');
  });

  it('FormatRowTime_AnotherYear_CarriesTheYear', () => {
    expect(formatRowTime(new Date(2025, 9, 12, 8, 0), 'tr', NOW)).toBe('12 Eki 2025');
  });
});
