import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import { createMessagingApi } from '../api';
import { AllDmsView } from './all-dms-view';

// The screen against a cell served by MSW: the real client builds the request and reads the list preview.

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return { config: { ...original.config, readStateEnabled: true } };
});

const CELL = 'https://cell.example.test';
const URL_LIST = `${CELL}/api/v1/orgs/org-1/conversations`;
const OWN = 'a-own';
const requests: URL[] = [];

const item = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  kind: 'dm',
  name: null,
  createdAt: '2026-11-20T09:00:00Z',
  participantAccountIds: ['a-veli'],
  prefs: { starred: false, muted: false, mutedUntil: null, hidden: false, sectionId: null },
  ...extra,
});

const server = setupServer(
  http.get(URL_LIST, ({ request }) => {
    const url = new URL(request.url);
    requests.push(url);
    if (url.searchParams.get('after') === 'p2') {
      return HttpResponse.json({ items: [item('c-3', { participantAccountIds: ['a-zeynep'] })], next: null });
    }
    if (url.searchParams.get('q') === 'zey') {
      return HttpResponse.json({ items: [item('c-3', { participantAccountIds: ['a-zeynep'] })], next: null });
    }
    return HttpResponse.json({
      items: [
        item('c-1', {
          lastMessageAt: '2026-12-05T10:05:00Z',
          preview: { messageId: 'm1', authorAccountId: OWN, text: 'Hello there' },
        }),
        item('c-2', { participantAccountIds: ['a-mert'] }),
      ],
      next: 'p2',
    });
  }),
);

beforeAll(() => {
  server.listen({ onUnhandledFrame: 'error' });
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 60 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-alldms__scroll') ? 400 : 0;
      },
    },
  });
});

afterEach(() => {
  cleanup();
  requests.length = 0;
});

afterAll(() => {
  server.close();
});

const NAMES = new Map([
  [OWN, 'Alice Example'],
  ['a-veli', 'Veli Yilmaz'],
  ['a-mert', 'Mert Sahin'],
  ['a-zeynep', 'Zeynep Arslan'],
]);

function renderView() {
  const api = createMessagingApi(CELL, () => Promise.resolve('cell-token'));
  return render(
    <LocaleProvider locale="en">
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <AllDmsView
          api={api}
          orgId="org-1"
          locale="en"
          titleOf={(conversation) => NAMES.get(conversation.participantAccountIds?.[0] ?? '') ?? '?'}
          ownAccountId={OWN}
          authorName={(id) => NAMES.get(id)}
          isNameKnown={(id) => NAMES.has(id)}
          onNeedNames={vi.fn()}
          onOpen={vi.fn()}
          onNew={vi.fn()}
        />
      </QueryClientProvider>
    </LocaleProvider>,
  );
}

describe('AllDmsView against a cell', () => {
  it('Load_FirstPage_AsksForDirectConversationsAndShowsPreviewAndTime', async () => {
    renderView();
    const first = await screen.findByRole('button', { name: /^Veli Yilmaz/ });
    expect(first.textContent).toContain('You: Hello there');
    expect(first.querySelector('time')?.getAttribute('datetime')).toBe('2026-12-05T10:05:00Z');
    expect(requests[0]?.searchParams.get('kind')).toBe('direct');
    expect(requests[0]?.searchParams.get('limit')).toBe('50');
    expect(requests[0]?.searchParams.has('filter')).toBe(false);
  });

  it('Paging_NextPage_SendsTheCursorAndKeepsKindAndFilter', async () => {
    renderView();
    await screen.findByRole('button', { name: /^Zeynep Arslan/ });
    expect(requests.map((url) => url.searchParams.get('after'))).toEqual([null, 'p2']);
    expect(requests[1]?.searchParams.get('kind')).toBe('direct');
  });

  it('Search_Typed_SendsQAlongsideKind', async () => {
    renderView();
    await screen.findByRole('button', { name: /^Veli Yilmaz/ });
    fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'zey' } });
    await waitFor(() => {
      expect(requests.some((url) => url.searchParams.get('q') === 'zey')).toBe(true);
    });
    const search = requests.find((url) => url.searchParams.get('q') === 'zey');
    expect(search?.searchParams.get('kind')).toBe('direct');
    expect(await screen.findByRole('button', { name: /^Zeynep Arslan/ })).toBeTruthy();
  });
});
