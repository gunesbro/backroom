import { QueryClient } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Channel, Message, ReadState } from './api';
import { conversationsKey, messagesKey, type ConversationPages, type MessagePages } from './queries';
import {
  advanceOwnPosition,
  applyExplicit,
  applyPosition,
  cancelListRefresh,
  clearAllUnread,
  countUnread,
  listEpoch,
  mergePosition,
  noteIncoming,
  readStateOf,
  restoreReadState,
  scheduleListRefresh,
} from './read-state';

const ORG = 'org-1';
const OWN = 'own';
const OTHER = 'other';

const message = (seq: number, extra: Partial<Message> = {}): Message => ({
  id: `m-${String(seq)}`,
  seq,
  clientMessageId: `c-${String(seq)}`,
  authorAccountId: seq % 2 === 0 ? OWN : OTHER,
  text: String(seq),
  createdAt: '2026-11-22T10:00:00Z',
  ...extra,
});

const state = (lastReadSeq: number, unreadCount: number, version = 1): ReadState => ({
  lastReadSeq,
  version,
  unreadCount,
});

const channel = (id: string, readState?: ReadState): Channel => ({
  id,
  name: id,
  createdAt: '2026-11-20T09:00:00Z',
  ...(readState ? { readState } : {}),
});

/** A cache with a list of channels, and the loaded messages of one (newest first, as the server sends them). */
function cache(channels: Channel[], loaded?: { id: string; messages: Message[]; older?: boolean }) {
  const queryClient = new QueryClient();
  queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
    pages: [{ conversations: channels, next: null, epoch: 'e1' }],
    pageParams: [undefined],
  });
  if (loaded) {
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, loaded.id), {
      pages: [{ messages: loaded.messages.toReversed(), next: loaded.older ? 1 : null }],
      pageParams: [undefined],
    });
  }

  return queryClient;
}

afterEach(() => {
  cancelListRefresh(ORG);
  vi.useRealTimers();
});

describe('mergePosition', () => {
  it('MergePosition_WithAHigherVersion_AdoptsItEvenWhenThePositionIsLower', () => {
    expect(mergePosition(state(10, 0, 3), state(4, 0, 4))).toMatchObject({ lastReadSeq: 4, version: 4 });
  });

  it('MergePosition_WithTheSameVersion_KeepsTheHighestPosition', () => {
    expect(mergePosition(state(10, 0, 3), state(7, 0, 3))).toMatchObject({ lastReadSeq: 10 });
    expect(mergePosition(state(7, 0, 3), state(10, 0, 3))).toMatchObject({ lastReadSeq: 10 });
  });

  it('MergePosition_WithALowerVersion_KeepsWhatIsHeld', () => {
    expect(mergePosition(state(2, 0, 5), state(99, 0, 4))).toMatchObject({ lastReadSeq: 2, version: 5 });
  });
});

describe('countUnread', () => {
  const data = (messages: Message[], older = false): MessagePages => ({
    pages: [{ messages: messages.toReversed(), next: older ? 1 : null }],
    pageParams: [undefined],
  });

  it('CountUnread_CountsOthersMessagesAfterThePositionOnly', () => {
    // 1 and 3 and 5 are the other person's; 2 and 4 are own.
    expect(countUnread(data([1, 2, 3, 4, 5].map((seq) => message(seq))), 2, OWN)).toBe(2);
  });

  it('CountUnread_LeavesDeletedMessagesOut', () => {
    const deleted = message(3, { deletedAt: '2026-11-22T11:00:00Z' });
    expect(countUnread(data([message(1), message(2), deleted, message(4), message(5)]), 0, OWN)).toBe(2);
  });

  it('CountUnread_StopsAtTheCap', () => {
    const many = Array.from({ length: 300 }, (_, index) => message(index + 1, { authorAccountId: OTHER }));
    expect(countUnread(data(many), 0, OWN)).toBe(100);
  });

  it('CountUnread_WhenThePositionIsPastTheNewestMessage_IsZero', () => {
    expect(countUnread(data([message(1), message(2)]), 5, OWN)).toBe(0);
  });

  it('CountUnread_WhenTheLoadedMessagesDoNotReachThePosition_IsUnknown', () => {
    expect(countUnread(data([message(10), message(11)], true), 3, OWN)).toBeUndefined();
  });

  it('CountUnread_WhenTheLoadedMessagesReachThePositionExactly_IsKnown', () => {
    expect(countUnread(data([message(10), message(11)], true), 9, OWN)).toBe(1);
  });

  it('CountUnread_WithoutMessagesOrOwnAccountOrWhileDetached_IsUnknown', () => {
    expect(countUnread(undefined, 0, OWN)).toBeUndefined();
    expect(countUnread(data([message(1)]), 0, undefined)).toBeUndefined();
    const detached = { ...data([message(1)]), pageParams: [{ around: 'm-1' }] } as unknown as MessagePages;
    expect(countUnread(detached, 0, OWN)).toBeUndefined();
  });
});

