import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import type { ReactNode } from 'react';
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { createMessagingApi, type MessagingApi } from '../api';
import { offHoursOf, useRecipientHours } from './scheduled-queries';
import type { RecipientHours } from './types';

const CELL = 'https://cell.example.test';
const urls: string[] = [];
const server = setupServer(
  http.get(`${CELL}/api/v1/orgs/org-1/dms/:id/recipient-hours`, ({ request }) => {
    urls.push(new URL(request.url).pathname);
    return HttpResponse.json({
      items: [
        { accountId: 'a-1', outsideHours: true, localTime: '00:36', nextStart: '2026-12-06T06:00:00Z' },
      ],
    });
  }),
);
beforeAll(() => {
  server.listen({ onUnhandledFrame: 'error' });
});
afterEach(() => {
  urls.length = 0;
  vi.useRealTimers();
});
afterAll(() => {
  server.close();
});

function setup(enabled: boolean) {
  const api: MessagingApi = createMessagingApi(CELL, () => Promise.resolve('token'));
  const client = new QueryClient();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  );
  return renderHook(({ on }) => useRecipientHours(api, 'org-1', 'c 1', on), {
    wrapper,
    initialProps: { on: enabled },
  });
}

describe('Recipient hours', () => {
  it('Read_UntilEnabled_AsksForNothing', async () => {
    const view = setup(false);
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(urls).toEqual([]);
    view.rerender({ on: true });
    await vi.waitFor(() => {
      expect(view.result.current.data).toHaveLength(1);
    });
    expect(urls).toEqual(['/api/v1/orgs/org-1/dms/c%201/recipient-hours']);
  });

  it('Read_AfterTheFirstAnswer_IsNotPolledAndNotReadAgainOnFocus', async () => {
    const view = setup(true);
    await vi.waitFor(() => {
      expect(view.result.current.data).toHaveLength(1);
    });
    vi.useFakeTimers();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(30 * 60_000);
      window.dispatchEvent(new Event('focus'));
      document.dispatchEvent(new Event('visibilitychange'));
    });
    expect(urls).toHaveLength(1);
  });
});

describe('offHoursOf', () => {
  const hours = (accountId: string, outside: boolean, nextStart: string | null): RecipientHours => ({
    accountId,
    outsideHours: outside,
    localTime: '01:00',
    nextStart,
  });

  it('OffHours_WithEveryKnownPersonOutside_TakesTheLatestStartAndIgnoresUnknownZones', () => {
    const result = offHoursOf([
      hours('a', true, '2026-12-06T06:00:00Z'),
      hours('b', true, '2026-12-06T08:30:00Z'),
      { accountId: 'c', outsideHours: false, localTime: null, nextStart: null },
    ]);
    expect(result.outside.map((entry) => entry.accountId)).toEqual(['a', 'b']);
    expect(result.nextStart?.toISOString()).toBe('2026-12-06T08:30:00.000Z');
  });

  it('OffHours_WhenOneKnownPersonIsInside_IsEmpty', () => {
    const inside = { accountId: 'c', outsideHours: false, localTime: '12:00', nextStart: null };
    expect(offHoursOf([hours('a', true, '2026-12-06T06:00:00Z'), inside]).outside).toEqual([]);
  });

  it('OffHours_WhenNoZoneIsKnown_IsEmpty', () => {
    const unknown = { accountId: 'c', outsideHours: false, localTime: null, nextStart: null };
    expect(offHoursOf([unknown])).toEqual({ outside: [], nextStart: undefined });
  });

  it('OffHours_WithoutAnswerOrOutsidePeople_IsEmpty', () => {
    expect(offHoursOf(undefined)).toEqual({ outside: [], nextStart: undefined });
    expect(offHoursOf([hours('a', false, null)]).outside).toEqual([]);
  });
});
