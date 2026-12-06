import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ConnectionStatus, RealtimeClient, RealtimeEventName, RealtimeEvents } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import type { SavedApi } from './types';
import { MessagingApiContext, type Message, type MessagingApi } from '../api';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import { forgetSeqs } from '../seq-memory';
import { Workspace } from '../workspace';

const flags = vi.hoisted(() => ({ saved: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      messageReactionsEnabled: false,
      messagePinsEnabled: false,
      get savedEnabled() {
        return flags.saved;
      },
    },
  };
});

const ORG = 'org-1';
const OWN_ID = '00000000-0000-4000-8000-000000000001';
const OTHER_ID = '00000000-0000-4000-8000-000000000002';
const GENERAL = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const RANDOM = { id: 'c-random', name: 'random', createdAt: '2026-11-20T09:05:00Z' };

/** Odd seqs are Veli's, even ones the signed-in person's. */
const message = (seq: number, extra: Partial<Message> = {}): Message => {
  const own = seq % 2 === 0;
  const text = `message ${String(seq)}`;
  return {
    id: `m-${String(seq)}`,
    seq,
    versionSeq: seq,
    clientMessageId: `client-${String(seq)}`,
    authorAccountId: own ? OWN_ID : OTHER_ID,
    text,
    blocks: [{ type: 'paragraph', children: [{ type: 'text', text }] }],
    createdAt: '2026-11-22T10:00:00Z',
    ...extra,
  };
};

function fakeRealtime() {
  const statusListeners: ((status: ConnectionStatus, reconnected: boolean) => void)[] = [];
  const listeners = new Map<RealtimeEventName, ((payload: never) => void)[]>();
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
    on: (event: RealtimeEventName, listener: (payload: never) => void) => {
      listeners.set(event, [...(listeners.get(event) ?? []), listener]);
      return () => undefined;
    },
    onStatus: (listener: (status: ConnectionStatus, reconnected: boolean) => void) => {
      statusListeners.push(listener);
      return () => undefined;
    },
    status: (): ConnectionStatus => 'connected',
  };
  return {
    client: client as unknown as RealtimeClient,
    /** The connection came back after a loss. */
    reconnect: () => {
      act(() => {
        for (const listener of statusListeners) listener('connected', true);
      });
    },
    emit: <K extends RealtimeEventName>(event: K, payload: RealtimeEvents[K]) => {
      act(() => {
        for (const listener of listeners.get(event) ?? []) listener(payload as never);
      });
    },
  };
}

function fakeSaved(extra: Partial<SavedApi> = {}): SavedApi {
  return {
    list: vi.fn(() => Promise.resolve({ items: [], next: null })),
    save: vi.fn((_org: string, messageId: string, remindAt?: string | null) =>
      Promise.resolve({ messageId, ...(typeof remindAt === 'string' ? { remindAt } : {}) }),
    ),
    unsave: vi.fn(() => Promise.resolve()),
    ...extra,
  };
}

function fakeApi(extra: Partial<MessagingApi>, messages: Message[]) {
  const api: MessagingApi = {
    listConversations: () => Promise.resolve({ conversations: [GENERAL, RANDOM], next: null }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL, RANDOM], next: null }),
    joinConversation: vi.fn(),
    leaveConversation: vi.fn(),
    createChannel: vi.fn(),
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
    updateConversation: vi.fn(),
    openDm: vi.fn(),
    convertToPrivateChannel: vi.fn(),
    archiveConversation: vi.fn(),
    unarchiveConversation: vi.fn(),
    listConversationMembers: () => Promise.resolve({ members: [], next: null }),
    addConversationMembers: vi.fn(),
    transferOwnership: vi.fn(),
    putReadState: vi.fn(),
    markAllRead: vi.fn(),
    getSeen: vi.fn(),
    listMyPermissions: () => Promise.resolve([]),
    listMessages: vi.fn(() => Promise.resolve({ messages: messages.toReversed(), next: null })),
    sendMessage: vi.fn(),
    reply: vi.fn(),
    followThread: vi.fn(),
    unfollowThread: vi.fn(),
    listFollowedThreads: vi.fn(),
    editMessage: vi.fn(),
    deleteMessage: vi.fn(() => Promise.resolve()),
    addReaction: vi.fn(() => Promise.resolve()),
    removeReaction: vi.fn(() => Promise.resolve()),
    pinMessage: vi.fn(() => Promise.resolve()),
    unpinMessage: vi.fn(() => Promise.resolve()),
    forwardMessage: vi.fn(() => Promise.resolve({ copies: [], created: true })),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    saved: fakeSaved(),
    ...noSyncApi,
    listMembers: () =>
      Promise.resolve({
        members: [
          { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
          { accountId: OTHER_ID, displayName: 'Veli Yilmaz', email: null },
        ],
        next: null,
      }),
    ...extra,
  };
  return api;
}

