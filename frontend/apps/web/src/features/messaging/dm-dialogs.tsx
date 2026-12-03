import { useId, useMemo, useRef, useState, type SubmitEvent } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Alert, Button, Dialog, Note } from '@backroom/ui';
import { ApiError } from '@/shared/http';
import { useLocale, useTranslate } from '@/shared/locale';
import { MAX_DM_PEOPLE, type Channel, type MessagingApi } from './api';
import { MAX_NAME_UNITS, nameProblem, normalizeText, sameNameExists } from './channel-fields';
import { conversationErrorText } from './conversation-errors';
import { dmInvalidText, dmsUnavailable } from './direct-messages';
import { MemberPicker, type PickedMember } from './member-picker';
import { messages } from './messages';

/**
 * docs/design: All DMs, "Yeni mesaj": choose 1 to 8 other people and open the conversation with them (a DM for one, a
 * group message for more). The same people always open the same conversation. With `keep` it adds people to a group
 * instead: a group never gains members, so the people already in it and the new ones start a new group.
 */
export function NewMessageDialog({
  api,
  orgId,
  ownAccountId,
  keep,
  onClose,
  onOpened,
}: {
  api: MessagingApi;
  orgId: string;
  /** The person themself, who cannot be chosen (their own entry is the only one with an email, so it is left out too). */
  ownAccountId: string | undefined;
  /** Adding to a group: its other people (not changeable) and their names. */
  keep?: { accountIds: readonly string[]; names: readonly string[] } | undefined;
  onClose: () => void;
  onOpened: (conversation: Channel) => void;
}) {
  const t = useTranslate(messages);
  const locale = useLocale();
  const [people, setPeople] = useState<readonly PickedMember[]>([]);
  const searchRef = useRef<HTMLInputElement>(null);
  const keptIds = keep?.accountIds;
  const room = MAX_DM_PEOPLE - (keptIds?.length ?? 0);
  const excluded = useMemo(
    () => new Set([...(keptIds ?? []), ...(ownAccountId === undefined ? [] : [ownAccountId])]),
    [keptIds, ownAccountId],
  );
  const mutation = useMutation({
    mutationFn: (accountIds: readonly string[]) => api.openDm(orgId, accountIds),
    onSuccess: ({ conversation }) => {
      onOpened(conversation);
    },
  });

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (mutation.isPending || people.length === 0) return;
    mutation.mutate([...(keptIds ?? []), ...people.map((person) => person.accountId)]);
  };

  const error = mutation.error;
  let alert: string | undefined;
  if (error) {
    alert =
      dmInvalidText(error, t) ??
      (dmsUnavailable(error)
        ? t('dmUnavailable')
        : error instanceof ApiError && error.code === 'messaging.rate_limited'
          ? conversationErrorText(error, t, locale)
          : t('generic'));
  }

  return (
    <Dialog
      title={keep ? t('addPeople') : t('newMessage')}
      closeLabel={t('close')}
      onClose={onClose}
      initialFocus={searchRef}
      wide
    >
      <form className="ph-dialog__form" onSubmit={submit} noValidate aria-busy={mutation.isPending}>
        <div className="ph-dialog__body">
          {keep && (
            <>
              <p>{t('addToGroupKept', { names: keep.names.join(', ') })}</p>
              <Note>{t('addToGroupNote')}</Note>
            </>
          )}
          <MemberPicker
            api={api}
            orgId={orgId}
            searchRef={searchRef}
            label={keep ? t('addPeople') : t('newMessageTo')}
            selected={people}
            onChange={(next) => {
              setPeople(next);
              mutation.reset();
            }}
            excluded={excluded}
            max={room}
            limitText={keep ? t('addToGroupLimit', { count: room }) : t('dmLimit', { count: MAX_DM_PEOPLE })}
            disabled={mutation.isPending}
          />
          {!keep && people.length > 1 && <Note>{t('newGroupNote')}</Note>}
          {alert && <Alert>{alert}</Alert>}
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{t('cancel')}</Button>
          <Button type="submit" variant="primary" disabled={mutation.isPending || people.length === 0}>
            {keep ? t('startNewGroup') : t('startConversation')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

/**
 * docs/design: All DMs ("özel kanala dönüştürülür"): a group becomes a private channel in place, with the same people
 * and its history; it needs a name, and the person becomes its owner.
 */
export function ConvertToChannelDialog({
  api,
  orgId,
  conversationId,
  existingNames,
  onClose,
  onConverted,
  onGone,
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  /** Names of the channels the person can see, to warn about one with the same name. */
  existingNames: readonly string[];
  onClose: () => void;
  onConverted: () => void;
  /** The conversation cannot be read any more. */
  onGone: () => void;
}) {
  const t = useTranslate(messages);
  const locale = useLocale();
  const inputId = useId();
  const errorId = useId();
  const warningId = useId();
  const inputRef = useRef<HTMLInputElement>(null);
  const [name, setName] = useState('');
  const [invalid, setInvalid] = useState(false);
  const mutation = useMutation({
    mutationFn: (value: string) => api.convertToPrivateChannel(orgId, conversationId, value),
    onSuccess: onConverted,
    onError: (error) => {
      if (error instanceof ApiError && error.code === 'messaging.conversation_not_found') onGone();
    },
  });

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (mutation.isPending) return;
    const problem = nameProblem(name);
    setInvalid(problem);
    if (problem) return;
    mutation.mutate(normalizeText(name));
  };

  const code = mutation.error instanceof ApiError ? mutation.error.code : undefined;
  const nameError = invalid || code === 'messaging.channel_name_invalid' ? t('nameInvalid') : undefined;
  let alert: string | undefined;
  if (mutation.error && !nameError) {
    alert =
      code === 'permissions.forbidden'
        ? t('convertForbidden')
        : code === 'messaging.not_a_group_dm'
          ? t('convertNotGroup')
          : conversationErrorText(mutation.error, t, locale);
  }

  const sameName = useMemo(() => sameNameExists(name, existingNames), [name, existingNames]);
  const describedBy = [nameError && errorId, sameName && warningId].filter(Boolean).join(' ');

  return (
    <Dialog title={t('convertTitle')} closeLabel={t('close')} onClose={onClose} initialFocus={inputRef}>
      <form className="ph-dialog__form" onSubmit={submit} noValidate aria-busy={mutation.isPending}>
        <div className="ph-dialog__body">
          <p>{t('convertBody')}</p>
          <div className="ph-field">
            <label className="ph-field__label" htmlFor={inputId}>
              {t('channelName')}
            </label>
            <input
              ref={inputRef}
              id={inputId}
              className="ph-input"
              value={name}
              maxLength={MAX_NAME_UNITS}
              autoComplete="off"
              required
              aria-invalid={nameError ? true : undefined}
              aria-describedby={describedBy === '' ? undefined : describedBy}
              onChange={(event) => {
                setName(event.target.value);
                setInvalid(false);
                mutation.reset();
              }}
            />
            {nameError && (
              <span id={errorId} className="ph-field__error" role="alert">
                {nameError}
              </span>
            )}
            {sameName && (
              <span id={warningId} className="ph-field__hint" role="status">
                {t('sameNameWarning')}
              </span>
            )}
          </div>
          {alert && <Alert>{alert}</Alert>}
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{t('cancel')}</Button>
          <Button type="submit" variant="primary" disabled={mutation.isPending}>
            {t('convertConfirm')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

/** Asks before the person leaves a group message; the safe button takes the focus. */
export function LeaveGroupDialog({
  api,
  orgId,
  conversationId,
  onClose,
  onLeaving,
  onLeaveFailed,
  onLeft,
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  onClose: () => void;
  /** The person is about to leave: the live event may arrive before the answer. */
  onLeaving: () => void;
  onLeaveFailed: () => void;
  onLeft: () => void;
}) {
  const t = useTranslate(messages);
  const locale = useLocale();
  const cancelRef = useRef<HTMLButtonElement>(null);
  const mutation = useMutation({
    mutationFn: async () => {
      onLeaving();
      await api.leaveConversation(orgId, conversationId);
    },
    onSuccess: onLeft,
    onError: onLeaveFailed,
  });
  const code = mutation.error instanceof ApiError ? mutation.error.code : undefined;
  return (
    <Dialog title={t('leaveGroupTitle')} closeLabel={t('close')} onClose={onClose} initialFocus={cancelRef}>
      <div className="ph-dialog__body">
        <p>{t('leaveGroupBody')}</p>
        {mutation.error && (
          <Alert>
            {code === 'messaging.cannot_leave_dm'
              ? t('cannotLeaveDm')
              : conversationErrorText(mutation.error, t, locale)}
          </Alert>
        )}
      </div>
      <div className="ph-dialog__foot">
        <button ref={cancelRef} type="button" className="ph-button" onClick={onClose}>
          {t('cancel')}
        </button>
        <Button
          className="bm-delete"
          disabled={mutation.isPending}
          onClick={() => {
            mutation.mutate();
          }}
        >
          {t('leaveGroup')}
        </Button>
      </div>
    </Dialog>
  );
}
