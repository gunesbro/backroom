import { memo, useEffect, useId, useMemo, useRef, useState } from 'react';
import { useVirtualizer } from '@tanstack/react-virtual';
import type { Locale } from '@backroom/i18n';
import { Alert, Avatar, Button, Spinner, Status } from '@backroom/ui';
import { config } from '@/config';
import { EmojiText } from '@/features/emoji';
import { useTranslate } from '@/shared/locale';
import type { Channel, MessagingApi } from '../api';
import { conversationErrorText } from '../conversation-errors';
import { messages, type MessageKey } from '../messages';
import { hasNoVisibleMessages } from '../plan-limits/boundary';
import { planLimitsMessages } from '../plan-limits/plan-limits-messages';
import { MAX_UNREAD } from '../read-state';
import { allDmsMessages, type AllDmsMessageKey } from './messages';
import {
  ALL_DMS_FILTERS,
  MAX_QUERY_LENGTH,
  isUnreadUnavailable,
  useAllDms,
  useDebouncedQuery,
  type AllDmsFilter,
} from './list';
import { formatRowTime } from './row-time';
import './all-dms.css';

const ESTIMATED_ITEM_HEIGHT = 60;
/** The next page is read when the view comes within this many rows of the end. */
const LOAD_AHEAD = 4;

const FILTER_TEXT = {
  all: 'filterAll',
  unread: 'filterUnread',
  groups: 'filterGroups',
  people: 'filterPeople',
  starred: 'filterStarred',
  muted: 'filterMuted',
} as const;

/**
 * "Tüm DM'ler" (docs/design: AllDM): every DM and group DM of the person, with filters and a search by a participant's
 * name, in the main area. Pages are read as the list is scrolled and only the rows in view are drawn. Loaded as its own
 * chunk, and only with the sidebar prefs flag.
 */
