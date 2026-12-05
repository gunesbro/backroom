import { QueryClient, type InfiniteData } from '@tanstack/react-query';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import type { Message, MessagePage } from '../api';
import { messagesKey } from '../queries';
import { applySavedChanged, changeSaved, failureOf } from './saved-actions';
import { savedKey } from './saved-cache';
import type { SavedApi, SavedPage } from './types';

const ORG = 'org-1';
const message = (id: string, extra: Partial<Message> = {}): Message => ({
  id,
  seq: 1,
  clientMessageId: `client-${id}`,
  authorAccountId: 'a-1',
  text: `text ${id}`,
  createdAt: '2026-12-01T09:00:00Z',
  ...extra,
});

function setup(messages: Message[] = [message('m1'), message('m2')]) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const data: InfiniteData<MessagePage> = {
    pages: [{ messages, next: null }],
    pageParams: [undefined],
  };
  queryClient.setQueryData(messagesKey(ORG, 'c1'), data);
  return queryClient;
}
const savedOf = (queryClient: QueryClient, id: string) =>
  queryClient
    .getQueryData<InfiniteData<MessagePage>>(messagesKey(ORG, 'c1'))
    ?.pages[0]?.messages.find((item) => item.id === id)?.saved;

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((done, fail) => {
    resolve = done;
    reject = fail;
  });
  return { promise, resolve, reject };
}

const fakeApi = (extra: Partial<SavedApi> = {}): SavedApi => ({
  list: vi.fn(),
  save: vi.fn((_org: string, messageId: string) => Promise.resolve({ messageId })),
  unsave: vi.fn(() => Promise.resolve()),
  ...extra,
});

describe('changeSaved', () => {
  it('Save_BeforeTheAnswer_ShowsTheMessageAsSavedAndKeepsItAfterwards', async () => {
    const queryClient = setup();
    const gate = deferred<{ messageId: string }>();
    const api = fakeApi({ save: vi.fn(() => gate.promise) });

    const done = changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'save' },
    });
    expect(savedOf(queryClient, 'm1')).toEqual({});
    expect(savedOf(queryClient, 'm2')).toBeUndefined();
    gate.resolve({ messageId: 'm1' });

    expect(await done).toBeUndefined();
    expect(savedOf(queryClient, 'm1')).toEqual({});
    expect(api.save).toHaveBeenCalledWith(ORG, 'm1', undefined);
  });

  it('Remind_WithATime_SendsItAndTakesTheServersAnswer', async () => {
    const queryClient = setup();
    const api = fakeApi({
      save: vi.fn(() => Promise.resolve({ messageId: 'm1', remindAt: '2026-12-09T09:00:00Z' })),
    });

    await changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'remind', remindAt: '2026-12-09T09:00:00Z' },
    });

    expect(api.save).toHaveBeenCalledWith(ORG, 'm1', '2026-12-09T09:00:00Z');
    expect(savedOf(queryClient, 'm1')).toEqual({ remindAt: '2026-12-09T09:00:00Z' });
  });

  it('ClearReminder_SendsNullAndKeepsTheMessageSaved', async () => {
    const queryClient = setup([message('m1', { saved: { remindAt: '2026-12-09T09:00:00Z' } })]);
    const api = fakeApi();

    await changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1', { saved: { remindAt: '2026-12-09T09:00:00Z' } }),
      change: { kind: 'clearReminder' },
    });

    expect(api.save).toHaveBeenCalledWith(ORG, 'm1', null);
    expect(savedOf(queryClient, 'm1')).toEqual({});
  });

  it('Unsave_WhenTheServerRefuses_PutsTheSavedStateBack', async () => {
    const queryClient = setup([message('m1', { saved: {} })]);
    const gate = deferred<undefined>();
    const api = fakeApi({ unsave: vi.fn(() => gate.promise) });

    const done = changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1', { saved: {} }),
      change: { kind: 'unsave' },
    });
    expect(savedOf(queryClient, 'm1')).toBeUndefined();
    gate.reject(new ApiError(429, 'messaging.rate_limited'));

    expect(await done).toBe('rateLimited');
    expect(savedOf(queryClient, 'm1')).toEqual({});
  });

  it('Save_WhenTheLimitIsReached_ReportsItAndTakesTheSaveBack', async () => {
    const queryClient = setup();
    const api = fakeApi({ save: vi.fn(() => Promise.reject(new ApiError(409, 'messaging.saved_limit'))) });

    const failure = await changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'save' },
    });

    expect(failure).toBe('limit');
    expect(savedOf(queryClient, 'm1')).toBeUndefined();
  });

  it('Changes_WhenAnOlderAnswerComesLate_NeverOverwriteTheNewerChange', async () => {
    const queryClient = setup();
    const slow = deferred<{ messageId: string; remindAt?: string }>();
    const api = fakeApi({
      save: vi.fn(() => slow.promise),
      unsave: vi.fn(() => Promise.resolve()),
    });

    const first = changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'remind', remindAt: '2026-12-09T09:00:00Z' },
    });
    const second = changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1', { saved: { remindAt: '2026-12-09T09:00:00Z' } }),
      change: { kind: 'unsave' },
    });
    await second;
    expect(savedOf(queryClient, 'm1')).toBeUndefined();
    slow.resolve({ messageId: 'm1', remindAt: '2026-12-09T09:00:00Z' });
    await first;

    expect(savedOf(queryClient, 'm1')).toBeUndefined();
  });

  it('Changes_WhenAnOlderRequestFailsLate_DoNotRollBackTheNewerChange', async () => {
    const queryClient = setup();
    const slow = deferred<{ messageId: string }>();
    const save = vi
      .fn<SavedApi['save']>()
      .mockReturnValueOnce(slow.promise)
      .mockResolvedValueOnce({ messageId: 'm1', remindAt: '2026-12-09T09:00:00Z' });
    const api = fakeApi({ save });
    const first = changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'save' },
    });
    await changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1', { saved: {} }),
      change: { kind: 'remind', remindAt: '2026-12-09T09:00:00Z' },
    });
    slow.reject(new ApiError(500, 'internal'));
    await first;

    expect(savedOf(queryClient, 'm1')).toEqual({ remindAt: '2026-12-09T09:00:00Z' });
  });

  it('Save_OfAReferenceRow_SavesItsReplyAndMarksBoth', async () => {
    const row = message('row1', {
      kind: 'thread_broadcast',
      broadcastOf: { messageId: 'reply1', threadId: 't1' },
    });
    const queryClient = setup([row, message('reply1')]);
    const api = fakeApi();

    await changeSaved({ api, queryClient, orgId: ORG, message: row, change: { kind: 'save' } });

    expect(api.save).toHaveBeenCalledWith(ORG, 'reply1', undefined);
    expect(savedOf(queryClient, 'row1')).toEqual({});
    expect(savedOf(queryClient, 'reply1')).toEqual({});
  });

  it('Unsave_InTheLists_TakesTheItemOutOfBothTabsAtOnce', async () => {
    const queryClient = setup();
    const item = (id: string) => ({
      conversationId: 'c1',
      savedAt: '2026-12-01T10:00:00Z',
      remindAt: '2026-12-09T09:00:00Z',
      message: message(id, { saved: { remindAt: '2026-12-09T09:00:00Z' } }),
    });
    const listed = (items: string[]): InfiniteData<SavedPage, string | undefined> => ({
      pages: [{ items: items.map(item), next: null }],
      pageParams: [undefined],
    });
    queryClient.setQueryData(savedKey(ORG, 'saved'), listed(['m1', 'm2']));
    queryClient.setQueryData(savedKey(ORG, 'reminders'), listed(['m1']));
    const gate = deferred<undefined>();
    const api = fakeApi({ unsave: vi.fn(() => gate.promise) });

    const done = changeSaved({
      api,
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'unsave' },
    });

    const ids = (tab: 'saved' | 'reminders') =>
      queryClient
        .getQueryData<InfiniteData<SavedPage>>(savedKey(ORG, tab))
        ?.pages.flatMap((page) => page.items.map((entry) => entry.message.id));
    expect(ids('saved')).toEqual(['m2']);
    expect(ids('reminders')).toEqual([]);
    gate.resolve(undefined);
    await done;
  });
});

