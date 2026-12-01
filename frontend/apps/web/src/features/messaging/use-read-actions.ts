import { useCallback, useEffect, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import type { Message, MessagingApi } from './api';
import { lastSeenSeq } from './seq-memory';
import {
  applyExplicit,
  applyPosition,
  clearAllUnread,
  listEpoch,
  newestLoadedSeq,
  readStateOf,
  restoreReadState,
  scheduleListRefresh,
} from './read-state';

/**
 * What the person does with read state by hand (docs/contracts/phase-2.md, flow 3): mark the open conversation read
 * (Esc, the banner), unread from a message on (Alt+click, the message menu), or every conversation read (Shift+Esc).
 * Each shows its effect at once and is taken back if the server refuses; none of them moves what others have seen.
 */
export function useReadActions({
  api,
  orgId,
  conversationId,
  ownAccountId,
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  ownAccountId: string | undefined;
}) {
  const queryClient = useQueryClient();
  const latest = useRef({ api, orgId, conversationId, ownAccountId });
  useEffect(() => {
    latest.current = { api, orgId, conversationId, ownAccountId };
  });

  const setPosition = useCallback(
    async (lastReadSeq: number) => {
      const { api: current, orgId: org, conversationId: conversation, ownAccountId: own } = latest.current;
      const epoch = listEpoch(queryClient, org);
      if (epoch === undefined) return;
      const before = applyExplicit(queryClient, org, conversation, lastReadSeq, own);
      if (!before) return;
      try {
        const answer = await current.putReadState(org, conversation, {
          mode: 'explicit',
          epoch,
          lastReadSeq,
        });
        applyPosition(queryClient, org, conversation, answer, own);
      } catch (error) {
        restoreReadState(queryClient, org, conversation, before);
        // The cell's epoch is not the one held: the list brings the new one.
        if (error instanceof ApiError && error.code === 'messaging.resync_required') {
          scheduleListRefresh(queryClient, org);
        }
      }
    },
    [queryClient],
  );

  /** Marks the open conversation read up to its newest message; false when there was nothing to mark. */
  const markRead = useCallback((): boolean => {
    const { orgId: org, conversationId: conversation } = latest.current;
    const state = readStateOf(queryClient, org, conversation);
    const newest = newestLoadedSeq(queryClient, org, conversation) ?? lastSeenSeq(org, conversation);
    if (!state || newest === undefined) return false;
    if (state.unreadCount === 0 && state.lastReadSeq >= newest) return false;
    void setPosition(newest);
    return true;
  }, [queryClient, setPosition]);

  /** Marks the conversation unread from this message on (the message itself is the first unread one). */
  const markUnread = useCallback(
    (message: Pick<Message, 'seq'>) => {
      void setPosition(Math.max(0, message.seq - 1));
    },
    [setPosition],
  );

  /** Marks every conversation read. */
  const markAllRead = useCallback(async () => {
    const { api: current, orgId: org, conversationId: conversation, ownAccountId: own } = latest.current;
    try {
      await current.markAllRead(org);
    } catch {
      // Refused (rate limit, read state off) or unreachable: nothing changed.
      return;
    }
    // The server marked each conversation explicitly (one version up): show it for the open one, which has its
    // messages, and for the others as no unread messages; the list is read again for the exact state.
    const newest = newestLoadedSeq(queryClient, org, conversation);
    if (newest !== undefined) applyExplicit(queryClient, org, conversation, newest, own);
    clearAllUnread(queryClient, org);
    scheduleListRefresh(queryClient, org);
  }, [queryClient]);

  return { markRead, markUnread, markAllRead };
}
