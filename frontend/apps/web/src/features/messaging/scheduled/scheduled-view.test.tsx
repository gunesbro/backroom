import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import type { LexicalEditor } from 'lexical';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import { createMessagingApi, type Channel } from '../api';
import { $readBlocks, $writeBlocks } from '../rich-text/lexical-blocks';
import { scheduledKey } from './scheduled-queries';
import { ScheduledView } from './scheduled-view';
import type { ScheduledMessage } from './types';

// The list against a cell served by MSW: the real client builds the requests.

const CELL = 'https://cell.example.test';
const BASE = `${CELL}/api/v1/orgs/org-1/scheduled-messages`;
const requests: { method: string; url: URL; body?: unknown }[] = [];

const GENERAL: Channel = {
  id: 'c-general',
  name: 'general',
  createdAt: '2026-11-20T09:00:00Z',
  kind: 'public_channel',
};
const DM: Channel = {
  id: 'c-dm',
  name: '',
  createdAt: '2026-11-20T09:00:00Z',
  kind: 'dm',
  participantAccountIds: ['a-veli'],
};

const item = (id: string, extra: Partial<ScheduledMessage> = {}): ScheduledMessage => ({
  id,
  conversationId: GENERAL.id,
  alsoSendToChannel: false,
  text: `Text of ${id}`,
  sendAt: '2027-02-01T08:00:00Z',
  status: 'pending',
  ...extra,
});

let stored: ScheduledMessage[] = [];
let failNext: { status: number; code: string; reason?: string } | undefined;

const fail = () => {
  const failure = failNext;
  failNext = undefined;
  return failure
    ? HttpResponse.json(
        { type: 'about:blank', status: failure.status, code: failure.code, reason: failure.reason },
        { status: failure.status, headers: { 'Content-Type': 'application/problem+json' } },
      )
    : undefined;
};

const server = setupServer(
  http.get(BASE, ({ request }) => {
    const url = new URL(request.url);
    requests.push({ method: 'GET', url });
    if (url.searchParams.get('after') === 'p2')
      return HttpResponse.json({ items: stored.slice(2), next: null });
    return HttpResponse.json(
      stored.length > 2 ? { items: stored.slice(0, 2), next: 'p2' } : { items: stored, next: null },
    );
  }),
  http.delete(`${BASE}/:id`, ({ request, params }) => {
    requests.push({ method: 'DELETE', url: new URL(request.url) });
    const refused = fail();
    if (refused) return refused;
    stored = stored.filter((entry) => entry.id !== params.id);
    return new HttpResponse(null, { status: 204 });
  }),
  http.patch(`${BASE}/:id`, async ({ request, params }) => {
    const body = (await request.json()) as Partial<ScheduledMessage>;
    requests.push({ method: 'PATCH', url: new URL(request.url), body });
    const refused = fail();
    if (refused) return refused;
    stored = stored.map((entry) =>
      entry.id === params.id
        ? {
            ...entry,
            ...body,
            status: body.sendAt ? 'pending' : entry.status,
          }
        : entry,
    );
    return HttpResponse.json(stored.find((entry) => entry.id === params.id));
  }),
  http.post(`${BASE}/:id/send-now`, ({ request, params }) => {
    requests.push({ method: 'POST', url: new URL(request.url) });
    const refused = fail();
    if (refused) return refused;
    stored = stored.filter((entry) => entry.id !== params.id);
    return HttpResponse.json({ conversationId: GENERAL.id, messageId: 'm-1' });
  }),
);

beforeAll(() => {
  server.listen({ onUnhandledFrame: 'error' });
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 70 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-sched__scroll') ? 600 : 0;
      },
    },
  });
});

beforeEach(() => {
  stored = [item('s-1'), item('s-2', { conversationId: DM.id, sendAt: '2027-02-02T08:00:00Z' })];
  failNext = undefined;
  vi.stubEnv('TZ', 'Europe/Berlin');
});

afterEach(() => {
  cleanup();
  vi.unstubAllEnvs();
  requests.length = 0;
  server.resetHandlers();
});

afterAll(() => {
  server.close();
});

const NAMES: Record<string, string> = { 'a-veli': 'Veli Yilmaz' };
const channels = new Map([GENERAL, DM].map((entry) => [entry.id, entry]));

