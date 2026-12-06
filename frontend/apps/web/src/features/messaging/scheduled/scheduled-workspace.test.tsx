import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import type { LexicalEditor } from 'lexical';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Channel, type Message, type MessagingApi } from '../api';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import type { Block } from '../rich-text/blocks';
import { $writeBlocks } from '../rich-text/lexical-blocks';
import { forgetSeqs } from '../seq-memory';
import { Workspace } from '../workspace';
import type { RecipientHours, ScheduledApi, ScheduledMessage } from './types';

const flags = vi.hoisted(() => ({ scheduled: true, rich: false }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      dmsEnabled: true,
      threadsEnabled: true,
      get scheduledEnabled() {
        return flags.scheduled;
      },
      get richTextEnabled() {
        return flags.rich;
      },
    },
  };
});

const OWN_ID = '00000000-0000-4000-8000-000000000001';
const VELI_ID = '00000000-0000-4000-8000-000000000002';
const ZEYNEP_ID = '00000000-0000-4000-8000-000000000003';
const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const DM: Channel = {
  id: 'c-dm',
  name: '',
  kind: 'dm',
  createdAt: '2026-11-20T09:00:00Z',
  participantAccountIds: [VELI_ID],
};
const GROUP: Channel = {
  id: 'c-group',
  name: '',
  kind: 'group_dm',
  createdAt: '2026-11-20T09:00:00Z',
  participantAccountIds: [VELI_ID, ZEYNEP_ID],
};
const THREAD = 't-1';

const paragraph = (text: string): Block[] => [{ type: 'paragraph', children: [{ type: 'text', text }] }];
const rootMessage = (): Message => ({
  id: 'm-1',
  seq: 1,
  versionSeq: 1,
  clientMessageId: 'client-1',
  authorAccountId: VELI_ID,
  text: 'message 1',
  blocks: paragraph('message 1'),
  createdAt: '2026-11-22T10:00:00Z',
  kind: 'text',
  thread: { threadId: THREAD, replyCount: 1, lastReplyAt: '2026-11-22T10:20:00Z' },
});
const replyMessage = (): Message => ({
  id: 'r-1',
  seq: 1,
  versionSeq: 1,
  clientMessageId: 'rc-1',
  authorAccountId: VELI_ID,
  text: 'reply 1',
  blocks: paragraph('reply 1'),
  createdAt: '2026-11-22T10:18:00Z',
  kind: 'text',
});

const KINDS: Record<string, 'public_channel' | 'dm' | 'group_dm'> = {
  [GENERAL.id]: 'public_channel',
  [DM.id]: 'dm',
  [GROUP.id]: 'group_dm',
};

function fakeScheduled(hours: RecipientHours[] = []) {
  const created: ScheduledMessage = {
    id: 's-new',
    conversationId: GENERAL.id,
    alsoSendToChannel: false,
    sendAt: '2027-01-01T00:00:00Z',
    status: 'pending',
  };
  const scheduled = {
    list: vi.fn<ScheduledApi['list']>(() => Promise.resolve({ items: [], next: null })),
    create: vi.fn<ScheduledApi['create']>(() => Promise.resolve(created)),
    get: vi.fn(),
    update: vi.fn(),
    remove: vi.fn(),
    sendNow: vi.fn(),
    recipientHours: vi.fn<ScheduledApi['recipientHours']>(() => Promise.resolve(hours)),
  } satisfies ScheduledApi;
  return scheduled;
}

