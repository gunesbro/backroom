import { memo, useEffect, useId, useRef, useState } from 'react';
import { useVirtualizer } from '@tanstack/react-virtual';
import { formatMessageTime, type Locale } from '@backroom/i18n';
import { Alert, Button, Icon, Spinner, Status } from '@backroom/ui';
import { config } from '@/config';
import { EmojiText } from '@/features/emoji';
import { useTranslate } from '@/shared/locale';
import { attachmentMessages } from './attachments/attachments-messages';
import { textOrFiles } from './attachments/file-summary';
import type { Channel, FollowedThread, MessagingApi } from './api';
import { ChannelMark } from './channel-mark';
import { messages } from './messages';
import { planLimitsMessages } from './plan-limits/plan-limits-messages';
import { MAX_UNREAD } from './read-state';
import { formatCount } from './reply-count';
import { useFollowedThreads, useThreadRoot } from './threads-list';

/** A row before it is measured: the channel line, the root's author and up to two lines of its text, the counts. */
const ESTIMATED_ITEM_HEIGHT = 96;
/** The next page is read when the view comes within this many items of the end. */
const LOAD_AHEAD = 4;

/**
 * The threads the person follows (docs/contracts/phase-2.md, flow 1 "Followed threads"), newest reply first, in the
 * main area. Pages are read as the list is scrolled and only the items in view are drawn (and ask for their root).
 * Pressing an item opens its conversation with the thread's panel. Loaded as its own chunk.
 */
export function ThreadsView({
  api,
  orgId,
  conversation,
  titleOf,
  authorName,
  locale,
  onOpen,
}: {
  api: MessagingApi;
  orgId: string;
  /** The conversation as the sidebar lists it, if the client knows it. */
  conversation: (conversationId: string) => Channel | undefined;
  /** What a conversation is called (a DM has no name: its person's). */
  titleOf: (conversation: Channel) => string;
  authorName: (accountId: string) => string;
  locale: Locale;
  onOpen: (thread: FollowedThread) => void;
}) {
  const t = useTranslate(messages);
  const headingId = useId();
  const [unreadOnly, setUnreadOnly] = useState(false);
  const query = useFollowedThreads(api, orgId, unreadOnly);
  const items = query.data?.pages.flatMap((page) => page.threads) ?? [];
  const scrollRef = useRef<HTMLDivElement>(null);
  // The virtualizer is used only in this component and its functions are not passed to memoized children.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: items.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => ESTIMATED_ITEM_HEIGHT,
    getItemKey: (index) => items[index]?.threadId ?? index,
    overscan: 6,
  });
  const virtualItems = virtualizer.getVirtualItems();
  const lastIndex = virtualItems.at(-1)?.index ?? -1;
  const { hasNextPage, isFetchingNextPage, isError, fetchNextPage } = query;
  useEffect(() => {
    // A page that failed is asked for again by the person (the button below), not in a loop.
    if (hasNextPage && !isFetchingNextPage && !isError && lastIndex >= items.length - LOAD_AHEAD) {
      void fetchNextPage();
    }
  }, [hasNextPage, isFetchingNextPage, isError, lastIndex, items.length, fetchNextPage]);

  return (
    <section className="bm-threads" aria-labelledby={headingId}>
      <header className="bm-threads__head">
        <h2 id={headingId} className="bm-threads__title">
          <Icon name="threads" size={16} /> {t('threads')}
        </h2>
        <div className="bm-threads__filter" role="group" aria-label={t('threadsFilter')}>
          <button
            type="button"
            aria-pressed={!unreadOnly}
            onClick={() => {
              setUnreadOnly(false);
            }}
          >
            {t('threadsAll')}
          </button>
          <button
            type="button"
            aria-pressed={unreadOnly}
            onClick={() => {
              setUnreadOnly(true);
            }}
          >
            {t('threadsUnreadOnly')}
          </button>
        </div>
      </header>
      {query.isPending && (
        <Status>
          <Spinner />
          {t('loading')}
        </Status>
      )}
      {query.isError && !query.data && (
        <div className="bm-stack">
          <Alert>{t('threadsLoadFailed')}</Alert>
          <Button
            onClick={() => {
              void query.refetch();
            }}
          >
            {t('tryAgain')}
          </Button>
        </div>
      )}
      {query.data && items.length === 0 && (
        <p className="ph-muted bm-empty">{t(unreadOnly ? 'threadsEmptyUnread' : 'threadsEmpty')}</p>
      )}
      {query.data && items.length > 0 && (
        <div ref={scrollRef} className="bm-threads__scroll">
          <ul className="bm-threads__list" style={{ height: virtualizer.getTotalSize() }}>
            {virtualItems.map((virtual) => {
              const thread = items[virtual.index];
              if (!thread) return null;
              return (
                <li
                  key={thread.threadId}
                  ref={virtualizer.measureElement}
                  data-index={virtual.index}
                  className="bm-threads__item"
                  aria-posinset={virtual.index + 1}
                  aria-setsize={hasNextPage ? -1 : items.length}
                  style={{ transform: `translateY(${String(virtual.start)}px)` }}
                >
                  <ThreadItem
                    api={api}
                    orgId={orgId}
                    thread={thread}
                    conversation={conversation(thread.conversationId)}
                    titleOf={titleOf}
                    authorName={authorName}
                    locale={locale}
                    onOpen={onOpen}
                  />
                </li>
              );
            })}
          </ul>
          {isError && (
            <div className="bm-stack">
              <Alert>{t('threadsLoadFailed')}</Alert>
              <Button
                onClick={() => {
                  void fetchNextPage();
                }}
              >
                {t('tryAgain')}
              </Button>
            </div>
          )}
          {isFetchingNextPage && (
            <Status>
              <Spinner />
              {t('loading')}
            </Status>
          )}
        </div>
      )}
    </section>
  );
}