describe('applyPosition', () => {
  it('ApplyPosition_WhenTheMessagesAreLoaded_CountsTheUnreadOnesFromThem', () => {
    const queryClient = cache([channel('a', state(0, 3))], {
      id: 'a',
      messages: [message(1), message(2), message(3), message(4), message(5)],
    });

    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 3, version: 1 }, OWN);

    expect(readStateOf(queryClient, ORG, 'a')).toEqual({ lastReadSeq: 3, version: 1, unreadCount: 1 });
  });

  it('ApplyPosition_WhenTheMessagesAreNotLoaded_ReadsTheListAgainSoon', () => {
    vi.useFakeTimers();
    const queryClient = cache([channel('a', state(0, 3))]);
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');

    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 3, version: 1 }, OWN);
    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 4, version: 1 }, OWN);
    expect(invalidate).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1100);

    // A burst of changes is one read of the list.
    expect(invalidate).toHaveBeenCalledTimes(1);
    expect(readStateOf(queryClient, ORG, 'a')).toMatchObject({ lastReadSeq: 4, unreadCount: 3 });
  });

  it('ApplyPosition_WhenNothingChanges_LeavesTheCacheObjectsAlone', () => {
    const queryClient = cache([channel('a', state(5, 0)), channel('b', state(0, 2))]);
    const before = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG));

    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 4, version: 1 }, OWN);

    expect(queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))).toBe(before);
  });

  it('ApplyPosition_ForOneChannel_KeepsTheOtherChannelObjects', () => {
    const queryClient = cache([channel('a', state(0, 3)), channel('b', state(0, 2))]);
    const before = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG));

    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 2, version: 2 }, OWN);

    const after = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG));
    expect(after?.pages[0]?.conversations[1]).toBe(before?.pages[0]?.conversations[1]);
    expect(after?.pages[0]?.conversations[0]).not.toBe(before?.pages[0]?.conversations[0]);
  });

  it('ApplyPosition_ForAChannelWithoutReadState_ChangesNothing', () => {
    const queryClient = cache([channel('a')]);

    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 2, version: 2 }, OWN);

    expect(readStateOf(queryClient, ORG, 'a')).toBeUndefined();
  });
});

describe('advanceOwnPosition', () => {
  it('AdvanceOwnPosition_MovesForwardWithoutChangingTheVersion', () => {
    const queryClient = cache([channel('a', state(2, 0, 7))]);

    advanceOwnPosition(queryClient, ORG, 'a', 6, OWN);

    expect(readStateOf(queryClient, ORG, 'a')).toMatchObject({ lastReadSeq: 6, version: 7 });
  });

  it('AdvanceOwnPosition_NeverMovesBackwards', () => {
    const queryClient = cache([channel('a', state(8, 0, 7))]);

    advanceOwnPosition(queryClient, ORG, 'a', 6, OWN);

    expect(readStateOf(queryClient, ORG, 'a')).toMatchObject({ lastReadSeq: 8 });
  });
});

