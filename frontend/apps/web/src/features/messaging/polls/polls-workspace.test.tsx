import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Channel, type Message, type MessagingApi } from '../api';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import { forgetSeqs } from '../seq-memory';
import { Workspace } from '../workspace';
import { REFETCH_JITTER_MS, REFETCH_MIN_MS, clearPollReads, notePollVersion } from './poll-live';
import { pollKey } from './poll-queries';
import { fakePolls, pollOf } from './poll-fixtures';

const flags = vi.hoisted(() => ({ polls: true, rich: false, edit: false }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      dmsEnabled: true,
      threadsEnabled: true,
      get richTextEnabled() {
        return flags.rich;
      },
      get messageEditEnabled() {
        return flags.edit;
      },
      get pollsEnabled() {
        return flags.polls;
      },
    },
  };
});

const OWN_ID = '00000000-0000-4000-8000-000000000001';
const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };

const pollMessage = (): Message => ({
  id: 'm-poll',
  seq: 2,
  versionSeq: 3,
  clientMessageId: 'client-poll',
  authorAccountId: OWN_ID,
  text: 'Which day for the team dinner?',
  createdAt: '2026-11-22T10:00:00Z',
  kind: 'poll',
});

function fakeApi(polls: MessagingApi['polls'], initial: Message[] = []) {
  return {
    ...(polls ? { polls } : {}),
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
    listMessages: vi.fn(() => Promise.resolve({ messages: initial, next: null })),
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
        members: [{ accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' }],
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

function renderWorkspace(api: MessagingApi) {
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
  const tree = (id: string) => (
    <LocaleProvider locale="en">
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <MessagingApiContext.Provider value={() => api}>
            <RealtimeContext.Provider value={() => realtime}>
              <Workspace
                organization={{ id, name: 'Acme', cell: { id: 'a', url: 'https://cell.example.test' } }}
              />
            </RealtimeContext.Provider>
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>
  );
  const view = render(tree('org-1'));
  return {
    ...view,
    queryClient,
    switchTo: (id: string) => {
      view.rerender(tree(id));
    },
  };
}

beforeAll(async () => {
  await preloadWorkspaceModules();
  await import('./poll-row');
  await import('./poll-dialog');
  await import('./poll-menu');
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 56 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.getAttribute('role') === 'feed' ? 400 : 0;
      },
    },
  });
});

beforeEach(() => {
  flags.polls = true;
  flags.rich = false;
  flags.edit = false;
});

afterEach(() => {
  cleanup();
  clearPollReads();
  vi.useRealTimers();
});