export function AllDmsView({
  api,
  orgId,
  locale,
  titleOf,
  ownAccountId,
  authorName,
  isNameKnown,
  onNeedNames,
  onOpen,
  onNew,
}: {
  api: MessagingApi;
  orgId: string;
  locale: Locale;
  /** What a conversation is called (a DM by its person, a group by its people). */
  titleOf: (conversation: Channel) => string;
  /** The signed-in person's account, if known: their own messages read "Sen: …". */
  ownAccountId: string | undefined;
  /** A person's display name, if loaded. */
  authorName: (accountId: string) => string | undefined;
  /** Whether a participant's name is loaded (the members load page by page). */
  isNameKnown: (accountId: string) => boolean;
  /** Asks for the next page of member names; the workspace limits how far it goes. */
  onNeedNames: () => void;
  onOpen: (conversation: Channel) => void;
  onNew: () => void;
}) {
  const t = useTranslate(messages);
  const ta = useTranslate(allDmsMessages);
  const headingId = useId();
  const [filter, setFilter] = useState<AllDmsFilter>('all');
  const [raw, setRaw] = useState('');
  const [unreadUnavailable, setUnreadUnavailable] = useState(false);
  const q = useDebouncedQuery(raw);
  const query = useAllDms(api, orgId, filter, q, true);
  const { error, isError, data } = query;
  // The server cannot filter by unread: the chip goes away and the plain list comes back.
  useEffect(() => {
    if (filter === 'unread' && isError && isUnreadUnavailable(error)) {
      setUnreadUnavailable(true);
      setFilter('all');
    }
  }, [filter, isError, error]);
  const showUnread = config.readStateEnabled && !unreadUnavailable;
  const filters = ALL_DMS_FILTERS.filter((entry) => entry !== 'unread' || showUnread);

  const items = useMemo(() => data?.pages.flatMap((page) => page.conversations) ?? [], [data]);
  const unknownName = items.some(
    (item) =>
      (item.participantAccountIds ?? []).some((accountId) => !isNameKnown(accountId)) ||
      (item.preview !== undefined && !isNameKnown(item.preview.authorAccountId)),
  );
  useEffect(() => {
    if (unknownName) onNeedNames();
  }, [unknownName, onNeedNames, items.length]);

  const scrollRef = useRef<HTMLDivElement>(null);
  // The virtualizer is used only in this component and its functions are not passed to memoized children.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: items.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => ESTIMATED_ITEM_HEIGHT,
    getItemKey: (index) => items[index]?.id ?? index,
    overscan: 6,
  });
  const virtualItems = virtualizer.getVirtualItems();
  const lastIndex = virtualItems.at(-1)?.index ?? -1;
  const { hasNextPage, isFetching, isFetchNextPageError, fetchNextPage } = query;
  useEffect(() => {
    // Not while anything is being read (a refresh in place must not be cancelled by the next page), and a page that
    // failed is asked for again by the person (the button below), not in a loop.
    if (hasNextPage && !isFetching && !isFetchNextPageError && lastIndex >= items.length - LOAD_AHEAD) {
      void fetchNextPage({ cancelRefetch: false });
    }
  }, [hasNextPage, isFetching, isFetchNextPageError, lastIndex, items.length, fetchNextPage]);
  // A new filter or search starts at the top of its list.
  useEffect(() => {
    if (scrollRef.current) scrollRef.current.scrollTop = 0;
  }, [filter, q]);

  const searching = q !== '';
  return (
    <section className="bm-alldms" aria-labelledby={headingId}>
      <header className="bm-alldms__head">
        <h2 id={headingId} className="bm-alldms__title">
          {t('directMessages')}
        </h2>
        <Button onClick={onNew}>{t('newMessage')}</Button>
      </header>
      <div className="bm-alldms__tools">
        <input
          type="search"
          className="bm-alldms__search"
          aria-label={ta('searchLabel')}
          placeholder={ta('searchLabel')}
          maxLength={MAX_QUERY_LENGTH}
          autoComplete="off"
          value={raw}
          onChange={(event) => {
            setRaw(event.target.value);
          }}
        />
        <div className="bm-alldms__filters" role="group" aria-label={ta('filterLabel')}>
          {filters.map((entry) => (
            <button
              key={entry}
              type="button"
              aria-pressed={filter === entry}
              onClick={() => {
                setFilter(entry);
              }}
            >
              {ta(FILTER_TEXT[entry])}
            </button>
          ))}
        </div>
      </div>
      {query.isPending && (
        <Status>
          <Spinner />
          {t('loading')}
        </Status>
      )}
      {query.isError && !data && !(filter === 'unread' && isUnreadUnavailable(query.error)) && (
        <div className="bm-stack">
          <Alert>{errorText(query.error, t, ta, locale)}</Alert>
          <Button
            onClick={() => {
              void query.refetch();
            }}
          >
            {t('tryAgain')}
          </Button>
        </div>
      )}
      {data && items.length === 0 && !hasNextPage && (
        <p className="ph-muted bm-empty">{ta(searching || filter !== 'all' ? 'emptyMatch' : 'empty')}</p>
      )}
      {data && items.length > 0 && (
        <div ref={scrollRef} className="bm-alldms__scroll" aria-busy={query.isPlaceholderData}>
          <ul className="bm-alldms__list" style={{ height: virtualizer.getTotalSize() }}>
            {virtualItems.map((virtual) => {
              const conversation = items[virtual.index];
              if (!conversation) return null;
              return (
                <li
                  key={conversation.id}
                  ref={virtualizer.measureElement}
                  data-index={virtual.index}
                  className="bm-alldms__item"
                  aria-posinset={virtual.index + 1}
                  aria-setsize={hasNextPage ? -1 : items.length}
                  style={{ transform: `translateY(${String(virtual.start)}px)` }}
                >
                  <DmRow
                    conversation={conversation}
                    title={titleOf(conversation)}
                    locale={locale}
                    ownAccountId={ownAccountId}
                    authorName={authorName}
                    onOpen={onOpen}
                  />
                </li>
              );
            })}
          </ul>
          {isError && (
            <div className="bm-stack">
              <Alert>{errorText(query.error, t, ta, locale)}</Alert>
              <Button
                onClick={() => {
                  // A refresh that failed is read again as a whole; only a failed next page asks for that page.
                  void (isFetchNextPageError ? fetchNextPage() : query.refetch());
                }}
              >
                {t('tryAgain')}
              </Button>
            </div>
          )}
          {query.isFetchingNextPage && (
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

function errorText(
  error: unknown,
  t: (key: MessageKey) => string,
  ta: (key: AllDmsMessageKey) => string,
  locale: Locale,
): string {
  const text = conversationErrorText(error, t, locale);
  return text === t('generic') ? ta('loadFailed') : text;
}

const iconProps = {
  viewBox: '0 0 24 24',
  width: 14,
  height: 14,
  fill: 'none',
  stroke: 'currentColor',
  strokeWidth: 1.9,
  strokeLinecap: 'round',
  strokeLinejoin: 'round',
} as const;

/**
 * One DM or group DM (docs/design: AllDM): a person's avatar, or the number of people of a group; the name, a star
 * when starred, the unread count, and a muted mark. A muted row is faded. Memoized: one change draws one row.
 */
const DmRow = memo(function DmRow({
  conversation,
  title,
  locale,
  ownAccountId,
  authorName,
  onOpen,
}: {
  conversation: Channel;
  title: string;
  locale: Locale;
  ownAccountId: string | undefined;
  authorName: (accountId: string) => string | undefined;
  onOpen: (conversation: Channel) => void;
}) {
  const t = useTranslate(messages);
  const ta = useTranslate(allDmsMessages);
  const tp = useTranslate(planLimitsMessages);
  const group = conversation.kind === 'group_dm';
  const people = (conversation.participantAccountIds?.length ?? 0) + 1;
  const count = config.readStateEnabled ? (conversation.readState?.unreadCount ?? 0) : 0;
  const muted = conversation.prefs?.muted === true;
  const preview = conversation.preview;
  const own = preview !== undefined && preview.authorAccountId === ownAccountId;
  // Design: "Sen: …" for the person's own message, "Mert: …" (first name) for another's in a group, plain in a 1:1 DM.
  const previewText =
    preview === undefined
      ? undefined
      : own
        ? ta('previewOwn', { text: preview.text })
        : group
          ? ta('previewBy', {
              name: (authorName(preview.authorAccountId) ?? t('member')).split(/\s+/)[0] ?? '',
              text: preview.text,
            })
          : preview.text;
  const noVisible = previewText === undefined && hasNoVisibleMessages(conversation);
  const sentAt = conversation.lastMessageAt === undefined ? undefined : new Date(conversation.lastMessageAt);
  const classNames = ['bm-alldms__open'];
  if (count > 0) classNames.push('bm-alldms__open--unread');
  if (muted) classNames.push('bm-alldms__open--muted');
  return (
    <button
      type="button"
      className={classNames.join(' ')}
      onClick={() => {
        onOpen(conversation);
      }}
    >
      <span className="bm-alldms__mark">
        {group ? (
          <span className="bm-group-mark" aria-hidden="true">
            {people}
          </span>
        ) : (
          <Avatar name={title} toneKey={conversation.participantAccountIds?.[0]} size="sm" />
        )}
      </span>
      <span className="bm-alldms__text">
        <span className="bm-alldms__name">
          {group && (
            <>
              <span className="bm-sr-only">{t('groupMessageLabel', { count: people })}</span>{' '}
            </>
          )}
          {title}
          {conversation.prefs?.starred === true && (
            <svg {...iconProps} className="bm-alldms__flag" role="img" aria-label={ta('starred')}>
              <path d="M12 3l2.7 5.6 6.1.9-4.4 4.3 1 6.1L12 17l-5.4 2.9 1-6.1-4.4-4.3 6.1-.9z" />
            </svg>
          )}
        </span>
        {noVisible && <span className="bm-alldms__preview ph-muted">{tp('noVisibleMessages')}</span>}
        {previewText !== undefined && (
          // Plain text, never markup: React escapes it; emoji are drawn as images of our set.
          <span className="bm-alldms__preview ph-muted">
            <EmojiText text={previewText} />
          </span>
        )}
      </span>
      <span className="bm-alldms__end">
        {sentAt && (
          <time className="bm-alldms__time ph-muted" dateTime={conversation.lastMessageAt}>
            {formatRowTime(sentAt, locale, new Date())}
          </time>
        )}
        <span className="bm-alldms__marks">
          {muted && (
            <svg {...iconProps} className="bm-alldms__flag" role="img" aria-label={ta('muted')}>
              <path d="M13.7 21a2 2 0 0 1-3.4 0M18.6 13A17 17 0 0 1 18 8M6.3 6.3A6 6 0 0 0 6 8c0 7-3 9-3 9h14M18 8a6 6 0 0 0-9.3-5M2 2l20 20" />
            </svg>
          )}
          {count > 0 && (
            <span className="bm-badge">
              <span aria-hidden="true">{count >= MAX_UNREAD ? '99+' : count}</span>
              <span className="bm-sr-only">
                {count >= MAX_UNREAD
                  ? t('unreadMessagesMore')
                  : count === 1
                    ? t('unreadMessagesOne')
                    : t('unreadMessagesMany', { count })}
              </span>
            </span>
          )}
        </span>
      </span>
    </button>
  );
});
