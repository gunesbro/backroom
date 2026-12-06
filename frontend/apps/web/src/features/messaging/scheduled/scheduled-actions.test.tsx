import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import type { MessagingApi } from '../api';
import { scheduledKey, useScheduledActions, type ScheduledPages } from './scheduled-queries';
import type { ScheduledApi, ScheduledMessage } from './types';

const draft = (text: string): ScheduledMessage => ({
  id: 's-1',
  conversationId: 'c-1',
  alsoSendToChannel: false,
  text,
  sendAt: '2027-02-01T08:00:00Z',
  status: 'pending',
});

type Deferred = { resolve: (value: ScheduledMessage) => void; reject: (error: unknown) => void };

function setup() {
  const calls: Deferred[] = [];
  const update = vi.fn<ScheduledApi['update']>(
    () =>
      new Promise<ScheduledMessage>((resolve, reject) => {
        calls.push({ resolve, reject });
      }),
  );
  // What the server holds when the list is read again.
  let server = draft('original');
  const list = vi.fn<ScheduledApi['list']>(() => Promise.resolve({ items: [server], next: null }));
  const api = { scheduled: { update, list } } as unknown as MessagingApi;
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const seed: ScheduledPages = {
    pages: [{ items: [draft('original')], next: null }],
    pageParams: [undefined],
  };
  client.setQueryData(scheduledKey('org-1'), seed);
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  );
  const view = renderHook(() => useScheduledActions(api, 'org-1'), { wrapper });
  const shown = () => client.getQueryData<ScheduledPages>(scheduledKey('org-1'))?.pages[0]?.items[0]?.text;
  return {
    calls,
    view,
    shown,
    setServer: (text: string) => {
      server = draft(text);
    },
  };
}

describe('Overlapping changes of one draft', () => {
  it('Update_OlderRefusedAfterNewerStarted_DoesNotPutItsOldCopyBack', async () => {
    const { calls, view, shown, setServer } = setup();
    let first: Promise<unknown> = Promise.resolve();
    let second: Promise<unknown> = Promise.resolve();
    act(() => {
      first = view.result.current.update('s-1', { text: 'A' }, { text: 'A' });
      second = view.result.current.update('s-1', { text: 'B' }, { text: 'B' });
    });
    expect(shown()).toBe('B');
    setServer('B');
    await act(async () => {
      calls[0]?.reject(new ApiError(400, 'messaging.scheduled_invalid'));
      await first;
    });
    // The older change failed, but the newer one is on screen: the "original" is not restored over it.
    expect(shown()).toBe('B');
    await act(async () => {
      calls[1]?.resolve(draft('B'));
      await second;
    });
    expect(shown()).toBe('B');
  });

  it('Update_AnswersOutOfOrder_KeepTheNewestChange', async () => {
    const { calls, view, shown, setServer } = setup();
    let first: Promise<unknown> = Promise.resolve();
    let second: Promise<unknown> = Promise.resolve();
    act(() => {
      first = view.result.current.update('s-1', { text: 'A' }, { text: 'A' });
      second = view.result.current.update('s-1', { text: 'B' }, { text: 'B' });
    });
    setServer('B');
    await act(async () => {
      calls[1]?.resolve(draft('B'));
      await second;
    });
    await act(async () => {
      calls[0]?.resolve(draft('A'));
      await first;
    });
    // The older answer arrives last and must not replace the newer text.
    expect(shown()).toBe('B');
  });

  it('Update_NewestRefused_GoesBackToTheCopyBeforeIt', async () => {
    const { calls, view, shown } = setup();
    let only: Promise<unknown> = Promise.resolve();
    act(() => {
      only = view.result.current.update('s-1', { text: 'A' }, { text: 'A' });
    });
    expect(shown()).toBe('A');
    await act(async () => {
      calls[0]?.reject(new ApiError(500, 'internal.error'));
      await only;
    });
    expect(shown()).toBe('original');
  });
});