describe('Polls in the workspace', () => {
  it('Create_FromThePlusMenu_PutsThePollInTheListAndShowsIt', async () => {
    const fake = fakePolls(
      pollOf({
        messageId: 'm-new',
        question: 'Lunch?',
        options: [
          { optionId: 1, text: 'Soup', voteCount: 0 },
          { optionId: 2, text: 'Pasta', voteCount: 0 },
        ],
        voterCount: 0,
      }),
    );
    fake.api.create.mockResolvedValue({
      message: { ...pollMessage(), id: 'm-new', seq: 3, clientMessageId: 'from-dialog', text: 'Lunch?' },
      poll: fake.state.poll,
      created: true,
    });
    renderWorkspace(fakeApi(fake.api));
    await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.click(await screen.findByRole('button', { name: 'Add to the message' }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Poll' }));
    const dialog = await screen.findByRole('dialog', { name: 'Create a poll' });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Question' }), {
      target: { value: 'Lunch?' },
    });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Option 1' }), {
      target: { value: 'Soup' },
    });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Option 2' }), {
      target: { value: 'Pasta' },
    });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    await waitFor(() => {
      expect(fake.api.create).toHaveBeenCalledTimes(1);
    });
    expect(fake.api.create.mock.calls[0]?.[1]).toBe('c-general');
    expect(fake.api.create.mock.calls[0]?.[3]).toMatchObject({
      question: 'Lunch?',
      options: ['Soup', 'Pasta'],
    });
    expect(await screen.findByRole('radio', { name: 'Soup' })).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('Create_WhenTheServerRefusesTheOptions_ShowsItsReasonInTheDialog', async () => {
    const fake = fakePolls(pollOf());
    fake.api.create.mockRejectedValue(
      new ApiError(400, 'messaging.poll_invalid', undefined, 'options.duplicate'),
    );
    renderWorkspace(fakeApi(fake.api));
    await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.click(await screen.findByRole('button', { name: 'Add to the message' }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Poll' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Question' }), { target: { value: 'Q?' } });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Option 1' }), { target: { value: 'A' } });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Option 2' }), { target: { value: 'B' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    expect(await within(dialog).findByText('Two options are the same.')).toBeInTheDocument();
  });

  it('PollMessage_InTheList_IsReadOnceAndDrawnAsAPoll', async () => {
    const fake = fakePolls(pollOf({ myOptionIds: [2] }));
    renderWorkspace(fakeApi(fake.api, [pollMessage()]));
    expect(await screen.findByRole('radio', { name: 'Thursday' })).toBeChecked();
    expect(fake.api.get).toHaveBeenCalledTimes(1);
    expect(screen.getByRole('button', { name: 'Close the poll' })).toBeInTheDocument();
  });

  it('LiveEvent_PollChangedForThePollOnScreen_ReadsItAgainAfterTheJitter', async () => {
    const fake = fakePolls(pollOf());
    renderWorkspace(fakeApi(fake.api, [pollMessage()]));
    await screen.findByRole('radio', { name: 'Wednesday' });
    fake.state.poll = pollOf({
      versionSeq: 6,
      voterCount: 4,
      options: [
        { optionId: 1, text: 'Wednesday', voteCount: 3 },
        { optionId: 2, text: 'Thursday', voteCount: 1 },
        { optionId: 3, text: 'Friday', voteCount: 0 },
      ],
    });
    emit('PollChanged', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-poll',
      versionSeq: 6,
      changeSeq: 9,
      epoch: 'e1',
    });
    // An event of another organization changes nothing.
    emit('PollChanged', {
      orgId: 'org-2',
      conversationId: 'c-general',
      messageId: 'm-poll',
      versionSeq: 99,
      changeSeq: 9,
      epoch: 'e1',
    });
    expect(fake.api.get).toHaveBeenCalledTimes(1);
    await waitFor(
      () => {
        expect(fake.api.get).toHaveBeenCalledTimes(2);
      },
      { timeout: REFETCH_MIN_MS + REFETCH_JITTER_MS + 500 },
    );
    expect(await screen.findByText(/4 people voted/)).toBeInTheDocument();
  });

  it('FlagOff_NoPlusMenuEntryNoPollRowAndNoPollCall', async () => {
    flags.polls = false;
    const fake = fakePolls(pollOf());
    renderWorkspace(fakeApi(fake.api, [pollMessage()]));
    expect(await screen.findByText('Which day for the team dinner?')).toBeInTheDocument();
    expect(screen.queryByRole('radio')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Add to the message' })).toBeNull();
    // The "+" stays the passive button of the design.
    expect(screen.getAllByRole('button', { name: 'Add' }).length).toBeGreaterThan(0);
    expect(fake.api.get).not.toHaveBeenCalled();
    expect(fake.api.create).not.toHaveBeenCalled();
    emit('PollChanged', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-poll',
      versionSeq: 6,
      changeSeq: 9,
      epoch: 'e1',
    });
    expect(fake.api.get).not.toHaveBeenCalled();
  });

  it('MessagePosted_AfterTheCreateAnswered_DoesNotShowThePollTwice', async () => {
    const fake = fakePolls(pollOf({ messageId: 'm-new', question: 'Lunch?', myOptionIds: [] }));
    const created = { ...pollMessage(), id: 'm-new', seq: 3, clientMessageId: 'from-dialog', text: 'Lunch?' };
    fake.api.create.mockResolvedValue({ message: created, poll: fake.state.poll, created: true });
    renderWorkspace(fakeApi(fake.api));
    await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.click(await screen.findByRole('button', { name: 'Add to the message' }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Poll' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Question' }), {
      target: { value: 'Lunch?' },
    });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Option 1' }), { target: { value: 'A' } });
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Option 2' }), { target: { value: 'B' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    await screen.findAllByRole('radiogroup');
    emit('MessagePosted.v2', {
      orgId: 'org-1',
      conversationId: 'c-general',
      changeSeq: 4,
      epoch: 'e1',
      message: created,
    });
    await act(async () => {
      await Promise.resolve();
    });
    expect(screen.getAllByRole('radiogroup')).toHaveLength(1);
    expect(screen.getAllByRole('article')).toHaveLength(1);
  });

  it('Edit_OnAPollMessage_IsNotOfferedByTheMenuNorByArrowUp', async () => {
    flags.rich = true;
    flags.edit = true;
    const fake = fakePolls(pollOf());
    const poll = {
      ...pollMessage(),
      blocks: [{ type: 'paragraph', children: [{ type: 'text', text: 'Which day for the team dinner?' }] }],
    };
    renderWorkspace(fakeApi(fake.api, [poll]));
    const row = await screen.findByRole('article');
    await screen.findByRole('radio', { name: 'Wednesday' });
    fireEvent.pointerEnter(row, { pointerType: 'mouse' });
    fireEvent.click(await within(row).findByRole('button', { name: 'More' }));
    const menu = within(row).getByRole('menu', { name: 'More' });
    expect(
      within(menu)
        .getAllByRole('menuitem')
        .map((item) => item.textContent),
    ).toEqual(['Delete message']);
    fireEvent.keyDown(await screen.findByRole('textbox', { name: 'Message #general' }), { key: 'ArrowUp' });
    await act(async () => {
      await Promise.resolve();
    });
    expect(screen.queryByRole('textbox', { name: 'Edit message' })).toBeNull();
  });

  it('LeavingTheWorkspace_DropsAReadThatWaitsForAPoll', async () => {
    const fake = fakePolls(pollOf());
    const { queryClient, unmount } = renderWorkspace(fakeApi(fake.api, [pollMessage()]));
    await screen.findByRole('radio', { name: 'Wednesday' });
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    notePollVersion(queryClient, 'org-1', 'c-general', 'm-poll', 9, () => 0);
    unmount();
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    // A read that survived would have marked the poll stale when it fired.
    expect(queryClient.getQueryState(pollKey('org-1', 'c-general', 'm-poll'))?.isInvalidated).toBe(false);
  });

  it('SwitchingOrganization_DropsAReadThatWaitsForAPoll', async () => {
    const fake = fakePolls(pollOf());
    const { queryClient, switchTo } = renderWorkspace(fakeApi(fake.api, [pollMessage()]));
    await screen.findByRole('radio', { name: 'Wednesday' });
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    notePollVersion(queryClient, 'org-1', 'c-general', 'm-poll', 9, () => 0);
    switchTo('org-2');
    await vi.advanceTimersByTimeAsync(REFETCH_MIN_MS + REFETCH_JITTER_MS + 1);
    expect(queryClient.getQueryState(pollKey('org-1', 'c-general', 'm-poll'))?.isInvalidated).toBe(false);
  });
});
