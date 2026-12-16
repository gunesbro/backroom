import { useEffect, useRef, type KeyboardEvent, type ReactNode } from 'react';
import { useVirtualizer } from '@tanstack/react-virtual';
import { formatDateTime, formatMessageTime, type Locale } from '@backroom/i18n';
import { Alert, Button, Icon, Spinner, Status } from '@backroom/ui';
import { EmojiText } from '@/features/emoji';
import { ApiError } from '@/shared/http';
import { useTranslate } from '@/shared/locale';
import type { Message, MessagingApi } from './api';
import { messages, type MessageKey } from './messages';
import { usePins } from './queries';
import { attachmentMessages } from './attachments/attachments-messages';
import { textOrFiles } from './attachments/file-summary';

/** A row before it is measured: its pinned-by line, the author line and up to three lines of text. */
const ESTIMATED_ITEM_HEIGHT = 112;
/** The most characters of a message in a button's accessible name; the rest is a click away. */
const MAX_LABEL_CHARS = 100;
const excerpt = (text: string): string =>
  text.length > MAX_LABEL_CHARS ? `${text.slice(0, MAX_LABEL_CHARS)}…` : text;
/** The next page is read when the view comes within this many items of the end. */
const LOAD_AHEAD = 4;

/** What a pinned message says: a copy shows the original's text (or that it was deleted) after its note. */
function pinText(
  message: Message,
  t: (key: MessageKey) => string,
  ta: Parameters<typeof textOrFiles>[2],
): string {
  const forward = message.forward;
  if (!forward) return textOrFiles(message, message.text, ta);
  const original = forward.deleted ? t('forwardedDeleted') : (forward.text ?? '');
  const shown = original === '' && !forward.deleted ? textOrFiles(message, '', ta) : original;
  return message.text === '' ? shown : `${message.text} · ${shown}`;
}

/**
 * The conversation's pinned messages, newest pin first (docs/contracts/phase-2.md, "Pins"), in a panel over the
 * channel's right edge. Pages are read as the list is scrolled (at most 100 pins exist) and only the items in view are
 * drawn. Each item says who pinned it and when above the message; pressing the message goes to it in the channel.
 * Loaded as its own chunk, when the panel is first opened.
 */
