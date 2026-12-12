import { Suspense, lazy, useEffect, useId, useMemo, useRef, useState, type SubmitEvent } from 'react';
import { useMutation, useQueries, useQueryClient } from '@tanstack/react-query';
import { formatMessageTime } from '@backroom/i18n';
import { Alert, Avatar, Button, Dialog, Icon, Spinner, Status } from '@backroom/ui';
import { config } from '@/config';
import { attachmentMessages } from './attachments/attachments-messages';
import { useLocale, useTranslate } from '@/shared/locale';
import {
  MAX_FORWARD_TARGETS,
  MAX_NOTE_LENGTH,
  type Channel,
  type ForwardAnswer,
  type ForwardTarget,
  type Message,
  type MessagingApi,
} from './api';
import { directTitle, isDirectKind, participantNames } from './direct-messages';
import { failedTargetIndex, forwardErrorText } from './forward-errors';
import { messages } from './messages';
import { conversationKey, MAX_MEMBER_PAGES, useOrganizationMembers } from './queries';
import {
  MAX_BLOCKS_JSON_BYTES,
  MAX_LINKS,
  blocksJsonBytes,
  blocksToText,
  distinctWebLinks,
  type Block,
} from './rich-text/blocks';
import { MessageBody } from './rich-text/message-blocks';
import type { RichFieldHandle, RichValue } from './rich-text/rich-field';
import { COUNTER_FROM_REMAINING, normalizeMessageText, turkishLocativeKi } from './text';

/** The editor and Lexical are a chunk of their own, shared with the composer and the message editor. */
const RichField = lazy(() =>
  import('./rich-text/rich-field').then(({ RichField: field }) => ({ default: field })),
);

/** Rows drawn at most; a longer match is narrowed by typing more of the name. */
const MAX_SHOWN = 50;

/** What was chosen: a conversation to post in, or a person to open a DM with. */
export type ForwardChoice = {
  /** `c:` and a conversation id, or `p:` and an account id. */
  key: string;
  label: string;
  /** The conversation (not for a person). */
  conversation?: Channel | undefined;
  accountId?: string | undefined;
};

/** What the dialog tells its owner once the message is forwarded. */
export type Forwarded = {
  /** One per target, in the order the targets were named; `label` is what the person chose. */
  copies: readonly { conversationId: string; label: string }[];
};

/**
 * docs/design: Forward, "Mesajı ilet": choose up to 10 people, groups and channels, add a note, and say how many
 * people will see the message. The people and conversations are chosen from checkboxes below a search field (chips above
 * it show the choice), like the people picker; a person without a conversation yet becomes a DM target (`accountIds`),
 * and one the person already talks to is that conversation. Attachments do not exist yet, so the sentence about files
 * is left out.
 */
