import { useRef, type ReactNode, type RefObject } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { useVirtualizer } from '@tanstack/react-virtual';
import { Button, Spinner, Status } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { filesLinksMessages } from './files-links-messages';
import { retryRefresh, useFollowPages, useRefreshFailed } from './tab-lists';
import type { UseInfiniteQueryResult } from '@tanstack/react-query';
import type { TabPage } from './types';

/** A row before it is measured (a row is about 46 pixels; a long name wraps and is measured). */
const ESTIMATED_ROW = 48;

/**
 * The rows of a list, virtualized. The list is read on only as far as it is scrolled (`useFollowPages`), never to its
 * end by itself, and the first rows stay in place however far it is read.
 */
export function VirtualRows<T>({
  query,
  listKey,
  items,
  rowKey,
  row,
  loadingText,
}: {
  query: UseInfiniteQueryResult<{ pages: TabPage<T>[] }>;
  /** The list's query key, to read its first page again after a failed refresh. */
  listKey: readonly unknown[];
  items: readonly T[];
  rowKey: (item: T) => string;
  row: (item: T) => ReactNode;
  loadingText: string;
}) {
  const t = useTranslate(filesLinksMessages);
  const tm = useTranslate(messages);
  const queryClient = useQueryClient();
  const scrollRef: RefObject<HTMLDivElement | null> = useRef(null);
  // The virtualizer is used only in this component and its functions are not passed to memoized children.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: items.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => ESTIMATED_ROW,
    getItemKey: (index) => {
      const item = items[index];
      return item === undefined ? index : rowKey(item);
    },
    overscan: 6,
  });
  const virtualItems = virtualizer.getVirtualItems();
  const lastIndex = virtualItems.at(-1)?.index ?? -1;
  const { paused, continueReading } = useFollowPages(query, items.length, lastIndex);
  // A failed refresh keeps the list and offers to read it again; a failed next page offers that page.
  const failedNext = query.isFetchNextPageError;
  const failedRefresh = useRefreshFailed(listKey);
  return (
    <div ref={scrollRef} className="bm-tabs__scroll">
      <ul className="bm-tabs__rows" style={{ height: virtualizer.getTotalSize() }}>
        {virtualItems.map((virtual) => {
          const item = items[virtual.index];
          if (item === undefined) return null;
          return (
            <li
              key={rowKey(item)}
              ref={virtualizer.measureElement}
              data-index={virtual.index}
              className="bm-tabs__row"
              style={{ transform: `translateY(${String(virtual.start)}px)` }}
            >
              {row(item)}
            </li>
          );
        })}
      </ul>
      {query.isFetchingNextPage && (
        <Status>
          <Spinner />
          {loadingText}
        </Status>
      )}
      {paused && !query.isFetchingNextPage && (
        <div className="bm-tabs__more">
          <Button onClick={continueReading}>{t('loadMore')}</Button>
        </div>
      )}
      {(failedNext || failedRefresh) && (
        <div className="bm-tabs__more">
          <Button
            onClick={() => {
              if (failedNext) void query.fetchNextPage();
              else retryRefresh(queryClient, listKey);
            }}
          >
            {tm('tryAgain')}
          </Button>
        </div>
      )}
    </div>
  );
}
