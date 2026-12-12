import { useQueryClient } from '@tanstack/react-query';
import {
  Suspense,
  lazy,
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent,
} from 'react';
import { formatMessageTime, type Locale } from '@backroom/i18n';
import { Alert, Avatar, Button, Spinner, Status } from '@backroom/ui';
import { config } from '@/config';
import { useTranslate } from '@/shared/locale';
import type { Message, MessagingApi } from './api';
import { Composer } from './composer';
import { MessageList, type MessageEditing, type MessageListHandle, type Row } from './message-list';
import { ForwardedContent } from './forwarded-message';
import type { MessagePinning } from './message-pins';
import type { MessageSaving } from './saved/types';
import type { MessageReacting } from './message-reactions';
import { messages } from './messages';
import { planLimitsMessages } from './plan-limits/plan-limits-messages';
import { formatCount } from './reply-count';
import type { usePendingMessages } from './pending-messages';
import { oldestFirst, useChannelMessages } from './queries';
import { mergePosition } from './read-state';
import { useComposerSchedule } from './scheduled/use-composer-schedule';
import { scheduleThreadsRefresh } from './threads-list';
import { MessageBody } from './rich-text/message-blocks';

/** The files of the root load as their own chunk, only when it carries some. */
const AttachmentList = lazy(() =>
  import('./attachments/attachment-list').then(({ AttachmentList: list }) => ({ default: list })),
);
import { AttachmentsContext, useAttachments } from './attachments/attachments-context';
import { useAttachmentsContextValue, useComposerAttachments } from './attachments/use-attachments-wiring';
import { rowKey } from './row-key';
import { useReadReporting, type PositionStore } from './use-read-reporting';

/**
 * The side panel of a thread (docs/contracts/phase-2.md, flow 1 "Threads"; docs/design: Thread): the root message, the
 * number of replies, the replies as a virtualized list of the same rows as the channel's, and a small composer whose
 * formatting toolbar starts closed, with the box that also sends the reply to the channel. Loaded as its own chunk,
 * when a thread is first opened.
 */
