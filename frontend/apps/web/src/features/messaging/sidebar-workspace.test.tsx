import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { delay, http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient } from '@/testing/fakes';
import { createMessagingApi, MessagingApiContext } from './api';
import { preloadWorkspaceModules } from './preload-for-tests';
import { RealtimeContext } from './realtime-context';
import { forgetSeqs } from './seq-memory';
import { Workspace } from './workspace';

// The personal sidebar inside the workspace: sections and prefs from the cell, changes with undo, and live events.

const flags = vi.hoisted(() => ({ prefs: true }));
vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get sidebarPrefsEnabled() {
        return flags.prefs;
      },
    },
  };
});

const CELL = 'https://cell.example.test';
const ORG = 'org-1';
const OTHER = '00000000-0000-4000-8000-000000000002';
const server = setupServer();
const noPrefs = { starred: false, muted: false, mutedUntil: null, hidden: false, sectionId: null };
const GENERAL = {
  id: 'c-general',
  name: 'general',
  createdAt: '2026-11-20T09:00:00Z',
  kind: 'public_channel',
  prefs: noPrefs,
};
const RANDOM = {
  id: 'c-random',
  name: 'random',
  createdAt: '2026-11-20T09:05:00Z',
  kind: 'public_channel',
  prefs: noPrefs,
};
const section = (id: string, name: string, position: number) => ({
  id,
  kind: 'custom',
  name,
  position,
  collapsed: false,
  show: 'all',
  sort: 'recent',
  maxItems: null,
});
const BUILT_IN = [
  {
    id: 'channels',
    kind: 'channels',
    name: null,
    position: 0,
    collapsed: false,
    show: 'all',
    sort: 'recent',
    maxItems: null,
  },
  {
    id: 'dms',
    kind: 'dms',
    name: null,
    position: 1,
    collapsed: false,
    show: 'all',
    sort: 'recent',
    maxItems: 5,
  },
];

let requested: string[] = [];
let prefsBodies: unknown[] = [];

beforeAll(async () => {
  server.listen({ onUnhandledFrame: 'error' });
  await preloadWorkspaceModules();
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
  requested = [];
  prefsBodies = [];
  flags.prefs = true;
  forgetSeqs();
});
afterAll(() => {
  server.close();
});

type Cell = { conversations?: unknown[]; sections?: unknown[] | (() => unknown[]); sectionsStatus?: number };

function serveCell({
  conversations = [GENERAL, RANDOM],
  sections = BUILT_IN,
  sectionsStatus = 200,
}: Cell = {}) {
  server.use(
    http.get(`${CELL}/api/v1/orgs/${ORG}/members`, () =>
      HttpResponse.json({
        members: [
          {
            accountId: '00000000-0000-4000-8000-000000000001',
            displayName: 'Alice Example',
            email: 'alice@example.test',
          },
          { accountId: OTHER, displayName: 'Veli Yılmaz', email: null },
        ],
        next: null,
      }),
    ),
    http.get(`${CELL}/api/v1/orgs/${ORG}/conversations`, ({ request }) => {
      requested.push(request.url);
      return HttpResponse.json({ items: conversations, next: null });
    }),
    http.get(`${CELL}/api/v1/orgs/${ORG}/channels`, () => HttpResponse.json({ channels: [], next: null })),
    http.get(`${CELL}/api/v1/orgs/${ORG}/conversations/:id`, ({ params }) =>
      HttpResponse.json({
        id: params.id,
        kind: 'public_channel',
        name: 'general',
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 2,
        ownerAccountId: null,
        role: 'member',
      }),
    ),
    http.get(`${CELL}/api/v1/orgs/${ORG}/conversations/:id/messages`, () =>
      HttpResponse.json({ items: [], next: null }),
    ),
    http.get(`${CELL}/api/v1/orgs/${ORG}/sidebar/sections`, ({ request }) => {
      requested.push(request.url);
      if (sectionsStatus !== 200) {
        return HttpResponse.json(
          {
            type: 'about:blank',
            title: 'x',
            status: sectionsStatus,
            code: 'messaging.sidebar_prefs_unavailable',
          },
          { status: sectionsStatus, headers: { 'Content-Type': 'application/problem+json' } },
        );
      }
      return HttpResponse.json({ items: typeof sections === 'function' ? sections() : sections });
    }),
  );
}

function servePrefs(answer: (body: Record<string, unknown>) => Response | Promise<Response>) {
  server.use(
    http.put(`${CELL}/api/v1/orgs/${ORG}/conversations/:id/prefs`, async ({ request }) => {
      const body = (await request.json()) as Record<string, unknown>;
      prefsBodies.push(body);
      return answer(body);
    }),
  );
}