/** One followed thread: where it is, its root, how many replies and when the latest came, and what is unread. */
const ThreadItem = memo(function ThreadItem({
  api,
  orgId,
  thread,
  conversation,
  titleOf,
  authorName,
  locale,
  onOpen,
}: {
  api: MessagingApi;
  orgId: string;
  thread: FollowedThread;
  conversation: Channel | undefined;
  titleOf: (conversation: Channel) => string;
  authorName: (accountId: string) => string;
  locale: Locale;
  onOpen: (thread: FollowedThread) => void;
}) {
  const t = useTranslate(messages);
  const tp = useTranslate(planLimitsMessages);
  const ta = useTranslate(attachmentMessages);
  const hidden = config.planLimitsEnabled && thread.rootHidden === true;
  const root = useThreadRoot(api, orgId, thread, !hidden);
  const unread = thread.readState.unreadCount;
  const count =
    thread.replyCount === 1
      ? t('replyCountOne')
      : t('replyCount', { count: formatCount(thread.replyCount, locale) });
  const rootMessage = root.data;
  return (
    <button
      type="button"
      className={unread > 0 ? 'bm-threads__open bm-threads__open--unread' : 'bm-threads__open'}
      onClick={() => {
        onOpen(thread);
      }}
    >
      <span className="bm-threads__where ph-muted">
        {conversation ? (
          <>
            {conversation.kind !== 'dm' && conversation.kind !== 'group_dm' && (
              <ChannelMark
                isPrivate={conversation.kind === 'private_channel'}
                label={t('privateChannel')}
                size={12}
              />
            )}{' '}
            {titleOf(conversation)}
          </>
        ) : (
          t('thread')
        )}
      </span>
      {hidden ? (
        <span className="bm-threads__text ph-muted">{tp('hiddenByPlan')}</span>
      ) : rootMessage?.deletedAt ? (
        <span className="bm-threads__text ph-muted">{t('messageDeleted')}</span>
      ) : rootMessage ? (
        <>
          <span className="bm-threads__author">{authorName(rootMessage.authorAccountId)}</span>
          {/* Plain text, never markup: React escapes it; emoji are drawn as images of our set. */}
          <span className="bm-threads__text">
            <EmojiText text={textOrFiles(rootMessage, rootMessage.text, ta)} />
          </span>
        </>
      ) : (
        <span className="bm-threads__text ph-muted">
          {root.isError ? t('messageUnavailable') : t('loading')}
        </span>
      )}
      <span className="bm-threads__meta">
        <b>{count}</b>
        <span className="ph-muted">
          {' '}
          ·{' '}
          {t('threadLastReply', {
            time: formatMessageTime(new Date(thread.lastReplyAt), locale, new Date()),
          })}
        </span>
        {unread > 0 && (
          <span className="bm-badge">
            <span aria-hidden="true">{unread >= MAX_UNREAD ? '99+' : unread}</span>
            <span className="bm-sr-only">
              {unread >= MAX_UNREAD
                ? t('unreadMessagesMore')
                : unread === 1
                  ? t('unreadMessagesOne')
                  : t('unreadMessagesMany', { count: unread })}
            </span>
          </span>
        )}
      </span>
    </button>
  );
});
