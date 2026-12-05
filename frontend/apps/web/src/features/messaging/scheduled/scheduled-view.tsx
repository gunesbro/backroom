import { Suspense, lazy, useEffect, useId, useMemo, useRef, useState } from 'react';
import { useVirtualizer } from '@tanstack/react-virtual';
import type { Locale } from '@backroom/i18n';
import { Alert, Button, Spinner, Status } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import type { Channel, MessagingApi } from '../api';
import { isDirectKind } from '../direct-messages';
import { messages } from '../messages';
import { blocksToText, editableBlocks, type Block } from '../rich-text/blocks';
import { previewOf } from './preview';
import { failureKey, scheduledErrorText } from './scheduled-errors';
import { scheduledMessages } from './scheduled-messages';
import { useScheduledActions, useScheduledList } from './scheduled-queries';
import { toSendAt } from './times';
import type { ScheduledMessage } from './types';
import { whenText } from './when-text';

const MessageEditor = lazy(() =>
  import('../message-editor').then(({ MessageEditor: editor }) => ({ default: editor })),
);
const CustomTimeDialog = lazy(() =>
  import('./custom-time-dialog').then(({ CustomTimeDialog: dialog }) => ({ default: dialog })),
);

const ESTIMATED_ITEM_HEIGHT = 76;
/** The next page is read when the view comes within this many rows of the end. */
const LOAD_AHEAD = 4;

/**
 * "Zamanlanmış mesajlar" (docs/design: MsgExtras, section 3): the person's own scheduled messages, soonest first, with
 * edit, change of time, send now and delete. Pages are read as the list is scrolled and only the rows in view are drawn.
 * Loaded as its own chunk, and only with the scheduled messages flag.
 */