beforeAll(async () => {
  await preloadWorkspaceModules();
  // jsdom has no layout: the log is 400 px tall, a row 40 px, and scrollTop can be set.
  const tops = new WeakMap<Element, number>();
  const isLog = (element: Element) =>
    element.getAttribute('role') === 'feed' || element.classList.contains('bm-saved__scroll');
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return isLog(this) ? 400 : 40;
      },
    },
    offsetWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return isLog(this) ? 400 : 0;
      },
    },
    scrollHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return isLog(this)
          ? Number.parseInt(this.querySelector<HTMLElement>('ol, ul')?.style.height ?? '0', 10)
          : 0;
      },
    },
    scrollTop: {
      configurable: true,
      get: function (this: HTMLElement) {
        return tops.get(this) ?? 0;
      },
      set: function (this: HTMLElement, value: number) {
        tops.set(this, value);
      },
    },
  });
});

afterEach(() => {
  // Unmount first: the workspace must not outlive the fakes it reads.
  cleanup();
});

beforeEach(() => {
  flags.saved = true;
});

function renderWorkspace(api: MessagingApi, realtime: RealtimeClient = fakeRealtime().client) {
  forgetSeqs();
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <LocaleProvider locale="en">
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <MessagingApiContext.Provider value={() => api}>
            <RealtimeContext.Provider value={() => realtime}>
              <Workspace
                organization={{ id: ORG, name: 'Acme', cell: { id: 'a', url: 'https://cell.example.test' } }}
              />
            </RealtimeContext.Provider>
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
}

async function openLog() {
  const log = await screen.findByRole('feed', { name: 'Messages in #general' });
  await waitFor(() => {
    expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
  });
  await screen.findByRole('textbox', { name: 'Message #general' });
  fireEvent.scroll(log);
  return log;
}

const rowOf = (log: HTMLElement, text: string) =>
  within(log).getByText(text).closest<HTMLElement>('[role="article"]') as HTMLElement;

/** Puts the pointer over a row and returns queries within it (its action bar is then built). */
function hover(row: HTMLElement) {
  fireEvent.pointerEnter(row, { pointerType: 'mouse' });
  return within(row);
}

/** Lets what an event or a request started finish, so a negative check cannot pass just because it ran early. */
const settle = () =>
  act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
  });

const NO_CONTRAST = { 'color-contrast': { enabled: false }, region: { enabled: false } };
const four = () => [message(1), message(2), message(3), message(4)];
const saveMenu = (log: HTMLElement, text: string) =>
  hover(rowOf(log, text)).findByRole('button', { name: 'Save and remind' });
const chooseFrom = async (log: HTMLElement, text: string, name: string) => {
  fireEvent.click(await saveMenu(log, text));
  fireEvent.click(await screen.findByRole('menuitem', { name }));
};
const sentTime = (saved: SavedApi, at = 0) => vi.mocked(saved.save).mock.calls[at]?.[2];

