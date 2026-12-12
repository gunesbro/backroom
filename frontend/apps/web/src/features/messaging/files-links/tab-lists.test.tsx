import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  filesTabKey,
  hasLinkMark,
  linksTabKey,
  refreshAllConversationTabs,
  refreshConversationTabs,
  removeMessageFromTabs,
  useConversationFiles,
} from './tab-lists';
import type { MessagingApi } from '../api';

afterEach(() => {
  vi.useRealTimers();
});

describe('hasLinkMark', () => {
  it.each([
    [
      [
        {
          type: 'paragraph',
          children: [{ type: 'text', text: 'x', marks: [{ type: 'link', href: 'https://a.example' }] }],
        },
      ],
      true,
    ],
    [
      [
        {
          type: 'bulleted_list',
          children: [
            { children: [{ type: 'text', text: 'x', marks: [{ type: 'link', href: 'https://a.example' }] }] },
          ],
        },
      ],
      true,
    ],
    [[{ type: 'paragraph', children: [{ type: 'text', text: 'plain', marks: [{ type: 'bold' }] }] }], false],
    [[], false],
    [undefined, false],
    ['text', false],
  ])('HasLinkMark_OfThe%#Blocks_Is%s', (blocks, expected) => {
    expect(hasLinkMark(blocks)).toBe(expected);
  });
});

const file = (id: string, messageId = `m-${id}`) => ({
  fileId: id,
  name: `${id}.bin`,
  size: 1,
  kind: 'other',
  hasThumbnail: false,
  sharedBy: 'a',
  messageId,
  createdAt: '2026-10-21T10:00:00Z',
});
const twoPages = {
  pages: [
    { items: [file('f1'), file('f2')], next: 'a' },
    { items: [file('f3')], next: null },
  ],
  pageParams: [undefined, 'a'],
};

function setup(server: {
  current: Record<string, { items: ReturnType<typeof file>[]; next: string | null }>;
}) {
  const listFiles = vi.fn((_org: string, _id: string, _filter: unknown, before: string | undefined) =>
    Promise.resolve(server.current[before ?? 'first'] ?? { items: [], next: null }),
  );
  const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
  const queryClient = new QueryClient();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  const view = renderHook(() => useConversationFiles(api, 'o', 'c1', {}, true), { wrapper });
  return { listFiles, queryClient, view };
}

describe('refreshConversationTabs', () => {
  it('Refresh_WithSeveralChangesInASecond_DropsListsNoScreenShowsOnceAndLeavesOthersAlone', () => {
    vi.useFakeTimers();
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), { pages: [], pageParams: [] });
    queryClient.setQueryData(linksTabKey('o', 'c1'), { pages: [], pageParams: [] });
    queryClient.setQueryData(filesTabKey('o', 'c2', {}), { pages: [], pageParams: [] });
    queryClient.setQueryData(['orgs', 'o', 'conversations', 'c1', 'pins'], { pages: [], pageParams: [] });
    const remove = vi.spyOn(queryClient, 'removeQueries');

    refreshConversationTabs(queryClient, 'o', 'c1');
    refreshConversationTabs(queryClient, 'o', 'c1');
    refreshConversationTabs(queryClient, 'o', 'c1');
    expect(remove).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1100);

    expect(remove).toHaveBeenCalledTimes(2);
    expect(queryClient.getQueryData(filesTabKey('o', 'c1', {}))).toBeUndefined();
    expect(queryClient.getQueryData(linksTabKey('o', 'c1'))).toBeUndefined();
    expect(queryClient.getQueryData(filesTabKey('o', 'c2', {}))).toBeDefined();
    expect(queryClient.getQueryData(['orgs', 'o', 'conversations', 'c1', 'pins'])).toBeDefined();
  });
});

