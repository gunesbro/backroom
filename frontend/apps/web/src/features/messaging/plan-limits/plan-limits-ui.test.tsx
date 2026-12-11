import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import type { Locale } from '@backroom/i18n';
import type { RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { AllDmsView } from '../all-dms/all-dms-view';
import {
  MessagingApiContext,
  type Channel,
  type FollowedThread,
  type Message,
  type MessagingApi,
} from '../api';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import { forgetSeqs } from '../seq-memory';
import { ThreadsView } from '../threads-view';
import { Workspace } from '../workspace';
import { clearBoundaryTimers } from './boundary-event';

// Plan limits in the web app (Phase 2 step 20, part C): the notice at the boundary, the placeholders for hidden
// originals and roots, "no visible messages" in the lists, and the refresh that follows `HistoryBoundaryChanged`.

const flags = vi.hoisted(() => ({ planLimits: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      dmsEnabled: true,
      threadsEnabled: true,
      get planLimitsEnabled() {
        return flags.planLimits;
      },
    },
  };
});

const OWN_ID = '00000000-0000-4000-8000-000000000001';
const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const BOUNDARY = { visibleFrom: '2026-11-27T10:00:00Z', visibleFromSeq: 2, reason: 'plan' };

const message = (seq: number, extra: Partial<Message> = {}): Message => ({
  id: `m-${String(seq)}`,
  seq,
  versionSeq: seq,
  clientMessageId: `client-${String(seq)}`,
  authorAccountId: OWN_ID,
  text: `message ${String(seq)}`,
  createdAt: '2026-11-28T10:00:00Z',
  ...extra,
});

type Page = Awaited<ReturnType<MessagingApi['listMessages']>>;

function fakeApi(page: Page, days: number | null = 14) {
  const planLimits = {
    get: vi.fn(() => Promise.resolve({ visibleHistoryDays: days, fileQuotaBytes: null })),
  };
  const listMessages = vi.fn(() => Promise.resolve(page));
  const api = {
    planLimits,
    listConversations: () => Promise.resolve({ conversations: [GENERAL], next: null }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL], next: null }),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: 'public_channel' as const,
        name: GENERAL.name,
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 2,
        ownerAccountId: null,
        role: 'member' as const,
      }),
    listConversationMembers: () => Promise.resolve({ members: [], next: null }),
    listMyPermissions: () => Promise.resolve([]),
    listMessages,
    listFollowedThreads: vi.fn(() => Promise.resolve({ threads: [], next: null })),
    putReadState: vi.fn(),
    getSeen: vi.fn(() => Promise.resolve({})),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    sendMessage: vi.fn(),
    ...noSyncApi,
    listMembers: () =>
      Promise.resolve({
        members: [{ accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' }],
        next: null,
      }),
  } as unknown as MessagingApi;
  return { api, planLimits, listMessages };
}

const listeners = new Map<string, ((payload: never) => void)[]>();
const emit = (event: string, payload: unknown) => {
  act(() => {
    for (const listener of listeners.get(event) ?? []) listener(payload as never);
  });
};

function renderWorkspace(api: MessagingApi, locale: Locale = 'en') {
  forgetSeqs();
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
    <LocaleProvider locale={locale}>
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
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 56 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        const scrolls = this.getAttribute('role') === 'feed' || this.className.includes('__scroll');
        return scrolls ? 400 : 0;
      },
    },
  });
});

beforeEach(() => {
  flags.planLimits = true;
});

afterEach(() => {
  cleanup();
  clearBoundaryTimers();
  vi.restoreAllMocks();
});

const atBoundary = (): Page => ({
  messages: [message(3), message(2)],
  next: null,
  epoch: 'e1',
  historyBoundary: BOUNDARY,
  historyBoundaryReached: true,
});