export function ForwardDialog({
  api,
  orgId,
  message,
  conversations,
  ownAccountId,
  sourceName,
  nameOf,
  onClose,
  onForwarded,
}: {
  api: MessagingApi;
  orgId: string;
  /** The message to forward; a copy is forwarded as its original, which the preview shows. */
  message: Message;
  /** The person's own conversations: where they can post. */
  conversations: readonly Channel[];
  ownAccountId: string | undefined;
  /** Where the message is: the name of the conversation it is in (the preview shows it). */
  sourceName: string;
  /** Names a member the client knows; the display name of the person themself is theirs. */
  nameOf: (accountId: string) => string;
  onClose: () => void;
  onForwarded: (result: Forwarded, answer: ForwardAnswer) => void;
}) {
  const t = useTranslate(messages);
  const ta = useTranslate(attachmentMessages);
  const locale = useLocale();
  const searchRef = useRef<HTMLInputElement>(null);
  const richRef = useRef<RichFieldHandle>(null);
  const hintId = useId();
  const counterId = useId();
  const warnId = useId();
  const noteId = useId();
  const [search, setSearch] = useState('');
  const [chosen, setChosen] = useState<readonly ForwardChoice[]>([]);
  const [noteBlocks, setNoteBlocks] = useState<Block[]>([]);
  const [plainNote, setPlainNote] = useState('');
  const rich = config.richTextEnabled;

  // The members, for the people to choose and for the names of direct messages.
  const members = useOrganizationMembers(api, orgId);
  const { hasNextPage, isFetchingNextPage, fetchNextPage, data } = members;
  const pages = data?.pages.length ?? 0;
  useEffect(() => {
    if (hasNextPage && !isFetchingNextPage && pages > 0 && pages < MAX_MEMBER_PAGES) void fetchNextPage();
  }, [hasNextPage, isFetchingNextPage, pages, fetchNextPage]);
  const memberNames = useMemo(
    () =>
      new Map((data?.pages ?? []).flatMap((page) => page.members.map((m) => [m.accountId, m.displayName]))),
    [data],
  );

  const candidates = useMemo(() => {
    const knownName = (accountId: string) => memberNames.get(accountId);
    const entries: ForwardChoice[] = [];
    const talkedTo = new Set<string>();
    for (const conversation of conversations) {
      if (conversation.kind === 'thread') continue;
      let label = conversation.name;
      if (isDirectKind(conversation.kind)) {
        const names = participantNames(conversation.participantAccountIds, knownName, t);
        label = directTitle(names, t, undefined, conversation.kind === 'dm' ? 'dm' : 'group_dm');
        if (conversation.kind === 'dm') {
          for (const accountId of conversation.participantAccountIds ?? []) talkedTo.add(accountId);
        }
      }

      entries.push({ key: `c:${conversation.id}`, label, conversation });
    }

    for (const member of data?.pages.flatMap((page) => page.members) ?? []) {
      // The person's own entry is the only one with an email address; people they already have a DM with are that DM.
      if (member.email !== null || member.accountId === ownAccountId || talkedTo.has(member.accountId))
        continue;
      entries.push({ key: `p:${member.accountId}`, label: member.displayName, accountId: member.accountId });
    }

    return entries;
  }, [conversations, data, memberNames, ownAccountId, t]);

  const matches = useMemo(() => {
    const needle = search.trim().toLocaleLowerCase(locale);
    return needle === ''
      ? candidates
      : candidates.filter((entry) => entry.label.toLocaleLowerCase(locale).includes(needle));
  }, [candidates, search, locale]);
  const shown = matches.slice(0, MAX_SHOWN);
  const chosenKeys = useMemo(() => new Set(chosen.map((entry) => entry.key)), [chosen]);
  const full = chosen.length >= MAX_FORWARD_TARGETS;

  // The note counts as the server counts it: the text derived from the blocks.
  const noteText = rich ? blocksToText(noteBlocks) : normalizeMessageText(plainNote);
  const remaining = MAX_NOTE_LENGTH - noteText.length;
  const tooLarge = rich && blocksJsonBytes(noteBlocks) > MAX_BLOCKS_JSON_BYTES;
  const links = rich ? distinctWebLinks(noteBlocks) : 0;
  const tooManyLinks = links > MAX_LINKS;
  const over = remaining < 0 || tooLarge || tooManyLinks;
  const showCounter = remaining <= COUNTER_FROM_REMAINING || tooLarge || tooManyLinks;

  // One request id per submitted content: a retry of the same submit repeats it (the server answers with the copies
  // of the first call), a changed one is a new request.
  const request = useRef<{ body: string; clientRequestId: string } | undefined>(undefined);
  const mutation = useMutation({
    mutationFn: async (picked: readonly ForwardChoice[]): Promise<ForwardAnswer> => {
      const targets: ForwardTarget[] = picked.map((entry) =>
        entry.conversation
          ? { conversationId: entry.conversation.id }
          : { accountIds: [entry.accountId ?? ''] },
      );
      const note: Block[] | undefined =
        noteText === ''
          ? undefined
          : rich
            ? noteBlocks
            : [{ type: 'paragraph', children: [{ type: 'text', text: noteText }] }];
      const body = JSON.stringify({ targets, note });
      if (request.current?.body !== body) request.current = { body, clientRequestId: crypto.randomUUID() };
      return api.forwardMessage(orgId, message.id, {
        targets,
        ...(note ? { note } : {}),
        clientRequestId: request.current.clientRequestId,
      });
    },
    onSuccess: (answer, picked) => {
      onForwarded(
        {
          copies: answer.copies.map((copy, index) => ({
            conversationId: copy.conversationId,
            label: picked[index]?.label ?? '',
          })),
        },
        answer,
      );
    },
  });

  const canSend = chosen.length > 0 && noteText.length <= MAX_NOTE_LENGTH && !over && !mutation.isPending;
  const submit = (event?: SubmitEvent<HTMLFormElement>) => {
    event?.preventDefault();
    if (canSend) mutation.mutate(chosen);
  };

  const toggle = (entry: ForwardChoice) => {
    setChosen((current) =>
      current.some((other) => other.key === entry.key)
        ? current.filter((other) => other.key !== entry.key)
        : current.length >= MAX_FORWARD_TARGETS
          ? current
          : [...current, entry],
    );
    mutation.reset();
  };

  // How many people will see it: the member count of each chosen channel (read once, cached with the conversation).
  const channelEntries = chosen.filter(
    (entry) => entry.conversation && !isDirectKind(entry.conversation.kind),
  );
  const counts = useQueries({
    queries: channelEntries.map((entry) => ({
      queryKey: conversationKey(orgId, entry.conversation?.id ?? ''),
      queryFn: ({ signal }: { signal: AbortSignal }) =>
        api.getConversation(orgId, entry.conversation?.id ?? '', signal),
      staleTime: 60_000,
    })),
  });
  const countOf = (conversationId: string) => {
    const at = channelEntries.findIndex((entry) => entry.conversation?.id === conversationId);
    return counts[at]?.data?.memberCount;
  };
  // "Özel kanal · 8 üye" when the conversation's details are known (read before, never fetched for the list).
  const queryClient = useQueryClient();
  const privateSubtitle = (conversationId: string) => {
    const count = queryClient.getQueryData<{ memberCount: number }>(
      conversationKey(orgId, conversationId),
    )?.memberCount;
    return count === undefined
      ? t('privateChannel')
      : count === 1
        ? t('forwardPrivateMembersOne')
        : t('forwardPrivateMembers', { count });
  };
  const peopleLabels = chosen.filter((entry) => !channelEntries.includes(entry)).map((entry) => entry.label);
  const seesLines = [
    ...channelEntries.map((entry) => {
      const count = countOf(entry.conversation?.id ?? '');
      const values = { name: entry.label, suffix: turkishLocativeKi(entry.label) };
      return count === undefined
        ? t('forwardSeesChannelAll', values)
        : count === 1
          ? t('forwardSeesChannelOne', values)
          : t('forwardSeesChannel', { ...values, count });
    }),
    ...(peopleLabels.length > 0 ? [t('forwardSees', { name: peopleLabels.join(', ') })] : []),
  ];

  const error = mutation.error;
  const submitted = mutation.variables ?? [];
  const alert = error ? forwardErrorText(error, t, locale, (index) => submitted[index]?.label) : undefined;
  // The target the server named is marked in the chips.
  const failedIndex = failedTargetIndex(error);
  const failedKey = failedIndex === undefined ? undefined : submitted[failedIndex]?.key;

  // The preview is the original's content: a copy shows what it forwards.
  const original = message.forward && !message.forward.deleted ? message.forward : undefined;
  const previewAuthor = original ? (original.authorAccountId ?? '') : message.authorAccountId;
  const previewTime = original ? original.createdAt : message.createdAt;
  const previewBlocks = original ? original.blocks : message.blocks;
  const previewText = original ? (original.text ?? '') : message.text;
  const previewWhere = original
    ? original.source.kind === 'public_channel'
      ? original.source.name
        ? `# ${original.source.name}`
        : undefined
      : original.source.kind === 'private_channel'
        ? t('privateChannel')
        : t('forwardDirectMessage')
    : sourceName;

  return (
    <Dialog title={t('forwardTitle')} closeLabel={t('close')} onClose={onClose} initialFocus={searchRef} wide>
      <form className="ph-dialog__form" onSubmit={submit} noValidate aria-busy={mutation.isPending}>
        <div className="ph-dialog__body">
          <fieldset className="bm-picker" disabled={mutation.isPending}>
            <legend className="ph-field__label">{t('forwardTo')}</legend>
            {chosen.length > 0 && (
              <ul className="bm-chips" aria-label={t('forwardChosen')}>
                {chosen.map((entry) => (
                  <li
                    key={entry.key}
                    className={entry.key === failedKey ? 'bm-chip bm-chip--failed' : 'bm-chip'}
                  >
                    <span className="bm-chip__name">{entry.label}</span>
                    <button
                      type="button"
                      className="bm-chip__remove"
                      aria-label={t('forwardRemove', { name: entry.label })}
                      onClick={() => {
                        toggle(entry);
                      }}
                    >
                      <Icon name="close" size={12} />
                    </button>
                  </li>
                ))}
              </ul>
            )}
            <input
              ref={searchRef}
              type="search"
              className="ph-input"
              value={search}
              maxLength={200}
              autoComplete="off"
              placeholder={t('forwardSearch')}
              aria-label={t('forwardSearch')}
              aria-describedby={hintId}
              onChange={(event) => {
                setSearch(event.target.value);
              }}
            />
            <p id={hintId} className="ph-field__hint bm-picker__hint">
              {full
                ? t('forwardLimit', { count: MAX_FORWARD_TARGETS })
                : matches.length > MAX_SHOWN
                  ? t('morePeopleMatch', { count: MAX_SHOWN })
                  : ''}
            </p>
            {/* Said politely while typing: how many places match. */}
            <p className="bm-sr-only" role="status">
              {search.trim() === ''
                ? ''
                : matches.length === 0
                  ? t('forwardNoMatch')
                  : matches.length === 1
                    ? t('forwardMatchOne')
                    : t('forwardMatches', { count: matches.length })}
            </p>
            {members.isPending && (
              <Status>
                <Spinner />
                {t('loading')}
              </Status>
            )}
            {shown.length === 0 && !members.isPending && (
              <p className="ph-muted" aria-hidden="true">
                {t('forwardNoMatch')}
              </p>
            )}
            <ul className="bm-picker__list bm-forward-targets">
              {shown.map((entry) => {
                const checked = chosenKeys.has(entry.key);
                const kind = entry.conversation?.kind;
                return (
                  <li key={entry.key}>
                    <label className="bm-picker__row">
                      <input
                        type="checkbox"
                        checked={checked}
                        disabled={!checked && full}
                        onChange={() => {
                          toggle(entry);
                        }}
                      />
                      {entry.conversation && !isDirectKind(kind) ? (
                        <span className="bm-forward-targets__mark" aria-hidden="true">
                          {kind === 'private_channel' ? <Icon name="lock" size={14} /> : '#'}
                        </span>
                      ) : (
                        <Avatar
                          name={entry.label}
                          toneKey={entry.accountId ?? entry.conversation?.id ?? ''}
                          size="sm"
                        />
                      )}
                      <span className="bm-picker__name">{entry.label}</span>
                      <small className="ph-muted bm-forward-targets__kind">
                        {kind === 'private_channel'
                          ? privateSubtitle(entry.conversation?.id ?? '')
                          : kind === 'group_dm'
                            ? t('forwardGroupDm')
                            : kind === 'dm' || kind === undefined
                              ? t('forwardDm')
                              : t('forwardChannel')}
                      </small>
                    </label>
                  </li>
                );
              })}
            </ul>
          </fieldset>
          <div className="ph-field">
            <span className="ph-field__label" id={noteId}>
              {t('forwardNoteLabel')}
            </span>
            {rich ? (
              <Suspense
                fallback={
                  <div className="bm-rt-loading" aria-busy="true">
                    <div className="bm-composer__input bm-rt__input" />
                  </div>
                }
              >
                <RichField
                  ref={richRef}
                  label={t('forwardNoteLabel')}
                  placeholder={t('forwardNote')}
                  toolbar={false}
                  describedBy={[showCounter && counterId].filter(Boolean).join(' ')}
                  invalid={over}
                  onChange={(next: RichValue) => {
                    setNoteBlocks(next.blocks);
                    mutation.reset();
                  }}
                  onSubmit={() => {
                    submit();
                  }}
                />
              </Suspense>
            ) : (
              <textarea
                className="ph-input bm-forward-note"
                rows={2}
                aria-labelledby={noteId}
                placeholder={t('forwardNote')}
                value={plainNote}
                onChange={(event) => {
                  setPlainNote(event.target.value);
                  mutation.reset();
                }}
              />
            )}
            {showCounter && (
              <p
                id={counterId}
                className={over ? 'bm-counter bm-counter--over' : 'bm-counter'}
                role={over ? 'status' : undefined}
              >
                {tooManyLinks
                  ? t('linksLimit', { count: links })
                  : tooLarge
                    ? t('formattingTooLarge')
                    : over
                      ? t('forwardNoteOver', { count: -remaining })
                      : t('charactersLeft', { count: remaining })}
              </p>
            )}
          </div>
          <div className="bm-forward-preview" role="group" aria-label={t('forwardPreview')}>
            <p className="bm-forward__head">
              {previewAuthor !== '' && (
                <Avatar name={nameOf(previewAuthor)} toneKey={previewAuthor} size="sm" />
              )}
              <b>{previewAuthor === '' ? t('member') : nameOf(previewAuthor)}</b>
              <span className="ph-muted bm-forward__source">
                {previewWhere !== undefined && <>{previewWhere} · </>}
                {previewTime ? formatMessageTime(new Date(previewTime), locale, new Date()) : ''}
              </span>
            </p>
            {rich ? (
              <MessageBody blocks={previewBlocks} text={previewText} sending={false} />
            ) : (
              <p className="bm-text">{previewText}</p>
            )}
            {config.attachmentsEnabled && (message.attachments?.length ?? 0) > 0 && (
              <p className="ph-muted">{ta('forwardNote')}</p>
            )}
          </div>
          {seesLines.length > 0 && (
            <div id={warnId} className="bm-forward-warn">
              <Icon name="warning" size={16} />
              <div>
                {seesLines.map((line) => (
                  <p key={line}>{line}</p>
                ))}
              </div>
            </div>
          )}
          {alert && <Alert>{alert}</Alert>}
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{t('forwardCancel')}</Button>
          <Button
            type="submit"
            variant="primary"
            disabled={!canSend}
            aria-describedby={seesLines.length > 0 ? warnId : undefined}
          >
            {mutation.isPending ? t('forwarding') : t('forward')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
