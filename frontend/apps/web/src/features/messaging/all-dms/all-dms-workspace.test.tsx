import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Channel, type MessagingApi } from '../api';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import { Workspace } from '../workspace';

const flags = vi.hoisted(() => ({ prefs: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      dmsEnabled: true,
      readStateEnabled: true,
      get sidebarPrefsEnabled() {
        return flags.prefs;
      },
    },
  };
});

const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const VELI_ID = '00000000-0000-4000-8000-000000000002';
const DM: Channel = {
  id: 'c-dm',
  name: '',
  kind: 'dm',
  createdAt: '2026-11-20T09:00:00Z',
  participantAccountIds: [VELI_ID],
};

function fakeApi() {
  const listConversations = vi.fn<MessagingApi['listConversations']>((_org, _after, _signal, options) =>
    Promise.resolve({
      conversations: options?.filter === 'starred' ? [] : options?.kind === 'direct' ? [DM] : [GENERAL, DM],
      next: null,
    }),
  );
  const api = {
    listConversations,
    browseChannels: () => Promise.resolve({ channels: [GENERAL], next: null }),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: conversationId === DM.id ? ('dm' as const) : ('public_channel' as const),
        name: conversationId === DM.id ? null : GENERAL.name,
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 2,
        ownerAccountId: null,
        role: 'member' as const,
      }),
    listConversationMembers: () => Promise.resolve({ members: [], next: null }),
    listMyPermissions: () => Promise.resolve([]),
    listMessages: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    listFollowedThreads: vi.fn(() => Promise.resolve({ threads: [], next: null })),
    putReadState: vi.fn(),
    getSeen: vi.fn(() => Promise.resolve({})),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    ...noSyncApi,
    listMembers: () =>
      Promise.resolve({
        members: [
          {
            accountId: '00000000-0000-4000-8000-000000000001',
            displayName: 'Alice Example',
            email: 'alice@example.test',
          },
          { accountId: VELI_ID, displayName: 'Veli Yilmaz', email: null },
        ],
        next: null,
      }),
  } as unknown as MessagingApi;
  return { api, listConversations };
}

/** The events the workspace subscribed to, so a test can send one. */
const listeners = new Map<string, ((payload: never) => void)[]>();
const emit = (event: string, payload: unknown) => {
  act(() => {
    for (const listener of listeners.get(event) ?? []) listener(payload as never);
  });
};

function renderWorkspace(api: MessagingApi) {
  listeners.clear();
  const realtime = {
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
    status: () => 'connected',
  } as unknown as RealtimeClient;
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <LocaleProvider locale="en">
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <MessagingApiContext.Provider value={() => api}>
            <RealtimeContext.Provider value={() => realtime}>
              <Workspace
                organization={{
                  id: 'org-1',
                  name: 'Acme',
                  cell: { id: 'a', url: 'https://cell.example.test' },
                }}
              />
            </RealtimeContext.Provider>
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
}

beforeAll(async () => {
  await preloadWorkspaceModules();
  await import('./all-dms-view');
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 56 },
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

beforeEach(() => {
  flags.prefs = true;
});

afterEach(() => {
  cleanup();
});

describe('All DMs in the workspace', () => {
  it('Sidebar_SidebarPrefsFlagOff_HasNoAllDmsEntry', async () => {
    flags.prefs = false;
    const { api } = fakeApi();
    renderWorkspace(api);
    await screen.findByRole('button', { name: /^Veli Yilmaz/ });
    expect(screen.queryByRole('button', { name: 'All DMs' })).toBeNull();
  });

  it('AllDms_EntryPressed_ListsDirectMessagesAndOpensOne', async () => {
    const { api, listConversations } = fakeApi();
    renderWorkspace(api);
    fireEvent.click(await screen.findByRole('button', { name: 'All DMs' }));
    await waitFor(() => {
      expect(document.querySelector('.bm-alldms')).not.toBeNull();
    });
    expect(screen.getByRole('button', { name: 'All DMs' }).getAttribute('aria-current')).toBe('true');
    const rows = await waitFor(() => {
      const found = document.querySelectorAll('.bm-alldms__open');
      expect(found.length).toBe(1);
      return found;
    });
    expect(rows[0]?.textContent).toContain('Veli Yilmaz');
    fireEvent.click(screen.getByRole('button', { name: 'Starred' }));
    await waitFor(() => {
      expect(listConversations.mock.calls.at(-1)?.[3]).toEqual({ kind: 'direct', filter: 'starred' });
    });
    fireEvent.click(screen.getByRole('button', { name: 'All' }));
    fireEvent.click(await screen.findByText('Veli Yilmaz', { selector: '.bm-alldms__name' }));
    await waitFor(() => {
      expect(document.querySelector('.bm-alldms')).toBeNull();
    });
    expect(screen.getByRole('button', { name: /^Veli Yilmaz/ }).getAttribute('aria-current')).toBe('true');
  });

  it('AllDms_LiveChangesToADm_ReadTheOpenListAgainOnceAfterAPause', async () => {
    const { api, listConversations } = fakeApi();
    renderWorkspace(api);
    fireEvent.click(await screen.findByRole('button', { name: 'All DMs' }));
    await waitFor(() => {
      expect(document.querySelectorAll('.bm-alldms__open').length).toBe(1);
    });
    const directReads = () =>
      listConversations.mock.calls.filter((call) => call[3]?.kind === 'direct').length;
    const before = directReads();
    // A burst of live changes to the DM (a prefs change on another device, a membership event) is one read.
    const prefs = { starred: true, muted: false, mutedUntil: null, hidden: false, sectionId: null };
    emit('ConversationPrefsChanged', { orgId: 'org-1', accountId: 'a', conversationId: DM.id, prefs });
    emit('MembershipChanged', { orgId: 'org-1', conversationId: DM.id, change: 'added' });
    emit('ConversationPrefsChanged', { orgId: 'org-1', accountId: 'a', conversationId: DM.id, prefs });
    expect(directReads()).toBe(before);
    await waitFor(() => {
      expect(directReads()).toBe(before + 1);
    });
    await new Promise((resolve) => setTimeout(resolve, 1000));
    expect(directReads()).toBe(before + 1);
  });

  it('AllDms_MarkAllRead_ReadsTheOpenListsAgain', async () => {
    const { api, listConversations } = fakeApi();
    renderWorkspace(api);
    fireEvent.click(await screen.findByRole('button', { name: 'All DMs' }));
    await waitFor(() => {
      expect(document.querySelectorAll('.bm-alldms__open').length).toBe(1);
    });
    const directReads = () =>
      listConversations.mock.calls.filter((call) => call[3]?.kind === 'direct').length;
    const before = directReads();
    emit('ReadStatesReset', { orgId: 'org-1' });
    await waitFor(() => {
      expect(directReads()).toBe(before + 1);
    });
  });
});