function fakeApi(scheduled: ScheduledApi | undefined) {
  return {
    ...(scheduled ? { scheduled } : {}),
    listConversations: () => Promise.resolve({ conversations: [GENERAL, DM, GROUP], next: null }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL], next: null }),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: KINDS[conversationId] ?? ('public_channel' as const),
        name: conversationId === GENERAL.id ? GENERAL.name : null,
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 2,
        ownerAccountId: null,
        role: 'member' as const,
      }),
    listConversationMembers: () => Promise.resolve({ members: [], next: null }),
    listMyPermissions: () => Promise.resolve([]),
    listMessages: vi.fn((_org: string, conversationId: string) =>
      Promise.resolve({
        messages:
          conversationId === THREAD ? [replyMessage()] : conversationId === GENERAL.id ? [rootMessage()] : [],
        next: null,
      }),
    ),
    listFollowedThreads: vi.fn(() => Promise.resolve({ threads: [], next: null })),
    putReadState: vi.fn(),
    getSeen: vi.fn(() => Promise.resolve({})),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    sendMessage: vi.fn(),
    reply: vi.fn(),
    followThread: vi.fn(() => Promise.resolve()),
    unfollowThread: vi.fn(() => Promise.resolve()),
    ...noSyncApi,
    listMembers: () =>
      Promise.resolve({
        members: [
          { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
          { accountId: VELI_ID, displayName: 'Veli Yilmaz', email: null },
          { accountId: ZEYNEP_ID, displayName: 'Zeynep Arslan', email: null },
        ],
        next: null,
      }),
  } as unknown as MessagingApi;
}

const listeners = new Map<string, ((payload: never) => void)[]>();
const emit = (event: string, payload: unknown) => {
  act(() => {
    for (const listener of listeners.get(event) ?? []) listener(payload as never);
  });
};

function renderWorkspace(api: MessagingApi, locale: 'en' | 'tr' = 'en') {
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
  await import('./scheduled-view');
  await import('./custom-time-dialog');
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 56 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.getAttribute('role') === 'feed' || this.classList.contains('bm-sched__scroll') ? 400 : 0;
      },
    },
  });
});

beforeEach(() => {
  flags.scheduled = true;
  flags.rich = false;
  vi.stubEnv('TZ', 'Europe/Berlin');
  // Saturday 5 December 2026, 10:00 in Berlin; only the clock is faked, timers stay real.
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(new Date('2026-12-05T09:00:00Z'));
});

afterEach(() => {
  cleanup();
  vi.unstubAllEnvs();
  vi.useRealTimers();
});

const composerOf = (name: string) => screen.findByRole('textbox', { name });
const type = (field: HTMLElement, text: string) => {
  fireEvent.change(field, { target: { value: text } });
};
const openSchedule = () => {
  fireEvent.click(screen.getByRole('button', { name: 'Schedule send' }));
  return screen.getByRole('menu', { name: 'Schedule send' });
};

async function openDm(name: string) {
  fireEvent.click(await screen.findByRole('button', { name }));
  return composerOf(`Message ${name}`);
}