let queryClient: QueryClient;
function renderView(locale: 'en' | 'tr' = 'en') {
  queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const api = createMessagingApi(CELL, () => Promise.resolve('cell-token'));
  return render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <ScheduledView
          api={api}
          orgId="org-1"
          locale={locale}
          conversation={(id) => channels.get(id)}
          titleOf={(conversation) =>
            conversation.kind === 'dm'
              ? (NAMES[conversation.participantAccountIds?.[0] ?? ''] ?? '?')
              : conversation.name
          }
        />
      </QueryClientProvider>
    </LocaleProvider>,
  );
}

const failedOf = (row: HTMLElement) => row.querySelector('.bm-sched__failed');
const rowOf = (text: string) => screen.getByText(text).closest('li') as HTMLElement;

describe('ScheduledView', () => {
  it('Load_FirstPage_ShowsEachDraftWithItsConversationTimeAndPreview', async () => {
    renderView();
    expect(await screen.findByText('Text of s-1')).toBeInTheDocument();
    expect(within(rowOf('Text of s-1')).getByText(/# general · /)).toBeInTheDocument();
    expect(within(rowOf('Text of s-2')).getByText(/Veli Yilmaz · /)).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Scheduled messages · 2' })).toBeInTheDocument();
    expect(requests[0]?.url.searchParams.get('limit')).toBe('50');
    // Never a time zone name: the server sends none.
    expect(document.body.textContent).not.toMatch(/Berlin/);
  });

  it('Load_InTurkish_UsesTheDesignTexts', async () => {
    renderView('tr');
    expect(await screen.findByText('Text of s-1')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Zamanlanmış mesajlar · 2' })).toBeInTheDocument();
    const row = within(rowOf('Text of s-1'));
    for (const name of ['Düzenle', 'Şimdi gönder', 'Sil']) {
      expect(row.getByRole('button', { name: new RegExp(name) })).toBeInTheDocument();
    }
  });

  it('Paging_MoreThanOnePage_SendsTheCursor', async () => {
    stored = [item('s-1'), item('s-2'), item('s-3', { sendAt: '2027-02-03T08:00:00Z' })];
    renderView();
    expect(await screen.findByText('Text of s-3')).toBeInTheDocument();
    const next = requests.find((entry) => entry.url.searchParams.has('after'));
    expect(next?.url.searchParams.get('after')).toBe('p2');
  });

  it('Empty_NoDrafts_SaysSo', async () => {
    stored = [];
    renderView();
    expect(await screen.findByText('You have no scheduled messages.')).toBeInTheDocument();
  });

  it('Delete_Confirmed_RemovesTheRowAtOnce', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Delete/ }));
    await waitFor(() => {
      expect(screen.queryByText('Text of s-1')).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(requests.some((entry) => entry.method === 'DELETE')).toBe(true);
    });
    expect(screen.getByText('Text of s-2')).toBeInTheDocument();
  });

  it('Delete_WhenTheServerRefuses_BringsTheRowBackWithTheError', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    failNext = { status: 500, code: 'internal.error' };
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Delete/ }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Something went wrong. Try again.');
    expect(screen.getByText('Text of s-1')).toBeInTheDocument();
  });

  it('SendNow_Sent_RemovesTheRowAndSaysSo', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Send now/ }));
    await waitFor(() => {
      expect(screen.queryByText('Text of s-1')).not.toBeInTheDocument();
    });
    expect(await screen.findByText('Sent.')).toBeInTheDocument();
    expect(
      requests.some((entry) => entry.method === 'POST' && entry.url.pathname.endsWith('/s-1/send-now')),
    ).toBe(true);
  });

  it('SendNow_WhenTheSendIsRefused_KeepsTheRowAndNamesTheReason', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    failNext = { status: 409, code: 'messaging.conversation_archived' };
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Send now/ }));
    expect(await screen.findByRole('alert')).toHaveTextContent(/archived/i);
    expect(screen.getByText('Text of s-1')).toBeInTheDocument();
  });

  it('ChangeTime_NewTime_PatchesWithAnExplicitZoneAndMakesFailedDraftsPending', async () => {
    stored = [
      item('s-1', {
        status: 'failed',
        failureCode: 'conversation_archived',
        failedAt: '2027-01-30T08:00:00Z',
        sendAt: '2027-01-30T08:00:00Z',
      }),
    ];
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2027-01-31T10:00:00Z'));
    try {
      renderView();
      await screen.findByText('Text of s-1');
      expect(failedOf(rowOf('Text of s-1'))).toHaveTextContent('Not sent · The conversation is archived.');
      fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Change time/ }));
      const input = await screen.findByLabelText('Send at');
      fireEvent.change(input, { target: { value: '2027-02-10T09:30' } });
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => {
        expect(requests.some((entry) => entry.method === 'PATCH')).toBe(true);
      });
    } finally {
      vi.useRealTimers();
    }
    const patch = requests.find((entry) => entry.method === 'PATCH');
    // 09:30 in Berlin in February is 08:30 UTC.
    expect(patch?.body).toEqual({ sendAt: '2027-02-10T08:30:00Z' });
    await waitFor(() => {
      expect(screen.queryByText(/Not sent/)).not.toBeInTheDocument();
    });
  });

  it('ChangeTime_TooSoon_IsRefusedBeforeAnyRequest', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Change time/ }));
    const input = await screen.findByLabelText('Send at');
    fireEvent.change(input, { target: { value: '2020-01-01T09:00' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Choose a time at least 1 minute from now.')).toBeInTheDocument();
    expect(requests.some((entry) => entry.method === 'PATCH')).toBe(false);
  });

  it('ChangeTime_WhenTheServerRefusesTheTime_ShowsTheTimeTextInTheDialog', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Change time/ }));
    const input = await screen.findByLabelText('Send at');
    const later = new Date(Date.now() + 5 * 86_400_000);
    const pad = (value: number) => String(value).padStart(2, '0');
    fireEvent.change(input, {
      target: {
        value: `${String(later.getFullYear())}-${pad(later.getMonth() + 1)}-${pad(later.getDate())}T12:00`,
      },
    });
    failNext = { status: 400, code: 'messaging.scheduled_invalid', reason: 'send_at.range' };
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/This time cannot be scheduled/)).toBeInTheDocument();
  });

  it('Edit_Text_PatchesTheTextAndKeepsTheTime', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    fireEvent.click(within(rowOf('Text of s-1')).getByRole('button', { name: /Edit/ }));
    const field = await screen.findByRole<HTMLElement & { __lexicalEditor?: LexicalEditor }>('textbox', {
      name: 'Edit message',
    });
    const editor = field.__lexicalEditor as LexicalEditor;
    act(() => {
      editor.update(
        () => {
          $writeBlocks([{ type: 'paragraph', children: [{ type: 'text', text: 'New words' }] }]);
        },
        { discrete: true },
      );
    });
    expect(editor.read($readBlocks)).toHaveLength(1);
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(requests.find((entry) => entry.method === 'PATCH')?.body).toEqual({ text: 'New words' });
    });
    expect(await screen.findByText('New words')).toBeInTheDocument();
  });

  it('Failed_Draft_ShowsTheStateWithItsReason', async () => {
    stored = [
      item('s-1', {
        status: 'failed',
        failureCode: 'not_an_organization_member',
        failedAt: '2027-01-30T08:00:00Z',
      }),
      item('s-2', {
        status: 'failed',
        failureCode: 'message_invalid.text.length',
        failedAt: '2027-01-30T08:00:00Z',
      }),
    ];
    renderView();
    await screen.findByText('Text of s-1');
    expect(failedOf(rowOf('Text of s-1'))).toHaveTextContent('You no longer have access');
    expect(failedOf(rowOf('Text of s-2'))).toHaveTextContent('The message was refused');
  });

  it('Live_ScheduledChanged_IsAnInvalidationOfTheListKey', async () => {
    renderView();
    await screen.findByText('Text of s-1');
    stored = [item('s-9', { text: 'From another device' })];
    await queryClient.invalidateQueries({ queryKey: scheduledKey('org-1') });
    expect(await screen.findByText('From another device')).toBeInTheDocument();
  });

  it('Accessibility_ListWithAFailedDraft_HasNoViolations', async () => {
    stored = [
      item('s-1', { status: 'failed', failureCode: 'delivery_failed', failedAt: '2027-01-30T08:00:00Z' }),
      item('s-2'),
    ];
    const { container } = renderView();
    await screen.findByText('Text of s-1');
    const result = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations).toEqual([]);
  });
});
