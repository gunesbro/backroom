import { Suspense, useCallback, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import { useTranslate } from '@/shared/locale';
import type { Message, MessagingApi } from '../api';
import { LazyReminderDialog } from './lazy-reminder-dialog';
import { reminderTime, remindAtValue } from './reminder-times';
import { markSavedUnavailable, useSavedUnavailable } from './saved-cache';
import { changeSaved, type SavedChange, type SavedFailure } from './saved-actions';
import { savedMessages, type SavedMessageKey } from './saved-messages';
import type { MessageSaving } from './types';

const FAILURE_TEXT: Record<SavedFailure, SavedMessageKey> = {
  unavailable: 'savedUnavailable',
  limit: 'savedLimit',
  invalid: 'savedInvalid',
  rateLimited: 'savedRateLimited',
  gone: 'savedGone',
  failed: 'savedFailed',
};

/**
 * Saving and reminders for the messages of a view (Phase 2 step 18): the actions the message list offers, and the dialog
 * of the custom time. `saving` is undefined while the flag is off, the cell has no saved items, or it answered that it
 * has them off. A refusal is reported to `onError` in words.
 */
export function useMessageSaving({
  api,
  orgId,
  onError,
}: {
  api: MessagingApi;
  orgId: string;
  onError: (text: string) => void;
}): { saving: MessageSaving | undefined; dialog: ReactNode } {
  const t = useTranslate(savedMessages);
  const queryClient = useQueryClient();
  const savedApi = config.savedEnabled ? api.saved : undefined;
  const unavailable = useSavedUnavailable(orgId);
  const [custom, setCustom] = useState<{ message: Message; now: Date } | undefined>();
  const latest = useRef({ onError, t });
  useLayoutEffect(() => {
    latest.current = { onError, t };
  });

  const run = useCallback(
    async (message: Message, change: SavedChange) => {
      if (!savedApi) return;
      const failure = await changeSaved({ api: savedApi, queryClient, orgId, message, change });
      if (failure === undefined) return;
      if (failure === 'unavailable') markSavedUnavailable(queryClient, orgId);
      latest.current.onError(latest.current.t(FAILURE_TEXT[failure]));
    },
    [savedApi, queryClient, orgId],
  );

  const saving = useMemo<MessageSaving | undefined>(
    () =>
      savedApi && !unavailable
        ? {
            toggle: (message) => {
              void run(message, { kind: message.saved === undefined ? 'save' : 'unsave' });
            },
            remind: (message, preset) => {
              void run(message, {
                kind: 'remind',
                remindAt: remindAtValue(reminderTime(preset, new Date())),
              });
            },
            custom: (message) => {
              setCustom({ message, now: new Date() });
            },
            clearReminder: (message) => {
              void run(message, { kind: 'clearReminder' });
            },
          }
        : undefined,
    [savedApi, unavailable, run],
  );

  const closeCustom = useCallback(() => {
    setCustom(undefined);
  }, []);
  const dialog = custom ? (
    <Suspense fallback={null}>
      <LazyReminderDialog
        now={custom.now}
        initial={custom.message.saved?.remindAt ? new Date(custom.message.saved.remindAt) : undefined}
        onSubmit={(remindAt) => {
          closeCustom();
          void run(custom.message, { kind: 'remind', remindAt });
        }}
        onClose={closeCustom}
      />
    </Suspense>
  ) : null;
  return { saving, dialog };
}