describe('applySavedChanged', () => {
  const stateOf = (queryClient: QueryClient) => queryClient.getQueryState(messagesKey(ORG, 'c1'));

  it('Event_FromAnotherDevice_ReadsTheListsAndTheMessageAgain', () => {
    const queryClient = setup();
    queryClient.setQueryData(savedKey(ORG, 'saved'), { pages: [], pageParams: [] });

    applySavedChanged(queryClient, { orgId: ORG, messageId: 'm1' });

    expect(stateOf(queryClient)?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(savedKey(ORG, 'saved'))?.isInvalidated).toBe(true);
  });

  it('Event_ForAMessageThatIsNotLoaded_ReadsOnlyTheLists', () => {
    const queryClient = setup();

    applySavedChanged(queryClient, { orgId: ORG, messageId: 'unknown' });

    expect(stateOf(queryClient)?.isInvalidated).toBe(false);
  });

  it('Event_RightAfterTheirOwnChange_IsNotReadAgain', async () => {
    const queryClient = setup();
    await changeSaved({
      api: fakeApi(),
      queryClient,
      orgId: ORG,
      message: message('m1'),
      change: { kind: 'save' },
      now: () => 1_000,
    });

    applySavedChanged(queryClient, { orgId: ORG, messageId: 'm1' }, () => 2_000);
    expect(stateOf(queryClient)?.isInvalidated).toBe(false);

    applySavedChanged(queryClient, { orgId: ORG, messageId: 'm1' }, () => 7_000);
    expect(stateOf(queryClient)?.isInvalidated).toBe(true);
  });
});

describe('failureOf', () => {
  it.each([
    [new ApiError(404, 'messaging.saved_items_unavailable'), 'unavailable'],
    [new ApiError(409, 'messaging.saved_limit'), 'limit'],
    [new ApiError(400, 'messaging.saved_invalid'), 'invalid'],
    [new ApiError(429, 'messaging.rate_limited'), 'rateLimited'],
    [new ApiError(429, 'other'), 'rateLimited'],
    [new ApiError(404, 'messaging.message_not_found'), 'gone'],
    [new ApiError(500, 'x'), 'failed'],
    [new Error('network'), 'failed'],
  ])('Failure_Of_%#_IsNamed', (error, expected) => {
    expect(failureOf(error)).toBe(expected);
  });
});