function fakeRealtime() {
  const listeners = new Map<string, ((payload: never) => void)[]>();
  const client = {
    start: vi.fn(),
    stop: vi.fn(() => Promise.resolve()),
    subscribeOrganization: vi.fn(),
    unsubscribeOrganization: vi.fn(),
    subscribeConversation: vi.fn(),
    unsubscribeConversation: vi.fn(),
    watchPresence: vi.fn(),
    reportActivity: vi.fn(),
    typing: vi.fn(),
    on: (event: string, listener: (payload: never) => void) => {
      listeners.set(event, [...(listeners.get(event) ?? []), listener]);
      return () => undefined;
    },
    onStatus: () => () => undefined,
    status: (): ConnectionStatus => 'connected',
  };
  return {
    client: client as unknown as RealtimeClient,
    emit: <K extends RealtimeEventName>(event: K, payload: RealtimeEvents[K]) => {
      act(() => {
        for (const listener of listeners.get(event) ?? []) listener(payload as never);
      });
    },
  };
}

function renderWorkspace(live?: RealtimeClient) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <LocaleProvider locale="en">
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <MessagingApiContext.Provider
            value={(cell) => createMessagingApi(cell.url, () => Promise.resolve('cell-token'))}
          >
            <RealtimeContext.Provider value={live ? () => live : null}>
              <Workspace organization={{ id: ORG, name: 'Acme', cell: { id: 'a', url: CELL } }} />
            </RealtimeContext.Provider>
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
  return queryClient;
}

const row = (name: string) =>
  screen.findByRole('button', { name: (accessibleName) => accessibleName.startsWith(name) });

describe('Personal sidebar', () => {
  it('Sidebar_WithTheFlagOff_IsThePlainListAndMakesNoSidebarCall', async () => {
    flags.prefs = false;
    serveCell();
    renderWorkspace();

    await row('general');

    expect(screen.getByRole('button', { name: 'Channels options' })).toHaveAttribute('aria-disabled', 'true');
    expect(requested.some((url) => url.includes('/sidebar/'))).toBe(false);
  });

  it('Sidebar_WithSectionsFromTheCell_DrawsConversationsInTheirSections', async () => {
    serveCell({
      conversations: [GENERAL, { ...RANDOM, prefs: { ...noPrefs, sectionId: 's-atlas' } }],
      sections: [...BUILT_IN, section('s-atlas', 'Proje Atlas', 2)],
    });
    renderWorkspace();

    const atlas = await screen.findByRole('region', { name: 'Proje Atlas' });

    expect(await within(atlas).findByRole('button', { name: /^random/ })).toBeInTheDocument();
    expect(
      within(screen.getByRole('region', { name: 'Channels' })).queryByRole('button', { name: /^random/ }),
    ).toBeNull();
  });

  it('Sidebar_WhenTheCellHasTheFeatureOff_FallsBackToThePlainList', async () => {
    serveCell({ sectionsStatus: 404 });
    renderWorkspace();

    await row('general');
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Channels options' })).toHaveAttribute(
        'aria-disabled',
        'true',
      );
    });
  });

  it('Star_FromTheRowMenu_ShowsTheStarAtOnceAndSendsThePrefs', async () => {
    serveCell();
    let finish: () => void = () => undefined;
    servePrefs(async (body) => {
      await new Promise<void>((resolve) => (finish = resolve));
      return HttpResponse.json({ ...noPrefs, ...body });
    });
    renderWorkspace();
    const general = await row('general');
    fireEvent.focus(general);

    fireEvent.keyDown(screen.getByRole('button', { name: 'Options for general' }), { key: 'ArrowDown' });
    fireEvent.keyDown(screen.getByRole('menuitem', { name: 'Star' }), { key: 'Enter' });

    expect(await within(await row('general')).findByText('Starred')).toBeInTheDocument();
    await waitFor(() => {
      expect(prefsBodies).toEqual([{ starred: true }]);
    });
    finish();
  });

  it('Star_WhenTheServerRefuses_TakesTheStarBackAndSaysSo', async () => {
    serveCell();
    servePrefs(async () => {
      await delay(10);
      return HttpResponse.json(
        { type: 'about:blank', title: 'x', status: 400, code: 'messaging.prefs_invalid', reason: 'starred' },
        { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
      );
    });
    renderWorkspace();
    fireEvent.focus(await row('general'));

    fireEvent.keyDown(screen.getByRole('button', { name: 'Options for general' }), { key: 'ArrowDown' });
    fireEvent.keyDown(screen.getByRole('menuitem', { name: 'Star' }), { key: 'Enter' });

    expect(await screen.findByText('This change could not be saved.')).toBeInTheDocument();
    expect(within(await row('general')).queryByText('Starred')).not.toBeInTheDocument();
  });
});