export function PinsPanel({
  api,
  orgId,
  conversationId,
  nameOf,
  locale,
  onGoTo,
  onUnpin,
  onClose,
  variant = 'panel',
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  /** The name of a person if the client knows it. */
  nameOf: (accountId: string) => string;
  locale: Locale;
  /** Goes to the message in the channel; the panel closes without taking the focus back. */
  onGoTo: (messageId: string) => void;
  /** Takes the pin away; absent for a person without the right to pin: no button. */
  onUnpin?: ((message: Message) => void) | undefined;
  /** `returnFocus`: closed from the keyboard, so the button that opened the panel takes the focus back. */
  onClose: (returnFocus: boolean) => void;
  /** 'tab': the content of the Sabitlenenler tab in the main area, without its own frame, title and close button. */
  variant?: 'panel' | 'tab';
}) {
  const t = useTranslate(messages);
  const ta = useTranslate(attachmentMessages);
  const query = usePins(api, orgId, conversationId);
  const items = query.data?.pages.flatMap((page) => page.messages) ?? [];
  const scrollRef = useRef<HTMLDivElement>(null);
  const closeRef = useRef<HTMLButtonElement>(null);
  // The panel opens with the focus on its close button, so the keyboard reaches it at once.
  useEffect(() => {
    if (variant === 'panel') closeRef.current?.focus({ preventScroll: true });
  }, [variant]);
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
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = query;
  useEffect(() => {
    if (hasNextPage && !isFetchingNextPage && lastIndex >= items.length - LOAD_AHEAD) void fetchNextPage();
  }, [hasNextPage, isFetchingNextPage, lastIndex, items.length, fetchNextPage]);
  const now = new Date();

  const unavailable = query.error instanceof ApiError && query.error.code === 'messaging.pins_unavailable';
  return (
    <Frame
      variant={variant}
      label={t('pinsPanel')}
      onEscape={() => {
        onClose(true);
      }}
    >
      {variant === 'panel' && (
        <header className="bm-pins__head">
          <h3 className="bm-pins__title">
            <Icon name="pin" size={14} /> {t('pins')}
          </h3>
          <button
            ref={closeRef}
            type="button"
            className="bm-pins__close"
            aria-label={t('close')}
            title={t('close')}
            onClick={() => {
              onClose(true);
            }}
          >
            <Icon name="close" size={16} />
          </button>
        </header>
      )}
      {query.isPending && (
        <Status>
          <Spinner />
          {t('pinsLoading')}
        </Status>
      )}
      {query.isError && !query.data && (
        <div className="bm-stack">
          <Alert>{unavailable ? t('notAvailableYet') : t('pinsLoadFailed')}</Alert>
          {!unavailable && (
            <Button
              onClick={() => {
                void query.refetch();
              }}
            >
              {t('tryAgain')}
            </Button>
          )}
        </div>
      )}
      {query.data && items.length === 0 && <p className="ph-muted bm-empty">{t('pinsEmpty')}</p>}
      {query.data && items.length > 0 && (
        <div ref={scrollRef} className="bm-pins__scroll">
          <ul className="bm-pins__list" style={{ height: virtualizer.getTotalSize() }}>
            {virtualItems.map((virtual) => {
              const message = items[virtual.index];
              if (!message) return null;
              const pinnedBy = message.pinned
                ? t('pinnedByAt', {
                    name: nameOf(message.pinned.by),
                    date: formatDateTime(new Date(message.pinned.at), locale),
                  })
                : '';
              return (
                <li
                  key={message.id}
                  ref={virtualizer.measureElement}
                  data-index={virtual.index}
                  className="bm-pins__item"
                  style={{ transform: `translateY(${String(virtual.start)}px)` }}
                >
                  <div className="bm-pins__byline">
                    <p className="bm-pins__by ph-muted">
                      <Icon name="pin" size={12} /> {pinnedBy}
                    </p>
                    {onUnpin && (
                      <button
                        type="button"
                        className="bm-pins__unpin"
                        aria-label={t('unpinMessageBy', { name: nameOf(message.authorAccountId) })}
                        onClick={() => {
                          onUnpin(message);
                        }}
                      >
                        {t('unpinMessage')}
                      </button>
                    )}
                  </div>
                  <button
                    type="button"
                    className="bm-pins__open"
                    aria-label={t('pinOpenLabel', {
                      name: nameOf(message.authorAccountId),
                      text: excerpt(pinText(message, t, ta)),
                    })}
                    title={t('goToMessage')}
                    onClick={() => {
                      onGoTo(message.id);
                    }}
                  >
                    <span className="bm-pins__author">
                      <b>{nameOf(message.authorAccountId)}</b>{' '}
                      <time className="ph-muted" dateTime={message.createdAt}>
                        {formatMessageTime(new Date(message.createdAt), locale, now)}
                      </time>
                    </span>
                    {/* Plain text, never markup: React escapes it; emoji are drawn as images of our set. */}
                    <span className="bm-pins__text">
                      <EmojiText text={pinText(message, t, ta)} />
                    </span>
                  </button>
                </li>
              );
            })}
          </ul>
          {isFetchingNextPage && (
            <Status>
              <Spinner />
              {t('loading')}
            </Status>
          )}
        </div>
      )}
    </Frame>
  );
}

/** The panel over the right edge, or (in a tab) a plain column in the main area. */
function Frame({
  variant,
  label,
  onEscape,
  children,
}: {
  variant: 'panel' | 'tab';
  label: string;
  onEscape: () => void;
  children: ReactNode;
}) {
  if (variant === 'tab') return <div className="bm-tabs__body">{children}</div>;
  return (
    <aside
      className="bm-pins"
      aria-label={label}
      onKeyDown={(event: KeyboardEvent) => {
        if (event.key !== 'Escape' || event.defaultPrevented) return;
        event.stopPropagation();
        onEscape();
      }}
    >
      {children}
    </aside>
  );
}
