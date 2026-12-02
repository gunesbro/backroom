import { useCallback, useEffect, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import type { MessagingApi, ReadState } from './api';
import { applyPosition, listEpoch, readStateOf, scheduleListRefresh } from './read-state';

/** Automatic reads wait this long after the last change of what is on screen, so a scroll makes one request. */
export const REPORT_DELAY_MS = 500;

/** Whether the person can be looking at the page now: it is in front and its window has the focus. */
function windowIsActive(): boolean {
  return document.visibilityState === 'visible' && document.hasFocus();
}

/**
 * Where the position of a conversation that is not in the list is kept (a thread: it has no row in the list and its
 * position starts at 0, version 0, docs/contracts/phase-2.md, "Thread read state").
 */
export type PositionStore = {
  get: () => Pick<ReadState, 'lastReadSeq' | 'version'>;
  /** Takes a position the server answered (or a stale answer's state). */
  adopt: (position: Pick<ReadState, 'lastReadSeq' | 'version'>) => void;
};

/**
 * Automatic read reporting for the open conversation (docs/contracts/phase-2.md, flow 3; owner decision 20: seen means
 * shown). The list tells which messages are on screen (`report`: the highest `seq` in view); a read is sent only while
 * the page is in front and focused, once per advance and never per message: one request after the view settles.
 * A stale answer (`409 messaging.read_state_stale`) is adopted as it is; it still moved what was seen, so nothing is sent
 * again for it. Sending is best effort: a failed request is tried again at the next advance of the view.
 */
export function useReadReporting({
  api,
  orgId,
  conversationId,
  enabled,
  ownAccountId,
  store,
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  /** The server has read state on for this conversation and the flag is on. */
  enabled: boolean;
  ownAccountId: string | undefined;
  /** The position is kept here instead of in the conversation list (a thread). */
  store?: PositionStore | undefined;
}): (seq: number) => void {
  const queryClient = useQueryClient();
  const latest = useRef({ api, orgId, conversationId, enabled, ownAccountId, store });
  useEffect(() => {
    latest.current = { api, orgId, conversationId, enabled, ownAccountId, store };
  });
  // The highest message in view, the highest one reported, and whether a request is on its way.
  const shown = useRef(0);
  const reported = useRef(0);
  const sending = useRef(false);
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const flush = useRef<() => void>(() => undefined);

  const send = useCallback(async () => {
    const {
      api: current,
      orgId: org,
      conversationId: conversation,
      enabled: on,
      store: kept,
    } = latest.current;
    const seq = shown.current;
    if (!on || sending.current || seq <= reported.current || !windowIsActive()) return;
    const state = kept ? kept.get() : readStateOf(queryClient, org, conversation);
    const adopt = (position: Pick<ReadState, 'lastReadSeq' | 'version'>) => {
      if (kept) kept.adopt(position);
      else applyPosition(queryClient, org, conversation, position, latest.current.ownAccountId);
    };
    const epoch = listEpoch(queryClient, org);
    if (!state || epoch === undefined) return;
    sending.current = true;
    const before = reported.current;
    reported.current = seq;
    try {
      const answer = await current.putReadState(org, conversation, {
        mode: 'auto',
        epoch,
        lastReadSeq: seq,
        version: state.version,
      });
      adopt(answer);
    } catch (error) {
      if (error instanceof ApiError && error.code === 'messaging.read_state_stale') {
        // The answer is the current state: adopt it. What was shown has been counted as seen all the same.
        const { lastReadSeq, version } = error.extensions ?? {};
        if (typeof lastReadSeq === 'number' && typeof version === 'number') {
          adopt({ lastReadSeq, version });
        } else {
          scheduleListRefresh(queryClient, org);
        }
      } else if (error instanceof ApiError && error.code === 'messaging.resync_required') {
        // The cell's epoch is not the one held: the list brings the new one; the next advance of the view reports.
        reported.current = before;
        scheduleListRefresh(queryClient, org);
      } else if (!(error instanceof ApiError && error.status >= 400 && error.status < 500)) {
        // No answer or a server fault: try again at the next advance of the view.
        reported.current = before;
      }
    } finally {
      sending.current = false;
    }
    // The view moved on while the request was on its way.
    if (shown.current > reported.current) flush.current();
  }, [queryClient]);

  const schedule = useCallback(() => {
    clearTimeout(timer.current);
    timer.current = setTimeout(() => {
      void send();
    }, REPORT_DELAY_MS);
  }, [send]);
  useEffect(() => {
    flush.current = schedule;
  }, [schedule]);

  // The page comes to the front (or its window gets the focus): what is on screen now is read.
  useEffect(() => {
    if (!enabled) return;
    const check = () => {
      if (windowIsActive() && shown.current > reported.current) schedule();
    };
    // The state may have just become known (the list was read): what is already on screen counts.
    check();
    document.addEventListener('visibilitychange', check);
    window.addEventListener('focus', check);
    return () => {
      document.removeEventListener('visibilitychange', check);
      window.removeEventListener('focus', check);
    };
  }, [enabled, schedule]);
  // Leaving the conversation: what was shown while the page was in front is still reported (it was really shown).
  useEffect(
    () => () => {
      clearTimeout(timer.current);
      void send();
    },
    [send],
  );

  return useCallback(
    (seq: number) => {
      // Nothing in view (or the list closing) takes nothing back: what was shown stays shown.
      if (seq === 0) return;
      shown.current = seq;
      if (seq > reported.current && latest.current.enabled) schedule();
    },
    [schedule],
  );
}