describe('Live events', () => {
  const ownId = '00000000-0000-4000-8000-000000000001';

  it('ConversationPrefsChanged_FromAnotherDevice_MutesTheRow', async () => {
    serveCell();
    const live = fakeRealtime();
    renderWorkspace(live.client);
    await row('general');

    live.emit('ConversationPrefsChanged', {
      orgId: ORG,
      accountId: ownId,
      conversationId: RANDOM.id,
      prefs: { ...noPrefs, muted: true, mutedUntil: 'forever' },
      epoch: null,
    });

    expect(await within(await row('random')).findByText('Muted')).toBeInTheDocument();
  });

  it('ConversationPrefsChanged_ForAConversationNotInTheList_ReadsTheListAgain', async () => {
    serveCell();
    const live = fakeRealtime();
    renderWorkspace(live.client);
    await row('general');
    const reads = () => requested.filter((url) => url.includes('/conversations?')).length;
    const before = reads();

    live.emit('ConversationPrefsChanged', {
      orgId: ORG,
      accountId: ownId,
      conversationId: 'c-unknown',
      prefs: noPrefs,
      epoch: null,
    });

    await waitFor(() => {
      expect(reads()).toBeGreaterThan(before);
    });
  });

  it('SidebarSectionsChanged_FromAnotherDevice_ReadsTheSectionsAgain', async () => {
    let sections: unknown[] = BUILT_IN;
    serveCell({ sections: () => sections });
    const live = fakeRealtime();
    renderWorkspace(live.client);
    await row('general');
    expect(screen.queryByRole('region', { name: 'Proje Atlas' })).not.toBeInTheDocument();

    sections = [...BUILT_IN, section('s-atlas', 'Proje Atlas', 2)];
    live.emit('SidebarSectionsChanged', { orgId: ORG, accountId: ownId });

    expect(await screen.findByRole('region', { name: 'Proje Atlas' })).toBeInTheDocument();
  });

  it('ConversationPrefsChanged_HidingOnAnotherDevice_RemovesTheRowAndANewerMessageBringsItBack', async () => {
    serveCell();
    const live = fakeRealtime();
    renderWorkspace(live.client);
    await row('general');
    await row('random');

    live.emit('ConversationPrefsChanged', {
      orgId: ORG,
      accountId: ownId,
      conversationId: RANDOM.id,
      prefs: { ...noPrefs, hidden: true },
      epoch: null,
    });
    await waitFor(() => {
      expect(screen.queryByRole('button', { name: /^random/ })).not.toBeInTheDocument();
    });

    live.emit('MessagePosted.v2', {
      orgId: ORG,
      conversationId: RANDOM.id,
      changeSeq: 0,
      epoch: 'e1',
      message: {
        id: 'm-1',
        seq: 1,
        clientMessageId: 'c-1',
        authorAccountId: OTHER,
        text: 'hello',
        createdAt: '2026-11-22T10:00:00Z',
      },
    });

    expect(await row('random')).toBeInTheDocument();
  });

  it('MessagePosted_InAnotherChannel_MovesItToTheTopOfRecentActivity', async () => {
    serveCell();
    const live = fakeRealtime();
    renderWorkspace(live.client);
    await row('general');
    const names = () =>
      within(screen.getByRole('region', { name: 'Channels' }))
        .getAllByRole('button')
        .map((button) => /^#?(general|random)/.exec(button.textContent)?.[1])
        .filter(Boolean);
    expect(names()).toEqual(['general', 'random']);

    live.emit('MessagePosted.v2', {
      orgId: ORG,
      conversationId: RANDOM.id,
      changeSeq: 0,
      epoch: 'e1',
      message: {
        id: 'm-9',
        seq: 9,
        clientMessageId: 'c-9',
        authorAccountId: OTHER,
        text: 'hi',
        createdAt: '2026-12-05T10:00:00Z',
      },
    });

    await waitFor(() => {
      expect(names()).toEqual(['random', 'general']);
    });
  });

  it('SectionDeletedElsewhere_ClearsTheSectionOfItsConversations', async () => {
    let sections: unknown[] = [...BUILT_IN, section('s-atlas', 'Proje Atlas', 2)];
    serveCell({
      conversations: [GENERAL, { ...RANDOM, prefs: { ...noPrefs, sectionId: 's-atlas' } }],
      sections: () => sections,
    });
    const live = fakeRealtime();
    renderWorkspace(live.client);
    await screen.findByRole('region', { name: 'Proje Atlas' });

    sections = BUILT_IN;
    live.emit('SidebarSectionsChanged', { orgId: ORG, accountId: ownId });

    await waitFor(() => {
      expect(screen.queryByRole('region', { name: 'Proje Atlas' })).not.toBeInTheDocument();
    });
    expect(
      within(screen.getByRole('region', { name: 'Channels' })).getByRole('button', { name: /^random/ }),
    ).toBeInTheDocument();
  });
});