describe('The notice at the boundary', () => {
  it('Render_PageReachedTheBoundary_ShowsTheNoticeWithTheOrganizationsDays', async () => {
    const { api, planLimits } = fakeApi(atBoundary());
    renderWorkspace(api);

    expect(
      await screen.findByText('On the free plan, messages from the last 14 days are visible'),
    ).toBeVisible();
    expect(planLimits.get).toHaveBeenCalledTimes(1);
  });

  it('Render_InTurkish_UsesTheContractText', async () => {
    renderWorkspace(fakeApi(atBoundary()).api, 'tr');

    expect(await screen.findByText('Ücretsiz planda son 14 günün mesajları görünür')).toBeVisible();
  });

  it('Render_TheDaysAreNotKnown_ShowsTheNoticeWithoutANumber', async () => {
    const { api, planLimits } = fakeApi(atBoundary());
    planLimits.get.mockRejectedValue(new Error('offline'));
    renderWorkspace(api);

    expect(await screen.findByText('On the free plan, older messages are not visible')).toBeVisible();
  });

  it('Render_NoBoundaryReached_ShowsNoNoticeAndAsksForNoLimits', async () => {
    const { api, planLimits } = fakeApi({ messages: [message(3), message(2)], next: null, epoch: 'e1' });
    renderWorkspace(api);
    await screen.findByText('message 3');

    expect(screen.queryByText(/On the free plan/u)).not.toBeInTheDocument();
    expect(planLimits.get).not.toHaveBeenCalled();
  });

  it('Render_WithTheFlagOff_ShowsNothingAndMakesNoLimitsCall', async () => {
    flags.planLimits = false;
    const { api, planLimits } = fakeApi(atBoundary());
    renderWorkspace(api);
    await screen.findByText('message 3');

    expect(screen.queryByText(/On the free plan/u)).not.toBeInTheDocument();
    expect(planLimits.get).not.toHaveBeenCalled();
  });

  it('Render_TheNotice_IsPlainReadableTextThatDoesNotTakeTheFocusOrAnnounceItself', async () => {
    renderWorkspace(fakeApi(atBoundary()).api);
    const notice = await screen.findByTestId('history-boundary-notice');

    expect(notice.closest('[role="feed"]')).not.toBeNull();
    expect(notice.hasAttribute('role')).toBe(false);
    expect(notice.closest('[aria-live]')).toBeNull();
    expect(notice).not.toHaveFocus();
    expect(document.activeElement).not.toBe(notice);
    const result = await axe.run(notice.parentElement ?? notice, { rules: { region: { enabled: false } } });
    expect(result.violations).toEqual([]);
  });
});

describe('Hidden originals', () => {
  it('Render_ForwardedCopyOfAHiddenOriginal_ShowsThePlaceholderAndNothingElse', async () => {
    const copy = message(3, {
      text: 'FYI',
      forward: { source: { kind: 'dm' }, deleted: false, hidden: true },
    });
    renderWorkspace(fakeApi({ messages: [copy], next: null, epoch: 'e1' }).api);

    expect(await screen.findByText('This message is not visible on the current plan')).toBeVisible();
    // The forwarder's own note stays; nothing of the original and no way to it.
    expect(screen.getByText('FYI')).toBeVisible();
    expect(screen.queryByRole('button', { name: /original/iu })).not.toBeInTheDocument();
    expect(screen.queryByText('Forwarded')).not.toBeInTheDocument();
  });

  it('Render_HiddenCopyInTurkish_UsesTheContractText', async () => {
    const copy = message(3, { text: '', forward: { source: { kind: 'dm' }, deleted: false, hidden: true } });
    renderWorkspace(fakeApi({ messages: [copy], next: null, epoch: 'e1' }).api, 'tr');

    expect(await screen.findByText('Bu mesaj mevcut planda görünmüyor')).toBeVisible();
  });

  it('Render_WithTheFlagOff_DoesNotDrawThePlaceholder', async () => {
    flags.planLimits = false;
    const copy = message(3, { forward: { source: { kind: 'dm' }, deleted: false, hidden: true } });
    renderWorkspace(fakeApi({ messages: [copy], next: null, epoch: 'e1' }).api);
    await screen.findByText('message 3');

    expect(screen.queryByText('This message is not visible on the current plan')).not.toBeInTheDocument();
  });
});