describe('noteIncoming', () => {
  it('NoteIncoming_CountsAMessageAfterThePositionOnce', () => {
    const queryClient = cache([channel('a', state(2, 1))]);

    noteIncoming(queryClient, ORG, 'a', { seq: 3 });

    expect(readStateOf(queryClient, ORG, 'a')?.unreadCount).toBe(2);
  });

  it('NoteIncoming_ForAMessageBeforeThePosition_ChangesNothing', () => {
    const queryClient = cache([channel('a', state(5, 0))]);

    noteIncoming(queryClient, ORG, 'a', { seq: 4 });

    expect(readStateOf(queryClient, ORG, 'a')?.unreadCount).toBe(0);
  });

  it('NoteIncoming_AtTheCap_StaysAtTheCap', () => {
    const queryClient = cache([channel('a', state(0, 100))]);

    noteIncoming(queryClient, ORG, 'a', { seq: 200 });

    expect(readStateOf(queryClient, ORG, 'a')?.unreadCount).toBe(100);
  });
});

describe('applyExplicit', () => {
  const loaded = { id: 'a', messages: [message(1), message(2), message(3), message(4), message(5)] };

  it('ApplyExplicit_MarkRead_BumpsTheVersionAndClearsTheCount', () => {
    const queryClient = cache([channel('a', state(2, 2, 4))], loaded);

    const before = applyExplicit(queryClient, ORG, 'a', 5, OWN);

    expect(before).toEqual(state(2, 2, 4));
    expect(readStateOf(queryClient, ORG, 'a')).toEqual({ lastReadSeq: 5, version: 5, unreadCount: 0 });
  });

  it('ApplyExplicit_MarkUnread_MovesBackwardsAndCountsFromTheLoadedMessages', () => {
    const queryClient = cache([channel('a', state(5, 0, 4))], loaded);

    applyExplicit(queryClient, ORG, 'a', 0, OWN);

    expect(readStateOf(queryClient, ORG, 'a')).toEqual({ lastReadSeq: 0, version: 5, unreadCount: 3 });
  });

  it('RestoreReadState_PutsTheOldStateBackUnlessSomethingNewerCame', () => {
    const queryClient = cache([channel('a', state(2, 2, 4))], loaded);
    const before = applyExplicit(queryClient, ORG, 'a', 5, OWN) as ReadState;
    restoreReadState(queryClient, ORG, 'a', before);
    expect(readStateOf(queryClient, ORG, 'a')).toEqual(before);

    applyExplicit(queryClient, ORG, 'a', 5, OWN);
    applyPosition(queryClient, ORG, 'a', { lastReadSeq: 5, version: 9 }, OWN);
    restoreReadState(queryClient, ORG, 'a', before);
    expect(readStateOf(queryClient, ORG, 'a')).toMatchObject({ version: 9 });
  });
});

describe('clearAllUnread and listEpoch', () => {
  it('ClearAllUnread_ShowsNoUnreadMessagesInEveryChannel', () => {
    const queryClient = cache([channel('a', state(0, 3)), channel('b', state(0, 100)), channel('c')]);

    clearAllUnread(queryClient, ORG);

    expect(readStateOf(queryClient, ORG, 'a')?.unreadCount).toBe(0);
    expect(readStateOf(queryClient, ORG, 'b')?.unreadCount).toBe(0);
  });

  it('ListEpoch_IsTheEpochOfTheFirstPage', () => {
    expect(listEpoch(cache([channel('a')]), ORG)).toBe('e1');
    expect(listEpoch(new QueryClient(), ORG)).toBeUndefined();
  });

  it('ScheduleListRefresh_AfterCancel_DoesNotReadTheList', () => {
    vi.useFakeTimers();
    const queryClient = cache([channel('a')]);
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');

    scheduleListRefresh(queryClient, ORG);
    cancelListRefresh(ORG);
    vi.advanceTimersByTime(2000);

    expect(invalidate).not.toHaveBeenCalled();
  });
});