export function ThreadPanel({
  api,
  orgId,
  conversationId,
  channelName,
  root,
  rootHidden = false,
  threadId,
  pending,
  authorName,
  mentionName,
  ownAccountId,
  ownName,
  locale,
  readOn,
  canReply,
  followOverride,
  onFollowingChange,
  initialPosition,
  editing,
  editingId,
  reacting,
  pinning,
  saving,
  focusMessageId,
  onClose,
}: {
  api: MessagingApi;
  orgId: string;
  /** The conversation the root is in (the thread's parent). */
  conversationId: string;
  channelName: string;
  /** The root as the channel's list has it now; undefined when it is not loaded (a thread opened from a reference row). */
  root: Message | undefined;
  /** Plan limits (step 20): the plan hides the root message, so a placeholder takes its place. */
  rootHidden?: boolean;
  /** The thread's conversation id; undefined until its first reply is sent. */
  threadId: string | undefined;
  pending: ReturnType<typeof usePendingMessages>;
  authorName: (accountId: string) => string;
  mentionName?: ((accountId: string) => string | undefined) | undefined;
  ownAccountId: string | undefined;
  ownName: string;
  locale: Locale;
  /** The server has read state on: the panel reports how far the replies were shown. */
  readOn: boolean;
  /** There is a composer to write in (the conversation is not archived or only previewed). */
  canReply: boolean;
  /**
   * What the person chose in this session, if they did. The server has no read of whether a person follows a thread
   * yet, so without a choice the panel assumes what the server does by itself: the root's author and anyone who replied
   * follow it.
   */
  followOverride: boolean | undefined;
  onFollowingChange: (follow: boolean) => Promise<boolean>;
  /** The person's position in the thread when the client knows it (from the followed threads); else it starts at 0. */
  initialPosition?: { lastReadSeq: number; version: number } | undefined;
  /** The replies can be edited, deleted, reacted to and pinned as the channel's messages (absent: they cannot). */
  editing?: MessageEditing | undefined;
  editingId?: string | undefined;
  reacting?: MessageReacting | undefined;
  pinning?: MessagePinning | undefined;
  saving?: MessageSaving | undefined;
  /** A reply to scroll to and mark once it is in the list (the original of a forwarded copy). */
  focusMessageId?: string | undefined;
  /** `returnFocus`: closed from the keyboard, so the summary that opened the panel takes the focus back. */
  onClose: (returnFocus: boolean) => void;
}) {
  const t = useTranslate(messages);
  const tp = useTranslate(planLimitsMessages);
  const titleId = useId();
  const closeRef = useRef<HTMLButtonElement>(null);
  // The panel opens with the focus on its close button, so the keyboard reaches it at once.
  useEffect(() => {
    closeRef.current?.focus({ preventScroll: true });
  }, []);

  const listRef = useRef<MessageListHandle>(null);
  const focusDone = useRef<string>(undefined);
  const rootId = root?.id;
  const query = useChannelMessages(api, orgId, threadId ?? '', threadId !== undefined);
  const confirmed = useMemo(() => oldestFirst(query.data), [query.data]);
  const pendingHere = pending.forChannel(rootId ?? '');
  const { prune } = pending;
  useEffect(() => {
    if (rootId !== undefined) prune(rootId, new Set(confirmed.map((message) => message.id)));
  }, [confirmed, rootId, prune]);
  const rows = useMemo<Row[]>(() => {
    const known = new Set(confirmed.map((message) => message.id));
    const knownClient = new Set(confirmed.map((message) => message.clientMessageId));
    // Confirmed replies that a fetched page does not have yet are drawn from the pending list.
    const overlay = pendingHere.flatMap((item) =>
      item.message && !known.has(item.message.id)
        ? [{ key: rowKey(item.message), message: item.message, overlay: true }]
        : [],
    );
    const unsent = pendingHere
      .filter((item) => item.status !== 'confirmed' && !knownClient.has(item.clientMessageId))
      .map((item) => ({
        key: rowKey({ authorAccountId: ownAccountId ?? '', clientMessageId: item.clientMessageId, id: '' }),
        pending: item,
      }));
    return [
      ...confirmed.map((message) => ({ key: rowKey(message) || message.id, message })),
      ...overlay,
      ...unsent,
    ];
  }, [confirmed, pendingHere, ownAccountId]);

  // The reply a forwarded copy points to is scrolled to and marked, once, when it is in the list.
  const focusLoaded =
    focusMessageId !== undefined && rows.some((row) => row.message?.id === focusMessageId)
      ? focusMessageId
      : undefined;
  useEffect(() => {
    if (focusLoaded === undefined || focusDone.current === focusLoaded) return;
    focusDone.current = focusLoaded;
    listRef.current?.jumpTo(focusLoaded);
  }, [focusLoaded]);

  const { fetchNextPage, fetchNewer } = query;
  const loadEarlier = useCallback(() => {
    void fetchNextPage();
  }, [fetchNextPage]);
  const loadNewer = useCallback(() => {
    void fetchNewer();
  }, [fetchNewer]);
  const { retry: retryReply, discard: discardReply } = pending;
  const retry = useCallback(
    (clientMessageId: string) => {
      if (rootId !== undefined) retryReply(rootId, clientMessageId);
    },
    [retryReply, rootId],
  );
  const discard = useCallback(
    (clientMessageId: string) => {
      if (rootId !== undefined) discardReply(rootId, clientMessageId);
    },
    [discardReply, rootId],
  );
  // A reply that could not be sent because the channel needs joining has no thread-specific way out: it can be retried
  // or discarded, and the join is offered in the channel.
  const noJoin = useCallback(() => undefined, []);

  // Thread read state: a thread has no row in the conversation list, so the position is kept here (it starts at 0,
  // version 0, docs/contracts/phase-2.md, "Thread read state"). The newest reply on screen is reported as in a channel.
  const queryClient = useQueryClient();
  const position = useRef(initialPosition ?? { lastReadSeq: 0, version: 0 });
  const store = useMemo<PositionStore>(
    () => ({
      get: () => position.current,
      adopt: (incoming) => {
        position.current = mergePosition(position.current, incoming);
        // The followed threads and the sidebar's marker show what is unread now.
        scheduleThreadsRefresh(queryClient, orgId);
      },
    }),
    [queryClient, orgId],
  );
  const report = useReadReporting({
    api,
    orgId,
    conversationId: threadId ?? '',
    enabled: readOn && threadId !== undefined,
    ownAccountId,
    store,
  });
  const viewed = useCallback(
    (highest: number) => {
      report(highest);
    },
    [report],
  );

  const [alsoSend, setAlsoSend] = useState(false);
  const alsoId = useId();
  // A reply can be scheduled too (Phase 2 step 18); the off-hours warning belongs to the channel's own composer.
  const { schedule: replySchedule } = useComposerSchedule({
    api,
    orgId,
    conversationId,
    isDirect: false,
    nameOf: authorName,
    target: { threadRootMessageId: root?.id, alsoSendToChannel: alsoSend },
    onScheduled: () => {
      setAlsoSend(false);
    },
  });
  const [followError, setFollowError] = useState(false);
  const [followBusy, setFollowBusy] = useState(false);

  const following =
    root?.thread?.following ??
    followOverride ??
    (ownAccountId !== undefined &&
      (root?.authorAccountId === ownAccountId ||
        pendingHere.length > 0 ||
        confirmed.some((message) => message.authorAccountId === ownAccountId)));
  const replyCount = root?.thread?.replyCount ?? rows.length;
  const rootName = root?.authorAccountId ? authorName(root.authorAccountId) : '';
  const now = new Date();
  // Attachments (Phase 2 step 22): replies upload to the thread's parent conversation.
  const attachmentsValue = useAttachmentsContextValue(api, orgId, ownAccountId);
  const composerAttachments = useComposerAttachments(api, orgId, conversationId);

  return (
    <AttachmentsContext.Provider value={attachmentsValue}>
      <aside
        className="bm-thread"
        aria-labelledby={titleId}
        onKeyDown={(event: KeyboardEvent) => {
          if (event.key !== 'Escape' || event.defaultPrevented) return;
          event.stopPropagation();
          onClose(true);
        }}
      >
        <header className="bm-thread__head">
          <h3 id={titleId} className="bm-thread__title">
            {t('thread')}
          </h3>
          <span className="ph-muted bm-thread__channel"># {channelName}</span>
          {threadId !== undefined && (
            <button
              type="button"
              className="bm-thread__follow"
              disabled={followBusy}
              onClick={() => {
                setFollowBusy(true);
                setFollowError(false);
                void onFollowingChange(!following)
                  .then((done) => {
                    setFollowError(!done);
                  })
                  .finally(() => {
                    setFollowBusy(false);
                  });
              }}
            >
              {following ? t('unfollowThread') : t('followThread')}
            </button>
          )}
          <button
            ref={closeRef}
            type="button"
            className="bm-thread__close"
            aria-label={t('closeThread')}
            onClick={() => {
              onClose(true);
            }}
          >
            {t('close')}
          </button>
        </header>
        {followError && <Alert>{t('threadFollowFailed')}</Alert>}
        {root ? (
          <div className="bm-thread__root">
            <ThreadRoot
              message={root}
              name={root.authorAccountId === ownAccountId ? ownName : rootName}
              mentionName={mentionName}
              nameOf={(accountId) => (accountId === ownAccountId ? ownName : authorName(accountId))}
              locale={locale}
              now={now}
            />
          </div>
        ) : (
          <p className="ph-muted bm-thread__note">
            {rootHidden ? tp('hiddenByPlan') : t('threadRootUnknown')}
          </p>
        )}
        {replyCount > 0 && (
          <p className="bm-thread__count">
            {replyCount === 1
              ? t('replyCountOne')
              : t('replyCount', { count: formatCount(replyCount, locale) })}
          </p>
        )}
        {threadId !== undefined && query.isPending && (
          <Status>
            <Spinner />
            {t('loading')}
          </Status>
        )}
        {threadId !== undefined && query.isError && !query.data && (
          <div className="bm-stack">
            <Alert>{t('threadLoadFailed')}</Alert>
            <Button
              onClick={() => {
                void query.refetch();
              }}
            >
              {t('tryAgain')}
            </Button>
          </div>
        )}
        {(threadId === undefined || query.data) && rows.length > 0 && (
          <MessageList
            channelName={channelName}
            label={t('threadMessagesLabel')}
            rows={rows}
            hasEarlier={query.hasNextPage}
            loadingEarlier={query.isFetchingNextPage}
            onLoadEarlier={loadEarlier}
            hasNewer={query.hasPreviousPage}
            loadingNewer={query.isFetchingPreviousPage}
            onLoadNewer={loadNewer}
            authorName={authorName}
            mentionName={mentionName}
            ownAccountId={ownAccountId}
            ownName={ownName}
            locale={locale}
            onRetry={retry}
            onDiscard={discard}
            onJoin={noJoin}
            onViewed={readOn && threadId !== undefined ? viewed : undefined}
            detached={query.detached}
            editing={editing}
            editingId={editingId}
            reacting={reacting}
            pinning={pinning}
            saving={saving}
            ref={listRef}
          />
        )}
        {(threadId === undefined || query.data) && rows.length === 0 && <div className="bm-thread__spacer" />}
        {canReply && root && (
          <Composer
            compact
            schedule={replySchedule}
            channelName={channelName}
            label={t('threadReplyLabel')}
            placeholder={t('threadReplyPlaceholder')}
            extra={
              <label className="bm-thread__also" htmlFor={alsoId}>
                <input
                  id={alsoId}
                  type="checkbox"
                  checked={alsoSend}
                  onChange={(event) => {
                    setAlsoSend(event.target.checked);
                  }}
                />
                {t('alsoSendToChannel')}
              </label>
            }
            attachments={composerAttachments}
            onSend={(text, blocks, files) => {
              pending.sendReply(conversationId, root.id, text, blocks, alsoSend, files);
              setAlsoSend(false);
            }}
          />
        )}
      </aside>
    </AttachmentsContext.Provider>
  );
}