describe('Lists', () => {
  const dm = (extra: Partial<Channel>): Channel => ({
    id: 'c-veli',
    name: '',
    kind: 'dm',
    createdAt: '2026-11-20T09:00:00Z',
    participantAccountIds: ['a-veli'],
    ...extra,
  });

  function renderAllDms(conversation: Channel, locale: Locale = 'en') {
    const api = {
      listConversations: () => Promise.resolve({ conversations: [conversation], next: null }),
    } as unknown as MessagingApi;
    return render(
      <LocaleProvider locale={locale}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <AllDmsView
            api={api}
            orgId="org-1"
            locale={locale}
            titleOf={() => 'Veli Yılmaz'}
            ownAccountId={OWN_ID}
            authorName={() => 'Veli Yılmaz'}
            isNameKnown={() => true}
            onNeedNames={vi.fn()}
            onOpen={vi.fn()}
            onNew={vi.fn()}
          />
        </QueryClientProvider>
      </LocaleProvider>,
    );
  }

  it('AllDms_ListSaidNoVisibleMessages_ShowsTheRowText', async () => {
    renderAllDms(dm({ noVisibleMessages: true }));

    expect(await screen.findByText('No visible messages')).toBeVisible();
  });

  it('AllDms_SyncShowsTheNewestBelowTheBoundary_ShowsTheRowTextInTurkish', async () => {
    renderAllDms(dm({ lastMessageSeq: 4, historyBoundary: { ...BOUNDARY, visibleFromSeq: 5 } }), 'tr');

    expect(await screen.findByText('Görünür mesaj yok')).toBeVisible();
  });

  it('AllDms_ConversationWithoutAnyMessage_ShowsNoText', async () => {
    renderAllDms(dm({ lastMessageSeq: 0 }));
    await screen.findByRole('button', { name: /Veli/u });

    expect(screen.queryByText('No visible messages')).not.toBeInTheDocument();
  });

  it('AllDms_WithTheFlagOff_ShowsNoText', async () => {
    flags.planLimits = false;
    renderAllDms(dm({ noVisibleMessages: true }));
    await screen.findByRole('button', { name: /Veli/u });

    expect(screen.queryByText('No visible messages')).not.toBeInTheDocument();
  });

  it('Threads_RootHidden_ShowsThePlaceholderAndDoesNotReadTheRoot', async () => {
    const thread: FollowedThread = {
      threadId: 't-1',
      conversationId: GENERAL.id,
      rootMessageId: 'm-root',
      replyCount: 2,
      lastReplyAt: '2026-11-28T10:00:00Z',
      readState: { lastReadSeq: 0, version: 0, unreadCount: 0 },
      rootHidden: true,
    };
    const listMessages = vi.fn();
    const api = {
      listFollowedThreads: () => Promise.resolve({ threads: [thread], next: null }),
      listMessages,
    } as unknown as MessagingApi;
    render(
      <LocaleProvider locale="en">
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <ThreadsView
            api={api}
            orgId="org-1"
            conversation={() => GENERAL}
            titleOf={(conversation) => conversation.name}
            authorName={() => 'Alice'}
            locale="en"
            onOpen={vi.fn()}
          />
        </QueryClientProvider>
      </LocaleProvider>,
    );

    expect(await screen.findByText('This message is not visible on the current plan')).toBeVisible();
    expect(listMessages).not.toHaveBeenCalled();
  });
});