export function ScheduledView({
  api,
  orgId,
  locale,
  conversation,
  titleOf,
}: {
  api: MessagingApi;
  orgId: string;
  locale: Locale;
  /** The conversation as the sidebar lists it, if the client knows it. */
  conversation: (conversationId: string) => Channel | undefined;
  /** What a conversation is called (a DM has no name: its people's). */
  titleOf: (conversation: Channel) => string;
}) {
  const t = useTranslate(scheduledMessages);
  const tMain = useTranslate(messages);
  const headingId = useId();
  const query = useScheduledList(api, orgId, true);
  const actions = useScheduledActions(api, orgId);
  const { data, hasNextPage, isFetching, isFetchNextPageError, fetchNextPage } = query;
  const items = useMemo(() => data?.pages.flatMap((page) => page.items) ?? [], [data]);
  const now = useMemo(() => new Date(), [data]); // eslint-disable-line react-hooks/exhaustive-deps

  const [editing, setEditing] = useState<string | undefined>();
  const [retiming, setRetiming] = useState<string | undefined>();
  const [busy, setBusy] = useState<ReadonlySet<string>>(new Set());
  const [errors, setErrors] = useState<Readonly<Record<string, string>>>({});
  const [announcement, setAnnouncement] = useState('');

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
  useEffect(() => {
    // A page that failed is asked for again by the person (the button below), not in a loop.
    if (hasNextPage && !isFetching && !isFetchNextPageError && lastIndex >= items.length - LOAD_AHEAD) {
      void fetchNextPage({ cancelRefetch: false });
    }
  }, [hasNextPage, isFetching, isFetchNextPageError, lastIndex, items.length, fetchNextPage]);

  const setError = (id: string, failure: unknown) => {
    setErrors((current) => {
      const others = Object.fromEntries(Object.entries(current).filter(([key]) => key !== id));
      return failure === undefined
        ? others
        : { ...others, [id]: scheduledErrorText(failure, t, tMain, locale) };
    });
  };
  /** Runs an action on one draft: the row is busy meanwhile, and a failure is shown on it. */
  const run = async (id: string, action: () => Promise<unknown>): Promise<unknown> => {
    setBusy((current) => new Set(current).add(id));
    setError(id, undefined);
    const failure = await action();
    setBusy((current) => {
      const next = new Set(current);
      next.delete(id);
      return next;
    });
    if (failure !== undefined) setError(id, failure);
    return failure;
  };

  const whereOf = (item: ScheduledMessage): string => {
    const known = conversation(item.conversationId);
    if (!known) return t('unknownConversation');
    return isDirectKind(known.kind) ? titleOf(known) : `# ${titleOf(known)}`;
  };

  return (
    <section className="bm-sched" aria-labelledby={headingId}>
      <header className="bm-sched__head">
        <h2 id={headingId} className="bm-sched__title">
          {t('viewTitle')}
          {data && !hasNextPage ? ` · ${String(items.length)}` : ''}
        </h2>
      </header>
      <p className="bm-sched__note">{t('note')}</p>
      <p className="bm-sr-only" role="status">
        {announcement}
      </p>
      {query.isPending && (
        <Status>
          <Spinner />
          {tMain('loading')}
        </Status>
      )}
      {query.isError && !data && (
        <div className="bm-stack">
          <Alert>{scheduledErrorText(query.error, t, tMain, locale)}</Alert>
          <Button
            onClick={() => {
              void query.refetch();
            }}
          >
            {tMain('tryAgain')}
          </Button>
        </div>
      )}
      {data && items.length === 0 && !hasNextPage && <p className="ph-muted bm-empty">{t('empty')}</p>}
      {data && items.length > 0 && (
        <div ref={scrollRef} className="bm-sched__scroll">
          <ul className="bm-sched__list" style={{ height: virtualizer.getTotalSize() }}>
            {virtualItems.map((virtual) => {
              const item = items[virtual.index];
              if (!item) return null;
              const where = whereOf(item);
              const blocks = editableBlocks(item.blocks, item.text ?? '');
              const isBusy = busy.has(item.id);
              const textId = `${headingId}-${item.id}`;
              const place = item.threadRootMessageId
                ? t('threadReplyIn', { where })
                : item.replyToMessageId
                  ? t('replyIn', { where })
                  : where;
              return (
                <li
                  key={item.id}
                  ref={virtualizer.measureElement}
                  data-index={virtual.index}
                  className="bm-sched__item"
                  aria-posinset={virtual.index + 1}
                  aria-setsize={hasNextPage ? -1 : items.length}
                  style={{ transform: `translateY(${String(virtual.start)}px)` }}
                >
                  <div className="bm-sched__row">
                    <div className="bm-sched__text" id={textId}>
                      <small>
                        {place} · {whenText(new Date(item.sendAt), locale, now, t)}
                      </small>
                      {editing === item.id && blocks ? (
                        <Suspense fallback={null}>
                          <MessageEditor
                            initial={blocks}
                            takeFocus={() => true}
                            onCancel={() => {
                              setEditing(undefined);
                            }}
                            onSave={async (next: Block[]) => {
                              const failure = await actions.update(
                                item.id,
                                item.blocks ? { blocks: next } : { text: blocksToText(next) },
                                item.blocks ? { blocks: next } : { text: blocksToText(next) },
                              );
                              if (failure === undefined) {
                                setEditing(undefined);
                                return undefined;
                              }

                              return scheduledErrorText(failure, t, tMain, locale);
                            }}
                          />
                        </Suspense>
                      ) : (
                        <span className="bm-sched__preview">{previewOf(item)}</span>
                      )}
                      {item.status === 'failed' && (
                        <span className="bm-sched__failed">
                          <b>{t('failedLabel')}</b> · {t(failureKey(item.failureCode))}
                        </span>
                      )}
                      {errors[item.id] && (
                        <span className="bm-sched__error" role="alert">
                          {errors[item.id]}
                        </span>
                      )}
                    </div>
                    {editing !== item.id && (
                      <div className="bm-sched__actions">
                        {blocks && (
                          <button
                            type="button"
                            disabled={isBusy}
                            aria-describedby={textId}
                            onClick={() => {
                              setEditing(item.id);
                            }}
                          >
                            {t('edit')}
                          </button>
                        )}
                        <button
                          type="button"
                          disabled={isBusy}
                          aria-describedby={textId}
                          onClick={() => {
                            setRetiming(item.id);
                          }}
                        >
                          {t('changeTime')}
                        </button>
                        <button
                          type="button"
                          disabled={isBusy}
                          aria-describedby={textId}
                          onClick={() => {
                            void run(item.id, () => actions.sendNow(item.id)).then((failure) => {
                              if (failure === undefined) setAnnouncement(t('sentNow'));
                            });
                          }}
                        >
                          {t('sendNow')}
                        </button>
                        <button
                          type="button"
                          disabled={isBusy}
                          aria-describedby={textId}
                          onClick={() => {
                            void run(item.id, () => actions.remove(item.id));
                          }}
                        >
                          {t('delete')}
                        </button>
                      </div>
                    )}
                  </div>
                </li>
              );
            })}
          </ul>
          {query.isError && (
            <div className="bm-stack">
              <Alert>{scheduledErrorText(query.error, t, tMain, locale)}</Alert>
              <Button
                onClick={() => {
                  void (isFetchNextPageError ? fetchNextPage() : query.refetch());
                }}
              >
                {tMain('tryAgain')}
              </Button>
            </div>
          )}
          {query.isFetchingNextPage && (
            <Status>
              <Spinner />
              {tMain('loading')}
            </Status>
          )}
        </div>
      )}
      {retiming !== undefined &&
        (() => {
          const target = items.find((item) => item.id === retiming);
          if (!target) return null;
          return (
            <Suspense fallback={null}>
              <CustomTimeDialog
                title={t('changeTimeTitle')}
                submitLabel={t('saveTime')}
                initial={new Date(target.sendAt)}
                onSubmit={async (time) => {
                  const failure = await actions.update(
                    target.id,
                    { sendAt: toSendAt(time) },
                    {
                      sendAt: toSendAt(time),
                      status: 'pending',
                      failureCode: undefined,
                      failedAt: undefined,
                    },
                  );
                  return failure === undefined ? undefined : scheduledErrorText(failure, t, tMain, locale);
                }}
                onClose={() => {
                  setRetiming(undefined);
                }}
              />
            </Suspense>
          );
        })()}
    </section>
  );
}
