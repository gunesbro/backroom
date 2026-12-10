import { useMemo } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { translate } from '@backroom/i18n';
import { config } from '@/config';
import { useLocale, useTranslate } from '@/shared/locale';
import type { MessagingApi } from '../api';
import { applyLiveMessage } from '../live-cache';
import { messages } from '../messages';
import type { ComposerPolls } from './poll-menu';
import { writePoll } from './poll-queries';

/**
 * What a channel's or conversation's composer needs to offer "Anket" in its "+" menu (Phase 2 step 19): the create
 * call, which puts the new message in the list (and its poll in the cache) from the server's answer. Nothing when the
 * feature is off or the client has no poll calls. The poll texts and the error mapping are loaded only when a create
 * fails, so nothing of them is in the page while the flag is off.
 */
export function useComposerPolls({
  api,
  orgId,
  conversationId,
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
}): ComposerPolls | undefined {
  const queryClient = useQueryClient();
  const tMain = useTranslate(messages);
  const locale = useLocale();
  const polls = api.polls;
  const enabled = config.pollsEnabled && polls !== undefined;
  return useMemo(() => {
    if (!enabled) return undefined;
    return {
      create: async (clientMessageId, poll) => {
        try {
          const created = await polls.create(orgId, conversationId, clientMessageId, poll);
          // The message goes into the list at once (the live event of the same message finds it there); a repeat of a
          // deleted poll comes as a tombstone with no poll.
          applyLiveMessage(queryClient, orgId, conversationId, created.message);
          if (created.poll) writePoll(queryClient, orgId, created.poll);
          return undefined;
        } catch (error) {
          const [{ pollErrorText }, { pollMessages }] = await Promise.all([
            import('./polls-errors'),
            import('./polls-messages'),
          ]);
          return pollErrorText(
            error,
            (key, values) => translate(pollMessages, locale, key, values),
            tMain,
            locale,
          );
        }
      },
    };
  }, [enabled, polls, orgId, conversationId, queryClient, tMain, locale]);
}