describe('Save and remind on messages', () => {
  it('Menu_WithTheFlagOff_IsNotOfferedAndNothingIsCalled', async () => {
    flags.saved = false;
    const saved = fakeSaved();
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();

    await hover(rowOf(log, 'message 3')).findByRole('button', { name: 'More' });
    expect(within(rowOf(log, 'message 3')).queryByRole('button', { name: 'Save and remind' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /^Saved/ }));
    await settle();
    expect(screen.queryByRole('tab', { name: 'Reminders' })).toBeNull();
    expect(saved.list).not.toHaveBeenCalled();
    expect(saved.save).not.toHaveBeenCalled();
  });

  it('Save_PressingTheItem_ShowsTheMarkAtOnceAndSavesTheMessage', async () => {
    const saved = fakeSaved();
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();

    fireEvent.click(await saveMenu(log, 'message 3'));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Save message' }));

    expect(await within(rowOf(log, 'message 3')).findByText('Saved')).toBeInTheDocument();
    expect(saved.save).toHaveBeenCalledWith(ORG, 'm-3', undefined);
    expect(within(rowOf(log, 'message 1')).queryByText('Saved')).toBeNull();
  });

  it('Unsave_OnASavedMessage_TakesTheMarkAway', async () => {
    const saved = fakeSaved();
    renderWorkspace(fakeApi({ saved }, [message(1), message(2), message(3, { saved: {} }), message(4)]));
    const log = await openLog();
    expect(within(rowOf(log, 'message 3')).getByText('Saved')).toBeInTheDocument();

    await chooseFrom(log, 'message 3', 'Remove from saved');

    await waitFor(() => {
      expect(within(rowOf(log, 'message 3')).queryByText('Saved')).toBeNull();
    });
    expect(saved.unsave).toHaveBeenCalledWith(ORG, 'm-3');
  });

  it('Save_WhenTheServerRefuses_TakesTheMarkBackAndExplains', async () => {
    const saved = fakeSaved({
      save: vi.fn(() => Promise.reject(new ApiError(409, 'messaging.saved_limit'))),
    });
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();

    await chooseFrom(log, 'message 3', 'Save message');

    expect(await screen.findByText('You can save at most 5,000 messages.')).toBeInTheDocument();
    expect(within(rowOf(log, 'message 3')).queryByText('Saved')).toBeNull();
  });

  it('Save_WhenTheCellHasSavedItemsOff_HidesTheButtonsAfterTheAnswer', async () => {
    const saved = fakeSaved({
      save: vi.fn(() => Promise.reject(new ApiError(404, 'messaging.saved_items_unavailable'))),
    });
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();

    await chooseFrom(log, 'message 3', 'Save message');

    expect(await screen.findByText('Saved messages are not available right now.')).toBeInTheDocument();
    await waitFor(() => {
      expect(within(rowOf(log, 'message 3')).queryByRole('button', { name: 'Save and remind' })).toBeNull();
    });
  });

  it('Unavailable_AfterTheCellSaysSo_StaysSoWhenAnotherChannelIsOpened', async () => {
    const saved = fakeSaved({
      save: vi.fn(() => Promise.reject(new ApiError(404, 'messaging.saved_items_unavailable'))),
    });
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();
    await chooseFrom(log, 'message 3', 'Save message');
    await screen.findByText('Saved messages are not available right now.');

    fireEvent.click(await screen.findByRole('button', { name: /random/ }));
    const other = await screen.findByRole('feed');
    await waitFor(() => {
      expect(within(other).queryAllByRole('article').length).toBeGreaterThan(0);
    });

    await hover(rowOf(other, 'message 3')).findByRole('button', { name: 'More' });
    expect(within(rowOf(other, 'message 3')).queryByRole('button', { name: 'Save and remind' })).toBeNull();
  });

  describe('with a fixed clock', () => {
    afterEach(() => {
      vi.useRealTimers();
    });
    const at = (year: number, month: number, day: number, hour: number, minute: number) =>
      new Date(year, month - 1, day, hour, minute, 0, 0);
    const isoOf = (date: Date) => date.toISOString().replace('.000Z', 'Z');

    it.each([
      ['In 20 minutes', at(2026, 12, 7, 10, 0), isoOf(at(2026, 12, 7, 10, 20))],
      ['In 1 hour', at(2026, 12, 7, 10, 0), isoOf(at(2026, 12, 7, 11, 0))],
      ['Tomorrow 09:00', at(2026, 12, 7, 15, 30), isoOf(at(2026, 12, 8, 9, 0))],
      ['Next week', at(2026, 12, 7, 15, 30), isoOf(at(2026, 12, 14, 9, 0))],
      ['Next week', at(2026, 12, 13, 15, 30), isoOf(at(2026, 12, 14, 9, 0))],
    ])('Remind_Choosing_%s_SendsTheTimeWithAZone', async (name, now, expected) => {
      const saved = fakeSaved();
      renderWorkspace(fakeApi({ saved }, four()));
      const log = await openLog();
      vi.useFakeTimers({ toFake: ['Date'] });
      vi.setSystemTime(now);

      await chooseFrom(log, 'message 3', name);

      await waitFor(() => {
        expect(saved.save).toHaveBeenCalledTimes(1);
      });
      expect(sentTime(saved)).toBe(expected);
      expect(sentTime(saved)).toMatch(/Z$/);
      expect(saved.save).toHaveBeenCalledWith(ORG, 'm-3', expected);
    });
  });

  it('Remind_ChoosingAPreset_ShowsTheReminderOnTheMessageAndOffersToClearIt', async () => {
    const saved = fakeSaved();
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();

    await chooseFrom(log, 'message 3', 'In 1 hour');

    expect(await within(rowOf(log, 'message 3')).findByText(/^Saved · reminder /)).toBeInTheDocument();
    await chooseFrom(log, 'message 3', 'Clear reminder');
    await waitFor(() => {
      expect(saved.save).toHaveBeenLastCalledWith(ORG, 'm-3', null);
    });
    expect(await within(rowOf(log, 'message 3')).findByText('Saved')).toBeInTheDocument();
  });

  it('Remind_WithACustomTime_OpensTheDialogAndSendsTheTimeWithAZone', async () => {
    const saved = fakeSaved();
    renderWorkspace(fakeApi({ saved }, four()));
    const log = await openLog();

    await chooseFrom(log, 'message 3', 'Custom time…');
    const dialog = await screen.findByRole('dialog', { name: 'Remind me about this message' });
    expect(within(dialog).getByText(/You get a notification when the reminder is due/)).toBeInTheDocument();
    const later = new Date(Date.now() + 2 * 86_400_000);
    const day = [
      String(later.getFullYear()),
      String(later.getMonth() + 1).padStart(2, '0'),
      String(later.getDate()).padStart(2, '0'),
    ].join('-');
    fireEvent.change(within(dialog).getByLabelText('Date'), { target: { value: day } });
    fireEvent.change(within(dialog).getByLabelText('Time'), { target: { value: '08:15' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Set reminder' }));

    await waitFor(() => {
      expect(saved.save).toHaveBeenCalledTimes(1);
    });
    expect(sentTime(saved)).toBe(
      new Date(later.getFullYear(), later.getMonth(), later.getDate(), 8, 15)
        .toISOString()
        .replace('.000Z', 'Z'),
    );
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
  });

  it('Event_SavedChangedFromAnotherDevice_ReadsTheMessagesAgainAndShowsTheMark', async () => {
    const realtime = fakeRealtime();
    let savedNow = false;
    const api = fakeApi({ saved: fakeSaved() }, four());
    api.listMessages = vi.fn(() =>
      Promise.resolve({
        messages: [
          message(1),
          message(2),
          message(3, savedNow ? { saved: {} } : {}),
          message(4),
        ].toReversed(),
        next: null,
      }),
    );
    renderWorkspace(api, realtime.client);
    const log = await openLog();
    expect(within(rowOf(log, 'message 3')).queryByText('Saved')).toBeNull();
    const reads = vi.mocked(api.listMessages).mock.calls.length;

    savedNow = true;
    realtime.emit('SavedChanged', { orgId: ORG, accountId: OWN_ID, messageId: 'm-3' });

    expect(await within(rowOf(log, 'message 3')).findByText('Saved')).toBeInTheDocument();
    expect(vi.mocked(api.listMessages).mock.calls.length).toBeGreaterThan(reads);
  });

  it('Event_SavedChangedOfAnotherOrganization_IsIgnored', async () => {
    const realtime = fakeRealtime();
    const api = fakeApi({ saved: fakeSaved() }, four());
    renderWorkspace(api, realtime.client);
    await openLog();
    const reads = vi.mocked(api.listMessages).mock.calls.length;

    realtime.emit('SavedChanged', { orgId: 'other-org', accountId: OWN_ID, messageId: 'm-3' });
    await settle();

    expect(vi.mocked(api.listMessages).mock.calls.length).toBe(reads);
  });
});

describe('The Saved view in the workspace', () => {
  const entry = (n: number) => ({
    conversationId: GENERAL.id,
    savedAt: '2026-12-01T10:00:00Z',
    message: message(n, { saved: {} }),
  });

  it('Entry_Pressing_OpensTheViewAndPressingAMessageGoesToItInItsConversation', async () => {
    const saved = fakeSaved({
      list: vi.fn(() => Promise.resolve({ items: [entry(3)], next: null })),
    });
    renderWorkspace(fakeApi({ saved }, four()));
    await openLog();

    fireEvent.click(screen.getByRole('button', { name: 'Saved' }));
    expect(await screen.findByRole('tab', { name: 'Reminders' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Saved' })).toHaveAttribute('aria-current', 'true');
    fireEvent.click((await screen.findAllByTitle('Go to message'))[0] as HTMLElement);

    expect(await screen.findByRole('feed', { name: 'Messages in #general' })).toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Reminders' })).toBeNull();
  });

  it('Entry_WithTheFlagOff_StaysAPlaceholder', async () => {
    flags.saved = false;
    renderWorkspace(fakeApi({ saved: fakeSaved() }, four()));
    await openLog();

    fireEvent.click(screen.getByRole('button', { name: /^Saved/ }));
    await settle();

    expect(screen.queryByRole('tab', { name: 'Reminders' })).toBeNull();
  });

  it('Accessibility_TheMessageMenu_HasNoAxeViolations', async () => {
    renderWorkspace(fakeApi({ saved: fakeSaved() }, four()));
    const log = await openLog();

    fireEvent.click(await saveMenu(log, 'message 3'));
    await screen.findByRole('menu');

    const results = await axe.run(document.body, { rules: NO_CONTRAST });
    expect(results.violations).toEqual([]);
  });
});