describe('Reading position', () => {
  it('Notice_AppearsWhileTheReaderIsScrolledUp_KeepsWhatTheyReadWhereItWas', async () => {
    vi.spyOn(Math, 'random').mockReturnValue(0);
    const { api, listMessages } = fakeApi({ messages: [message(3), message(2)], next: null, epoch: 'e1' });
    renderWorkspace(api);
    await screen.findByText('message 3');
    const log = document.querySelector<HTMLElement>('[role="feed"]');
    const rows = log?.querySelector<HTMLElement>('.bm-rows');
    if (!log || !rows) throw new Error('no log');
    // The note is 72 px tall (with its margins) above the rows while it is shown.
    Object.defineProperty(rows, 'offsetTop', {
      configurable: true,
      get: () => (document.querySelector('[data-testid="history-boundary-notice"]') ? 72 : 0),
    });
    Object.defineProperty(log, 'scrollHeight', { configurable: true, get: () => 2000 });
    log.scrollTop = 100;
    fireEvent.scroll(log);
    listMessages.mockResolvedValue(atBoundary());

    emit('HistoryBoundaryChanged', { orgId: 'org-1', visibleFrom: '2026-11-28T00:00:00Z' });

    await screen.findByTestId('history-boundary-notice');
    await waitFor(() => {
      expect(log.scrollTop).toBe(172);
    });
    // The rows are drawn from where they start now, so the first one stays where the reader had it.
    expect(rows.querySelector('li')?.style.transform).toMatch(/translateY\(\d+px\)/u);
  });
});

describe('The thread panel', () => {
  it('Open_ThreadWhoseRootTheListMarkedHidden_ShowsThePlaceholderInsteadOfTheRoot', async () => {
    const thread: FollowedThread = {
      threadId: 't-1',
      conversationId: GENERAL.id,
      rootMessageId: 'm-root',
      replyCount: 2,
      lastReplyAt: '2026-11-28T10:00:00Z',
      readState: { lastReadSeq: 0, version: 0, unreadCount: 0 },
      rootHidden: true,
    };
    const { api, listMessages } = fakeApi({
      messages: [message(3, { kind: 'text' })],
      next: null,
      epoch: 'e1',
    });
    api.listFollowedThreads = vi.fn(() => Promise.resolve({ threads: [thread], next: null }));
    const read = listMessages as unknown as Mock<
      (org: string, conversation: string, cursor: unknown) => Promise<unknown>
    >;
    read.mockImplementation((_org, _conversation, cursor) =>
      cursor && typeof cursor === 'object' && 'around' in cursor
        ? Promise.reject(new ApiError(404, 'messaging.message_not_found'))
        : Promise.resolve({ messages: [message(3, { kind: 'text' })], next: null, epoch: 'e1' }),
    );
    renderWorkspace(api);
    await screen.findByText('message 3');
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /^Threads/u })).not.toHaveAttribute('aria-disabled');
    });
    fireEvent.click(screen.getByRole('button', { name: /^Threads/u }));
    fireEvent.click(await screen.findByText('This message is not visible on the current plan'));

    const panel = await screen.findByRole('complementary');
    expect(await within(panel).findByText('This message is not visible on the current plan')).toBeVisible();
    expect(within(panel).queryByRole('textbox')).not.toBeInTheDocument();
  });
});

describe('HistoryBoundaryChanged', () => {
  it('Event_ForTheOrganization_ReadsTheHistoryAndTheLimitsAgainAfterTheWait', async () => {
    vi.spyOn(Math, 'random').mockReturnValue(0);
    const { api, planLimits, listMessages } = fakeApi(atBoundary());
    renderWorkspace(api);
    await screen.findByTestId('history-boundary-notice');
    const reads = listMessages.mock.calls.length;
    const limitReads = planLimits.get.mock.calls.length;

    emit('HistoryBoundaryChanged', { orgId: 'org-1', visibleFrom: '2026-11-28T00:00:00Z' });

    await waitFor(() => {
      expect(listMessages.mock.calls.length).toBeGreaterThan(reads);
      expect(planLimits.get.mock.calls.length).toBeGreaterThan(limitReads);
    });
  });

  it('Event_ForAnotherOrganizationOrWithTheFlagOff_ChangesNothing', async () => {
    vi.spyOn(Math, 'random').mockReturnValue(0);
    const { api, listMessages } = fakeApi(atBoundary());
    renderWorkspace(api);
    await screen.findByTestId('history-boundary-notice');
    const reads = listMessages.mock.calls.length;

    emit('HistoryBoundaryChanged', { orgId: 'org-other', visibleFrom: null });
    flags.planLimits = false;
    emit('HistoryBoundaryChanged', { orgId: 'org-1', visibleFrom: null });
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(listMessages.mock.calls.length).toBe(reads);
  });
});