/** The root at the top of the panel: author, time and content, or the tombstone of a deleted root. */
function ThreadRoot({
  message,
  name,
  mentionName,
  nameOf,
  locale,
  now,
}: {
  message: Message;
  name: string;
  /** Names the author of a forwarded root's original. */
  nameOf: (accountId: string) => string;
  mentionName: ((accountId: string) => string | undefined) | undefined;
  locale: Locale;
  now: Date;
}) {
  const t = useTranslate(messages);
  const headId = useId();
  const attachmentsOn = useAttachments() !== null;
  const forward = message.forward;
  const files =
    attachmentsOn && !(forward && (forward.deleted || forward.hidden === true))
      ? message.attachments
      : undefined;
  if (message.deletedAt) {
    return (
      <div className="bm-message bm-message--deleted">
        <p className="bm-tombstone">{t('messageDeleted')}</p>
      </div>
    );
  }

  return (
    // An article like the messages in the list: it is where the focus goes when the last file of the message is deleted.
    <div className="bm-message bm-thread__rootmessage" role="article" aria-labelledby={headId} tabIndex={-1}>
      <Avatar name={name} toneKey={message.authorAccountId} shape="square" size="lg" />
      <div className="bm-message__body">
        <p className="bm-message__head" id={headId}>
          <b>{name}</b>{' '}
          <time className="ph-muted" dateTime={message.createdAt}>
            {formatMessageTime(new Date(message.createdAt), locale, now)}
          </time>
          {message.editedAt && !message.forward && <span className="ph-muted"> · {t('edited')}</span>}
        </p>
        {/* Plain text or our own blocks, never markup: React escapes both. */}
        {message.forward ? (
          <ForwardedContent
            message={message}
            forward={message.forward}
            nameOf={nameOf}
            mentionName={mentionName}
            locale={locale}
            onGoToOriginal={undefined}
          />
        ) : message.text === '' && files && files.length > 0 ? null : config.richTextEnabled ? (
          <MessageBody
            blocks={message.blocks}
            text={message.text}
            sending={false}
            {...(mentionName ? { mentionName } : {})}
          />
        ) : (
          <p className="bm-text">{message.text}</p>
        )}
        {files && files.length > 0 && (
          <Suspense fallback={null}>
            <AttachmentList
              files={files}
              messageId={message.id}
              authorAccountId={message.forward ? '' : message.authorAccountId}
            />
          </Suspense>
        )}
      </div>
    </div>
  );
}
