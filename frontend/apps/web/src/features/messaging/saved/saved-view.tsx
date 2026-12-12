import { memo, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { useVirtualizer } from '@tanstack/react-virtual';
import { formatDateTime, formatMessageTime, type Locale } from '@backroom/i18n';
import { Alert, Button, Icon, MenuButton, Spinner, Status } from '@backroom/ui';
import { EmojiText } from '@/features/emoji';
import { ApiError } from '@/shared/http';
import { useTranslate } from '@/shared/locale';
import type { Channel, Message, MessagingApi } from '../api';
import { ChannelMark } from '../channel-mark';
import { messages } from '../messages';
import { savedMenuEntries } from './saved-entries';
import { savedMessages } from './saved-messages';
import { markSavedUnavailable, useSavedList } from './saved-cache';
import type { MessageSaving, SavedApi, SavedItem, SavedTab } from './types';
import { useMessageSaving } from './use-message-saving';
import { attachmentMessages } from '../attachments/attachments-messages';
import { textOrFiles } from '../attachments/file-summary';
import './saved.css';

/** A row before it is measured: the conversation line, the author line and up to two lines of text. */
const ESTIMATED_ITEM_HEIGHT = 108;
/** The next page is read when the view comes within this many items of the end. */
const LOAD_AHEAD = 4;
const TABS: readonly SavedTab[] = ['saved', 'reminders'];

/** What a saved message says: a copy shows the original's text (or that it was deleted) after its note. */
function textOf(message: Message, deleted: string, ta: Parameters<typeof textOrFiles>[2]): string {
  const forward = message.forward;
  if (!forward) return textOrFiles(message, message.text, ta);
  const original = forward.deleted ? deleted : (forward.text ?? '');
  const shown = original === '' && !forward.deleted ? textOrFiles(message, '', ta) : original;
  return message.text === '' ? shown : `${message.text} · ${shown}`;
}

/** The message as the menu needs it: carrying its saved state, which the item always has. */
function savedMessageOf(item: SavedItem): Message {
  return item.message.saved === undefined
    ? { ...item.message, saved: item.remindAt === undefined ? {} : { remindAt: item.remindAt } }
    : item.message;
}

/**
 * "Kaydedilenler" (docs/design: Main, the sidebar's fixed entry; docs/contracts/phase-2.md, "Pins and saved messages"):
 * the person's saved messages, newest saved first, and the Reminders tab with the pending reminders, soonest first.
 * Pages are read as the list is scrolled and only the items in view are drawn. Pressing an item goes to the message in
 * its conversation; each item can be removed and its reminder changed or cleared. Loaded as its own chunk.
 */
export function SavedView({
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
  /** Goes to the message in its conversation. */
  onOpen: (item: SavedItem) => void;
}) {
  const t = useTranslate(savedMessages);
  const headingId = useId();
  const panelId = useId();
  const [tab, setTab] = useState<SavedTab>('saved');
  const [problem, setProblem] = useState('');
  const { saving, dialog } = useMessageSaving({ api, orgId, onError: setProblem });
  const tabRefs = useRef(new Map<SavedTab, HTMLButtonElement>());
  const savedApi = api.saved;
  if (!savedApi) return null;

  const moveTab = (event: KeyboardEvent, from: SavedTab) => {
    const step = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
    if (step === 0 && event.key !== 'Home' && event.key !== 'End') return;
    event.preventDefault();
    const next =
      event.key === 'Home'
        ? TABS[0]
        : event.key === 'End'
          ? TABS.at(-1)
          : TABS[(TABS.indexOf(from) + step + TABS.length) % TABS.length];
    if (!next) return;
    setTab(next);
    tabRefs.current.get(next)?.focus();
  };

  return (
    <section className="bm-saved" aria-labelledby={headingId}>
      <header className="bm-saved__head">
        <h2 id={headingId} className="bm-saved__title">
          <Icon name="bookmark" size={16} /> {t('savedTitle')}
        </h2>
        <div className="bm-saved__tabs" role="tablist" aria-label={t('savedTabs')}>
          {TABS.map((each) => (
            <button
              key={each}
              ref={(node) => {
                if (node) tabRefs.current.set(each, node);
                else tabRefs.current.delete(each);
              }}
              type="button"
              role="tab"
              id={`${panelId}-${each}`}
              aria-selected={tab === each}
              aria-controls={panelId}
              tabIndex={tab === each ? 0 : -1}
              onClick={() => {
                setTab(each);
              }}
              onKeyDown={(event) => {
                moveTab(event, each);
              }}
            >
              {t(each === 'saved' ? 'tabSaved' : 'tabReminders')}
            </button>
          ))}
        </div>
      </header>
      <div className="bm-saved__problem" role="status">
        {problem !== '' && <Alert announce={false}>{problem}</Alert>}
      </div>
      <div id={panelId} role="tabpanel" aria-labelledby={`${panelId}-${tab}`} className="bm-saved__panel">
        <SavedList
          key={tab}
          savedApi={savedApi}
          orgId={orgId}
          tab={tab}
          saving={saving}
          conversation={conversation}
          titleOf={titleOf}
          authorName={authorName}
          locale={locale}
          onOpen={onOpen}
        />
      </div>
      {dialog}
    </section>
  );
}

function SavedList({
  savedApi,
  orgId,
  tab,
  saving,
  conversation,
  titleOf,
  authorName,
  locale,
  onOpen,
}: {
  savedApi: SavedApi;
  orgId: string;
  tab: SavedTab;
  saving: MessageSaving | undefined;
  conversation: (conversationId: string) => Channel | undefined;
  titleOf: (conversation: Channel) => string;
  authorName: (accountId: string) => string;
  locale: Locale;
  onOpen: (item: SavedItem) => void;
}) {
  const t = useTranslate(savedMessages);
  const tMain = useTranslate(messages);
  const query = useSavedList(savedApi, orgId, tab);
  const items = useMemo(() => query.data?.pages.flatMap((page) => page.items) ?? [], [query.data]);
  const scrollRef = useRef<HTMLDivElement>(null);
  // The virtualizer is used only in this component and its functions are not passed to memoized children.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: items.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => ESTIMATED_ITEM_HEIGHT,
    getItemKey: (index) => items[index]?.message.id ?? index,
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
  const unavailable =
    query.error instanceof ApiError && query.error.code === 'messaging.saved_items_unavailable';
  const queryClient = useQueryClient();
  useEffect(() => {
    if (unavailable) markSavedUnavailable(queryClient, orgId);
  }, [unavailable, queryClient, orgId]);

  return (
    <>
      {query.isPending && (
        <Status>
          <Spinner />
          {tMain('loading')}
        </Status>
      )}
      {query.isError && !query.data && (
        <div className="bm-stack">
          <Alert>{t(unavailable ? 'savedUnavailable' : 'savedLoadFailed')}</Alert>
          {!unavailable && (
            <Button
              onClick={() => {
                void query.refetch();
              }}
            >
              {tMain('tryAgain')}
            </Button>
          )}
        </div>
      )}
      {query.data && items.length === 0 && (
        <p className="ph-muted bm-empty">{t(tab === 'saved' ? 'savedEmpty' : 'remindersEmpty')}</p>
      )}
      {query.data && items.length > 0 && (
        <div ref={scrollRef} className="bm-saved__scroll">
          <ul className="bm-saved__list" style={{ height: virtualizer.getTotalSize() }}>
            {virtualItems.map((virtual) => {
              const item = items[virtual.index];
              if (!item) return null;
              return (
                <li
                  key={item.message.id}
                  ref={virtualizer.measureElement}
                  data-index={virtual.index}
                  className="bm-saved__item"
                  aria-posinset={virtual.index + 1}
                  aria-setsize={hasNextPage ? -1 : items.length}
                  style={{ transform: `translateY(${String(virtual.start)}px)` }}
                >
                  <SavedRow
                    item={item}
                    saving={saving}
                    conversation={conversation(item.conversationId)}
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
              <Alert>{t('savedLoadFailed')}</Alert>
              <Button
                onClick={() => {
                  void fetchNextPage();
                }}
              >
                {tMain('tryAgain')}
              </Button>
            </div>
          )}
          {isFetchingNextPage && (
            <Status>
              <Spinner />
              {tMain('loading')}
            </Status>
          )}
        </div>
      )}
    </>
  );
}

/** One saved message: where it is, who wrote it and when, its text and reminder; open it, change its reminder, remove it. */
const SavedRow = memo(function SavedRow({
  item,
  saving,
  conversation,
  titleOf,
  authorName,
  locale,
  onOpen,
}: {
  item: SavedItem;
  saving: MessageSaving | undefined;
  conversation: Channel | undefined;
  titleOf: (conversation: Channel) => string;
  authorName: (accountId: string) => string;
  locale: Locale;
  onOpen: (item: SavedItem) => void;
}) {
  const t = useTranslate(savedMessages);
  const tMain = useTranslate(messages);
  const ta = useTranslate(attachmentMessages);
  const message = item.message;
  const name = authorName(message.authorAccountId);
  const where = conversation ? titleOf(conversation) : tMain('thread');
  const text = textOf(message, tMain('forwardedDeleted'), ta);
  const now = new Date();
  const remindTime =
    item.remindAt === undefined ? undefined : formatDateTime(new Date(item.remindAt), locale);
  return (
    <div className="bm-saved__row">
      <button
        type="button"
        className="bm-saved__open"
        title={tMain('goToMessage')}
        onClick={() => {
          onOpen(item);
        }}
      >
        <span className="bm-saved__where ph-muted">
          {conversation && conversation.kind !== 'dm' && conversation.kind !== 'group_dm' && (
            <ChannelMark
              isPrivate={conversation.kind === 'private_channel'}
              label={tMain('privateChannel')}
              size={12}
            />
          )}{' '}
          {where}
          {item.threadId !== undefined && <> · {tMain('thread')}</>}
        </span>
        <span className="bm-saved__author">
          <b>{name}</b>{' '}
          <time className="ph-muted" dateTime={message.createdAt}>
            {formatMessageTime(new Date(message.createdAt), locale, now)}
          </time>
        </span>
        {/* Plain text, never markup: React escapes it; emoji are drawn as images of our set. */}
        <span className="bm-saved__text">
          <EmojiText text={text} />
        </span>
        {remindTime !== undefined && (
          <span className="bm-saved__remind">
            <Icon name="bell" size={12} /> {t('savedRemindAt', { time: remindTime })}
          </span>
        )}
      </button>
      {saving && (
        <div className="bm-saved__tools">
          <MenuButton
            label={t('savedItemOptions', { name })}
            button={<Icon name="more" size={16} />}
            buttonClassName="bm-saved__menu"
            menuClassName="bm-actions__menu"
            placement="auto"
            entries={savedMenuEntries(savedMessageOf(item), saving, t)}
          />
          <button
            type="button"
            className="bm-saved__remove"
            aria-label={`${t('unsaveMessage')}: ${name}`}
            title={t('unsaveMessage')}
            onClick={() => {
              saving.toggle(savedMessageOf(item));
            }}
          >
            <Icon name="close" size={16} />
          </button>
        </div>
      )}
    </div>
  );
});