describe('The first page is merged into the held pages', () => {
  it('Refresh_OfAListReadTwoPagesDeep_ReadsOnlyThePageOneAndKeepsThePagesHeld', async () => {
    const server = {
      current: {
        first: { items: [file('f1'), file('f2')], next: 'a' },
        a: { items: [file('f3')], next: null },
      },
    };
    const { listFiles, queryClient, view } = setup(server);
    await waitFor(() => {
      expect(view.result.current.data?.pages).toHaveLength(1);
    });
    await act(async () => {
      await view.result.current.fetchNextPage();
    });
    expect(listFiles).toHaveBeenCalledTimes(2);

    server.current = {
      first: { items: [file('f0'), file('f1'), file('f2')], next: 'a' },
      a: { items: [file('f3')], next: null },
    };
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    refreshConversationTabs(queryClient, 'o', 'c1');
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1100);
    });
    vi.useRealTimers();

    await waitFor(() => {
      expect(view.result.current.data?.pages[0]?.items.map((item) => item.fileId)).toEqual([
        'f0',
        'f1',
        'f2',
      ]);
    });
    expect(view.result.current.data?.pages).toHaveLength(2);
    expect(listFiles).toHaveBeenCalledTimes(3);
    expect(listFiles).toHaveBeenLastCalledWith('o', 'c1', {}, undefined, expect.anything());
  });

  it('Refresh_WhenThePageHasNothingInCommonAndMoreBehindIt_StartsTheListOverFromThatPage', async () => {
    const server = {
      current: {
        first: { items: [file('f1')], next: 'a' },
        a: { items: [file('f2')], next: null },
      },
    };
    const { queryClient, view } = setup(server);
    await waitFor(() => {
      expect(view.result.current.data?.pages).toHaveLength(1);
    });
    await act(async () => {
      await view.result.current.fetchNextPage();
    });

    server.current = { first: { items: [file('g1'), file('g2')], next: 'z' }, a: { items: [], next: null } };
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    refreshConversationTabs(queryClient, 'o', 'c1');
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1100);
    });
    vi.useRealTimers();

    await waitFor(() => {
      expect(view.result.current.data?.pages).toHaveLength(1);
    });
    expect(view.result.current.data?.pages[0]?.items.map((item) => item.fileId)).toEqual(['g1', 'g2']);
  });

  it('Refresh_WhenANextPageIsBeingRead_WaitsForItSoTheMergeIsNotOverwritten', async () => {
    let releaseSecond: (() => void) | undefined;
    const listFiles = vi.fn((_org: string, _id: string, _filter: unknown, before: string | undefined) => {
      if (before === 'a') {
        return new Promise<{ items: ReturnType<typeof file>[]; next: null }>((resolve) => {
          releaseSecond = () => {
            resolve({ items: [file('f3')], next: null });
          };
        });
      }
      return Promise.resolve({ items: [file('f0'), file('f1')], next: before === undefined ? 'a' : null });
    });
    const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
    const queryClient = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const view = renderHook(() => useConversationFiles(api, 'o', 'c1', {}, true), { wrapper });
    await waitFor(() => {
      expect(view.result.current.data?.pages).toHaveLength(1);
    });
    act(() => {
      void view.result.current.fetchNextPage();
    });
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    refreshConversationTabs(queryClient, 'o', 'c1');
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1100);
    });
    vi.useRealTimers();
    // The refresh read nothing yet: it waits for the page being read.
    expect(listFiles).toHaveBeenCalledTimes(2);

    await act(async () => {
      releaseSecond?.();
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(3);
    });
    expect(view.result.current.data?.pages).toHaveLength(2);
  });
});

describe('refreshAllConversationTabs', () => {
  it('RefreshAll_AfterAReconnect_DropsEveryListNoScreenShows', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);
    queryClient.setQueryData(filesTabKey('o', 'c2', {}), twoPages);
    queryClient.setQueryData(filesTabKey('other', 'c3', {}), twoPages);

    refreshAllConversationTabs(queryClient, 'o');

    expect(queryClient.getQueryData(filesTabKey('o', 'c1', {}))).toBeUndefined();
    expect(queryClient.getQueryData(filesTabKey('o', 'c2', {}))).toBeUndefined();
    expect(queryClient.getQueryData(filesTabKey('other', 'c3', {}))).toBeDefined();
  });
});

describe('removeMessageFromTabs', () => {
  it('Remove_OfAMessageInASecondPage_TakesItsRowsOutWithoutARequest', async () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');

    expect(removeMessageFromTabs(queryClient, 'o', 'c1', 'm-f3')).toBe(true);

    await waitFor(() => {
      const data = queryClient.getQueryData<typeof twoPages>(filesTabKey('o', 'c1', {}));
      expect(data?.pages.map((page) => page.items.length)).toEqual([2, 0]);
    });
    expect(invalidate).not.toHaveBeenCalled();
  });

  it('Remove_OfAMessageWithNoRows_ReportsThatNothingWasFound', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);

    expect(removeMessageFromTabs(queryClient, 'o', 'c1', 'm-f9')).toBe(false);
  });

  it('Remove_WhileAPageIsBeingRead_StopsThatReadSoTheRowCannotComeBack', async () => {
    let release: (() => void) | undefined;
    const listFiles = vi.fn((_org: string, _id: string, _filter: unknown, before: string | undefined) =>
      before === 'a'
        ? new Promise<{ items: ReturnType<typeof file>[]; next: null }>((resolve) => {
            release = () => {
              resolve({ items: [file('f2'), file('f3')], next: null });
            };
          })
        : Promise.resolve({ items: [file('f1')], next: 'a' }),
    );
    const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
    const queryClient = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const view = renderHook(() => useConversationFiles(api, 'o', 'c1', {}, true), { wrapper });
    await waitFor(() => {
      expect(view.result.current.data?.pages).toHaveLength(1);
    });
    act(() => {
      void view.result.current.fetchNextPage();
    });
    await waitFor(() => {
      expect(release).toBeDefined();
    });

    // The message of f2 is deleted while the page that has it is on its way.
    act(() => {
      removeMessageFromTabs(queryClient, 'o', 'c1', 'm-f2');
    });
    await act(async () => {
      release?.();
      await Promise.resolve();
    });

    await waitFor(() => {
      expect(view.result.current.isFetchingNextPage).toBe(false);
    });
    const ids = view.result.current.data?.pages.flatMap((page) => page.items.map((item) => item.fileId));
    expect(ids).not.toContain('f2');
  });
});
