import { useCallback, useEffect, useState } from 'react';
import type { RealtimeClient } from '@backroom/realtime';

/**
 * A person counts as typing this long after their last event. The sender repeats every 3.3 s while typing and the
 * server drops a call that arrives under 3 s after the last delivered one, so one lost call (a 6.6 s gap) must not
 * make the line flicker: 7 s is two intervals plus a margin.
 */
export const TYPING_EXPIRES_MS = 7000;
/** People tracked at once in one conversation; more are not shown anyway ("several people"). */
const MAX_TRACKED = 50;

const NOBODY: readonly string[] = [];

type State = { key: string; ids: readonly string[] };

/**
 * Who is typing in one conversation, from `UserTyping` events, and the call that tells others the person is typing.
 * One timer serves everybody (set to the nearest expiry); there is no polling. The person's own events (their other
 * devices), events about threads, and the people whose message just arrived are left out. State lives in this
 * component only (it changes fast), keyed by conversation, so a switch shows nobody.
 */
export function useTyping({
  client,
  orgId,
  conversationId,
  ownAccountId,
  enabled,
}: {
  client: RealtimeClient | null;
  orgId: string;
  conversationId: string;
  ownAccountId: string | undefined;
  enabled: boolean;
}): readonly string[] {
  const key = `${orgId}/${conversationId}`;
  const [state, setState] = useState<State>({ key, ids: NOBODY });

  useEffect(() => {
    if (!client || !enabled) return;
    // Account id to the time its entry expires; insertion order is the order they started typing.
    const expiry = new Map<string, number>();
    let timer: ReturnType<typeof setTimeout> | undefined;

    const publish = () => {
      const ids = [...expiry.keys()];
      setState((previous) => {
        const same =
          previous.key === key &&
          previous.ids.length === ids.length &&
          previous.ids.every((id, index) => id === ids[index]);
        return same ? previous : { key, ids: ids.length === 0 ? NOBODY : ids };
      });
    };
    const arm = () => {
      clearTimeout(timer);
      timer = undefined;
      if (expiry.size === 0) return;
      const next = Math.min(...expiry.values());
      timer = setTimeout(sweep, Math.max(0, next - Date.now()));
    };
    function sweep() {
      timer = undefined;
      const now = Date.now();
      for (const [id, at] of [...expiry]) if (at <= now) expiry.delete(id);
      publish();
      arm();
    }

    const offs = [
      client.on('UserTyping', (event) => {
        if (event.orgId !== orgId || event.conversationId !== conversationId) return;
        if (event.threadId !== null || event.accountId === ownAccountId) return;
        if (!expiry.has(event.accountId) && expiry.size >= MAX_TRACKED) return;
        expiry.set(event.accountId, Date.now() + TYPING_EXPIRES_MS);
        publish();
        arm();
      }),
      client.on('MessagePosted.v2', (event) => {
        if (event.orgId !== orgId || event.conversationId !== conversationId) return;
        // A reply in a thread is not a channel message: the typist in the channel keeps typing.
        if (event.threadId !== null && event.threadId !== undefined) return;
        if (!expiry.delete(event.message.authorAccountId)) return;
        publish();
        arm();
      }),
    ];
    return () => {
      clearTimeout(timer);
      for (const off of offs) off();
    };
  }, [client, enabled, orgId, conversationId, ownAccountId, key]);

  return state.key === key ? state.ids : NOBODY;
}

/** The call that tells the others the person is typing (the client throttles it); a no-op while the flag is off. */
export function useNotifyTyping(
  client: RealtimeClient | null,
  orgId: string,
  conversationId: string,
  enabled: boolean,
): () => void {
  return useCallback(() => {
    if (enabled) client?.typing(orgId, conversationId);
  }, [client, enabled, orgId, conversationId]);
}
