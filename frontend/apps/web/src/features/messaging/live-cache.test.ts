import { QueryClient } from '@tanstack/react-query';
import { InfiniteQueryObserver } from '@tanstack/react-query';
import { describe, expect, it, vi } from 'vitest';
import type { MessageDeleted, MessageEdited } from '@backroom/realtime';
import type { Message, MessageCursor, MessagingApi } from './api';
import {
  applyMessageChange,
  applyMessageDeleted,
  applyMessageEdited,
  catchUpChannel,
  deleteMessageOptimistically,
  refreshPins,
  restoreMessage,
} from './live-cache';
import { messagesKey, pinsKey, type MessagePages } from './queries';

const ORG = 'o';
const CHANNEL = 'c';

const original: Message = {
  id: 'm1',
  seq: 1,
  versionSeq: 1,
  clientMessageId: 'cm1',
  authorAccountId: 'a',
  text: 'first',
  createdAt: '2026-11-22T10:00:00Z',
};

function setup() {
  const queryClient = new QueryClient();
  const data: MessagePages = {
    pages: [{ messages: [original], next: null }],
    pageParams: [undefined],
  };
  queryClient.setQueryData(messagesKey(ORG, CHANNEL), data);
  const read = () => queryClient.getQueryData<MessagePages>(messagesKey(ORG, CHANNEL))?.pages[0]?.messages[0];
  return { queryClient, read };
}

const edited = (versionSeq: number, text: string): MessageEdited => ({
  orgId: ORG,
  conversationId: CHANNEL,
  messageId: 'm1',
  versionSeq,
  changeSeq: versionSeq,
  blocks: [],
  text,
  editedAt: '2026-11-22T10:30:00Z',
  epoch: 'e',
});
const deleted = (versionSeq: number): MessageDeleted => ({
  orgId: ORG,
  conversationId: CHANNEL,
  messageId: 'm1',
  versionSeq,
  changeSeq: versionSeq,
  epoch: 'e',
});
const now = () => new Date('2026-11-22T11:00:00Z');

describe('Message changes in the cache', () => {
  it('ApplyMessageChange_AnswerOlderThanALiveEventAlreadyApplied_IsIgnored', () => {
    const { queryClient, read } = setup();
    applyMessageEdited(queryClient, edited(5, 'live'));

    applyMessageChange(queryClient, ORG, CHANNEL, { ...original, versionSeq: 3, text: 'answer' });

    expect(read()?.text).toBe('live');
    expect(read()?.versionSeq).toBe(5);
  });

  it('ApplyMessageChange_NewerAnswer_Replaces', () => {
    const { queryClient, read } = setup();

    applyMessageChange(queryClient, ORG, CHANNEL, { ...original, versionSeq: 3, text: 'answer' });

    expect(read()?.text).toBe('answer');
  });

  it('RestoreMessage_WhenALiveDeleteLandedBeforeTheDeleteFailed_IsSkipped', () => {
    const { queryClient, read } = setup();
    const replaced = deleteMessageOptimistically(queryClient, ORG, CHANNEL, 'm1', now);
    applyMessageDeleted(queryClient, deleted(5), now);

    restoreMessage(queryClient, ORG, CHANNEL, replaced as Message);

    expect(read()?.deletedAt).toBeTruthy();
    expect(read()?.versionSeq).toBe(5);
  });

  it('RestoreMessage_WhenNothingElseChanged_PutsTheMessageBack', () => {
    const { queryClient, read } = setup();
    const replaced = deleteMessageOptimistically(queryClient, ORG, CHANNEL, 'm1', now);

    restoreMessage(queryClient, ORG, CHANNEL, replaced as Message);

    expect(read()).toEqual(original);
  });

  it('OptimisticDelete_KeepsTheOldVersionSoTheLiveDeleteStillApplies', () => {
    const { queryClient, read } = setup();

    deleteMessageOptimistically(queryClient, ORG, CHANNEL, 'm1', now);
    expect(read()?.versionSeq).toBe(1);
    expect(read()?.deletedAt).toBe('2026-11-22T11:00:00.000Z');
    applyMessageDeleted(queryClient, deleted(5), now);

    expect(read()?.versionSeq).toBe(5);
  });

  it('OptimisticDelete_OfADeletedMessage_ReplacesNothing', () => {
    const { queryClient } = setup();
    deleteMessageOptimistically(queryClient, ORG, CHANNEL, 'm1', now);

    expect(deleteMessageOptimistically(queryClient, ORG, CHANNEL, 'm1', now)).toBeUndefined();
  });

  it('Tombstone_KeepsNothingButItsPlace', () => {
    const { queryClient, read } = setup();

    applyMessageDeleted(queryClient, deleted(5), now);

    expect(read()).toEqual({
      id: 'm1',
      seq: 1,
      versionSeq: 5,
      createdAt: original.createdAt,
      deletedAt: '2026-11-22T11:00:00.000Z',
      clientMessageId: '',
      authorAccountId: '',
      text: '',
    });
  });
});

describe('catchUpChannel', () => {
  it('CatchUp_OfADetachedView_ReadsItAgainInPlace', async () => {
    const queryClient = new QueryClient();
    const listMessages = vi.fn<MessagingApi['listMessages']>(() =>
      Promise.resolve({ messages: [original], next: null, epoch: 'e1' }),
    );
    const api = { listMessages } as unknown as MessagingApi;
    // A window around a message, as a jump leaves it; an observer makes the query active, as the open channel does.
    const observer = new InfiniteQueryObserver(queryClient, {
      queryKey: messagesKey(ORG, CHANNEL),
      queryFn: ({ pageParam }) => api.listMessages(ORG, CHANNEL, pageParam),
      initialPageParam: undefined as MessageCursor,
      getNextPageParam: () => undefined,
      enabled: false,
    });
    const unsubscribe = observer.subscribe(() => undefined);
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, CHANNEL), {
      pages: [{ messages: [original], next: null, epoch: 'e1' }],
      pageParams: [{ around: 'm1' }],
    });

    await expect(catchUpChannel(api, queryClient, ORG, CHANNEL)).resolves.toBe(true);

    // Not reset to the newest messages: the window stays and is marked to be read again where it is.
    expect(queryClient.getQueryState(messagesKey(ORG, CHANNEL))?.isInvalidated).toBe(true);
    expect(listMessages).not.toHaveBeenCalledWith(ORG, CHANNEL, undefined);
    expect(queryClient.getQueryData<MessagePages>(messagesKey(ORG, CHANNEL))?.pageParams).toEqual([
      { around: 'm1' },
    ]);
    unsubscribe();
  });
});

describe('refreshPins', () => {
  it('RefreshPins_AfterAReconnect_MarksEveryPinsListOfTheOrganizationStaleAndNothingElse', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(pinsKey(ORG, 'c1'), { pages: [], pageParams: [] });
    queryClient.setQueryData(pinsKey('other', 'c1'), { pages: [], pageParams: [] });
    queryClient.setQueryData(messagesKey(ORG, 'c1'), { pages: [], pageParams: [] });

    refreshPins(queryClient, ORG);

    expect(queryClient.getQueryState(pinsKey(ORG, 'c1'))?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(pinsKey('other', 'c1'))?.isInvalidated).toBe(false);
    expect(queryClient.getQueryState(messagesKey(ORG, 'c1'))?.isInvalidated).toBe(false);
  });
});