describe('Scheduling from the composer', () => {
  it('Schedule_TomorrowPreset_SendsAnExplicitZoneAndClearsTheComposer', async () => {
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    const field = await composerOf('Message #general');
    type(field, 'Good morning');
    openSchedule();
    fireEvent.click(screen.getByRole('menuitem', { name: 'Tomorrow 09:00' }));

    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalledOnce();
    });
    // 09:00 on 6 December in Berlin (CET) is 08:00 UTC.
    expect(scheduled.create).toHaveBeenCalledWith('org-1', {
      conversationId: GENERAL.id,
      text: 'Good morning',
      sendAt: '2026-12-06T08:00:00Z',
    });
    await waitFor(() => {
      expect(field).toHaveValue('');
    });
    expect(await screen.findByText('Scheduled for Tomorrow 9:00 AM.')).toBeInTheDocument();
  });

  it('Schedule_MondayPreset_IsOfferedOnASaturdayAsMonday0900', async () => {
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    type(await composerOf('Message #general'), 'Plan');
    openSchedule();
    fireEvent.click(screen.getByRole('menuitem', { name: 'Monday 09:00' }));
    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalled();
    });
    expect(scheduled.create.mock.calls[0]?.[1].sendAt).toBe('2026-12-07T08:00:00Z');
  });

  it('Schedule_CustomTime_AsksForATimeAndSendsItWithAnExplicitZone', async () => {
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    type(await composerOf('Message #general'), 'Later');
    openSchedule();
    fireEvent.click(screen.getByRole('menuitem', { name: 'Custom time…' }));
    const input = await screen.findByLabelText('Send at');
    fireEvent.change(input, { target: { value: '2027-03-30T15:45' } });
    fireEvent.click(screen.getByRole('button', { name: 'Schedule' }));
    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalled();
    });
    // 15:45 CEST (UTC+2) on 30 March.
    expect(scheduled.create.mock.calls[0]?.[1].sendAt).toBe('2027-03-30T13:45:00Z');
  });

  it('Schedule_WhenTheServerRefuses_KeepsTheTextAndSaysWhy', async () => {
    const scheduled = fakeScheduled();
    const { ApiError } = await import('@/shared/http');
    scheduled.create.mockRejectedValueOnce(new ApiError(409, 'messaging.scheduled_limit'));
    renderWorkspace(fakeApi(scheduled));
    const field = await composerOf('Message #general');
    type(field, 'Too many');
    openSchedule();
    fireEvent.click(screen.getByRole('menuitem', { name: 'Tomorrow 09:00' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('You have too many scheduled messages');
    expect(field).toHaveValue('Too many');
  });

  it('Schedule_CustomTimeRefused_KeepsTheDialogItsValueAndFocusAndShowsTheErrorInside', async () => {
    const scheduled = fakeScheduled();
    const { ApiError } = await import('@/shared/http');
    scheduled.create.mockRejectedValueOnce(
      new ApiError(400, 'messaging.scheduled_invalid', undefined, 'send_at.range'),
    );
    renderWorkspace(fakeApi(scheduled));
    const field = await composerOf('Message #general');
    type(field, 'Later');
    openSchedule();
    fireEvent.click(screen.getByRole('menuitem', { name: 'Custom time…' }));
    const input = await screen.findByLabelText('Send at');
    fireEvent.change(input, { target: { value: '2027-03-30T15:45' } });
    fireEvent.click(screen.getByRole('button', { name: 'Schedule' }));
    const dialog = screen.getByRole('dialog', { hidden: true });
    expect(await within(dialog).findByText(/This time cannot be scheduled/)).toBeInTheDocument();
    // The same dialog is still there: nothing was remounted, the value and the focus stayed.
    expect(screen.getByLabelText('Send at')).toBe(input);
    expect(input).toHaveValue('2027-03-30T15:45');
    expect(dialog.contains(document.activeElement)).toBe(true);
    expect(field).toHaveValue('Later');

    // Confirming again, now accepted, closes it and clears the field.
    fireEvent.click(screen.getByRole('button', { name: 'Schedule' }));
    await waitFor(() => {
      expect(screen.queryByLabelText('Send at')).toBeNull();
    });
    expect(scheduled.create).toHaveBeenCalledTimes(2);
    await waitFor(() => {
      expect(field).toHaveValue('');
    });
  });

  it('Schedule_WithoutText_IsNotOffered', async () => {
    renderWorkspace(fakeApi(fakeScheduled()));
    await composerOf('Message #general');
    expect(screen.getByRole('button', { name: 'Schedule send' })).toBeDisabled();
  });

  it('Schedule_WithTheRichEditor_SendsBlocks', async () => {
    flags.rich = true;
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    const field = await composerOf('Message #general');
    const editor = (field as HTMLElement & { __lexicalEditor?: LexicalEditor })
      .__lexicalEditor as LexicalEditor;
    act(() => {
      editor.update(
        () => {
          $writeBlocks(paragraph('Rich words'));
        },
        { discrete: true },
      );
    });
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Schedule send' })).toBeEnabled();
    });
    openSchedule();
    fireEvent.click(screen.getByRole('menuitem', { name: 'Tomorrow 09:00' }));
    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalled();
    });
    const body = scheduled.create.mock.calls[0]?.[1];
    expect(body?.blocks).toEqual(paragraph('Rich words'));
    expect(body).not.toHaveProperty('text');
  });

  it('Schedule_FromAThreadReply_CarriesTheRootAndAlsoSendToChannel', async () => {
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    const log = await screen.findByRole('feed', { name: 'Messages in #general' });
    await waitFor(() => {
      expect(within(log).queryAllByRole('article').length).toBeGreaterThan(0);
    });
    fireEvent.click(within(log).getByRole('button', { name: /1 reply/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    await within(panel).findByText('reply 1');
    fireEvent.click(within(panel).getByRole('checkbox', { name: 'Also send to channel' }));
    type(within(panel).getByRole('textbox', { name: 'Reply in the thread' }), 'Reply later');
    fireEvent.click(within(panel).getByRole('button', { name: 'Schedule send' }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Tomorrow 09:00' }));
    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalled();
    });
    expect(scheduled.create).toHaveBeenCalledWith('org-1', {
      conversationId: GENERAL.id,
      text: 'Reply later',
      threadRootMessageId: 'm-1',
      alsoSendToChannel: true,
      sendAt: '2026-12-06T08:00:00Z',
    });
    await waitFor(() => {
      expect(within(panel).getByRole('checkbox', { name: 'Also send to channel' })).not.toBeChecked();
    });
  });

  it('Menu_WhenOpen_HasNoAccessibilityViolations', async () => {
    const { container } = renderWorkspace(fakeApi(fakeScheduled()));
    type(await composerOf('Message #general'), 'Text');
    openSchedule();
    const result = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(result.violations.map((v) => [v.id, v.nodes.map((n) => n.html.slice(0, 160))])).toEqual([]);
  });

  it('Flag_Off_ShowsNoMenuNoEntryAndCallsNothing', async () => {
    flags.scheduled = false;
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    await composerOf('Message #general');
    expect(screen.queryByRole('button', { name: 'Schedule send' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Scheduled messages' })).toBeNull();
    await openDm('Veli Yilmaz');
    expect(scheduled.recipientHours).not.toHaveBeenCalled();
    expect(scheduled.list).not.toHaveBeenCalled();
  });
});

describe('Off-hours warning', () => {
  const OUTSIDE = (accountId: string, localTime: string, nextStart: string): RecipientHours => ({
    accountId,
    outsideHours: true,
    localTime,
    nextStart,
  });

  it('Banner_ForAChannel_NeverAsksForRecipientHours', async () => {
    const scheduled = fakeScheduled([OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z')]);
    renderWorkspace(fakeApi(scheduled));
    const field = await composerOf('Message #general');
    fireEvent.focus(field);
    type(field, 'Hello');
    openSchedule();
    expect(scheduled.recipientHours).not.toHaveBeenCalled();
  });

  it('Banner_ForADmWhoseRecipientIsOutsideHours_WarnsWithTheirTimeAndNoZone', async () => {
    const scheduled = fakeScheduled([OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z')]);
    renderWorkspace(fakeApi(scheduled));
    const field = await openDm('Veli Yilmaz');
    // Nothing is read before the composer is used.
    expect(scheduled.recipientHours).not.toHaveBeenCalled();
    fireEvent.focus(field);
    expect(await screen.findByText('Veli Yilmaz is outside working hours (00:36).')).toBeInTheDocument();
    expect(screen.getByText(/schedule it to go out when their day starts/)).toBeInTheDocument();
    expect(scheduled.recipientHours).toHaveBeenCalledOnce();
    expect(scheduled.recipientHours.mock.calls[0]?.[1]).toBe(DM.id);
    expect(document.body.textContent).not.toMatch(/Berlin|Europe\//);

    type(field, 'Slides added');
    openSchedule();
    // 06:00 UTC is 07:00 in the person's own zone (Berlin, CET).
    const preset = screen.getByRole('menuitem', { name: /Start of Veli Yilmaz’s working day/ });
    expect(preset).toHaveTextContent('your time 7:00 AM');
    fireEvent.click(preset);
    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalled();
    });
    expect(scheduled.create.mock.calls[0]?.[1]).toMatchObject({
      conversationId: DM.id,
      sendAt: '2026-12-06T06:00:00Z',
    });
    // Not read again for focus and menu: one answer is kept for a minute.
    expect(scheduled.recipientHours).toHaveBeenCalledOnce();
  });

  it('Banner_InTurkish_UsesTheDesignSentences', async () => {
    const scheduled = fakeScheduled([OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z')]);
    renderWorkspace(fakeApi(scheduled), 'tr');
    fireEvent.click(await screen.findByRole('button', { name: 'Veli Yilmaz' }));
    const field = await screen.findByRole('textbox', { name: (label) => label.includes('Veli Yilmaz') });
    fireEvent.focus(field);
    expect(await screen.findByText('Veli Yilmaz mesai dışında (00:36).')).toBeInTheDocument();
    expect(
      screen.getByText(/Şimdi gönderebilir ya da mesaisi başlayınca gidecek şekilde zamanlayabilirsin\./),
    ).toBeInTheDocument();
    type(field, 'Merhaba');
    fireEvent.click(screen.getByRole('button', { name: 'Gönderimi zamanla' }));
    expect(screen.getByRole('menuitem', { name: /için mesai başlangıcı/ })).toHaveTextContent(
      'senin saatinle 07:00',
    );
    expect(screen.getByRole('menuitem', { name: 'Yarın 09:00' })).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Pazartesi 09:00' })).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Özel zaman…' })).toBeInTheDocument();
  });

  it('Banner_InAGroupDm_SchedulesAtTheLatestStartAmongThoseOutsideHours', async () => {
    const scheduled = fakeScheduled([
      OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z'),
      OUTSIDE(ZEYNEP_ID, '23:10', '2026-12-06T08:30:00Z'),
      {
        accountId: '00000000-0000-4000-8000-000000000009',
        outsideHours: false,
        localTime: null,
        nextStart: null,
      },
    ]);
    renderWorkspace(fakeApi(scheduled));
    fireEvent.click(await screen.findByRole('button', { name: (label) => label.includes('Zeynep') }));
    const field = await screen.findByRole('textbox', { name: (label) => label.includes('Zeynep') });
    fireEvent.focus(field);
    expect(
      await screen.findByText('Veli Yilmaz and Zeynep Arslan are outside working hours.'),
    ).toBeInTheDocument();
    type(field, 'Team note');
    openSchedule();
    const preset = screen.getByRole('menuitem', { name: /Start of everyone’s working day/ });
    // 08:30 UTC is 09:30 in the sender's zone.
    expect(preset).toHaveTextContent('your time 9:30 AM');
    fireEvent.click(preset);
    await waitFor(() => {
      expect(scheduled.create).toHaveBeenCalled();
    });
    expect(scheduled.create.mock.calls[0]?.[1].sendAt).toBe('2026-12-06T08:30:00Z');
  });

  it('Banner_InAGroupDmWhenOneKnownPersonIsInside_ShowsNothingAndNoPreset', async () => {
    const scheduled = fakeScheduled([
      OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z'),
      { accountId: ZEYNEP_ID, outsideHours: false, localTime: '10:05', nextStart: null },
    ]);
    renderWorkspace(fakeApi(scheduled));
    fireEvent.click(await screen.findByRole('button', { name: (label) => label.includes('Zeynep') }));
    const field = await screen.findByRole('textbox', { name: (label) => label.includes('Zeynep') });
    fireEvent.focus(field);
    await waitFor(() => {
      expect(scheduled.recipientHours).toHaveBeenCalled();
    });
    expect(screen.queryByText(/outside working hours/)).toBeNull();
    type(field, 'Hi all');
    openSchedule();
    expect(screen.queryByRole('menuitem', { name: /working day/ })).toBeNull();
  });

  it('Hours_OnEachFocus_AreReadAgainOnlyOnceTheLastAnswerIsOlderThanAMinute', async () => {
    const scheduled = fakeScheduled([OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z')]);
    renderWorkspace(fakeApi(scheduled));
    const field = await openDm('Veli Yilmaz');
    fireEvent.focus(field);
    await waitFor(() => {
      expect(scheduled.recipientHours).toHaveBeenCalledOnce();
    });
    vi.setSystemTime(new Date('2026-12-05T09:00:50Z'));
    fireEvent.focus(field);
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
    });
    expect(scheduled.recipientHours).toHaveBeenCalledOnce();
    vi.setSystemTime(new Date('2026-12-05T09:01:10Z'));
    fireEvent.focus(field);
    await waitFor(() => {
      expect(scheduled.recipientHours).toHaveBeenCalledTimes(2);
    });
  });

  it('Banner_WhenNobodyIsOutsideHours_ShowsNothingAndNoPreset', async () => {
    const scheduled = fakeScheduled([
      { accountId: VELI_ID, outsideHours: false, localTime: '14:00', nextStart: null },
    ]);
    renderWorkspace(fakeApi(scheduled));
    const field = await openDm('Veli Yilmaz');
    fireEvent.focus(field);
    await waitFor(() => {
      expect(scheduled.recipientHours).toHaveBeenCalled();
    });
    expect(screen.queryByText(/outside working hours/)).toBeNull();
    type(field, 'Hi');
    openSchedule();
    expect(screen.queryByRole('menuitem', { name: /working day/ })).toBeNull();
  });

  it('Banner_WithAnAccessibleWarning_HasNoAccessibilityViolations', async () => {
    const scheduled = fakeScheduled([OUTSIDE(VELI_ID, '00:36', '2026-12-06T06:00:00Z')]);
    renderWorkspace(fakeApi(scheduled));
    fireEvent.focus(await openDm('Veli Yilmaz'));
    await screen.findByText(/outside working hours/);
    // The empty message log of a new DM is not under test here: the banner and the composer are.
    const result = await axe.run(
      { include: [['.bm-offhours'], ['.bm-composer']] },
      { rules: { 'color-contrast': { enabled: false } } },
    );
    expect(result.violations.map((v) => [v.id, v.nodes.map((n) => n.html.slice(0, 160))])).toEqual([]);
  });
});

describe('The scheduled messages view', () => {
  it('Entry_Clicked_OpensTheViewAndReadsTheList', async () => {
    const scheduled = fakeScheduled();
    scheduled.list.mockResolvedValue({
      items: [
        {
          id: 's-1',
          conversationId: DM.id,
          alsoSendToChannel: false,
          text: 'See you tomorrow',
          sendAt: '2026-12-06T09:00:00Z',
          status: 'pending',
        },
      ],
      next: null,
    });
    renderWorkspace(fakeApi(scheduled));
    await composerOf('Message #general');
    expect(scheduled.list).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Scheduled messages' }));
    expect(await screen.findByText('See you tomorrow')).toBeInTheDocument();
    expect(screen.getByText(/Veli Yilmaz · Tomorrow 10:00/)).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Scheduled messages · 1' })).toBeInTheDocument();

    // A change of the person's own list, from any device, reads it again.
    scheduled.list.mockResolvedValue({ items: [], next: null });
    emit('ScheduledChanged', { orgId: 'org-1', accountId: OWN_ID, scheduledId: 's-1' });
    expect(await screen.findByText('You have no scheduled messages.')).toBeInTheDocument();
    expect(scheduled.list).toHaveBeenCalledTimes(2);
  });

  it('LiveEvent_OfAnotherOrganization_ChangesNothing', async () => {
    const scheduled = fakeScheduled();
    renderWorkspace(fakeApi(scheduled));
    await composerOf('Message #general');
    fireEvent.click(screen.getByRole('button', { name: 'Scheduled messages' }));
    await screen.findByText('You have no scheduled messages.');
    emit('ScheduledChanged', { orgId: 'org-2', accountId: OWN_ID, scheduledId: 's-1' });
    expect(scheduled.list).toHaveBeenCalledOnce();
  });
});
