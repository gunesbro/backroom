import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  filesTabKey,
  hasLinkMark,
  mergeFirstPageInto,
  linksTabKey,
  refreshAllConversationTabs,
  refreshConversationTabs,
  removeMessageFromTabs,
  useConversationFiles,
  useConversationLinks,
  useRefreshFailed,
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

/** Newest first: the number in the id is how many seconds older than the newest the file is. */
const timeOf = (n: number) => new Date(Date.UTC(2026, 9, 21, 10) - n * 1000).toISOString();
const file = (id: string, messageId = `m-${id}`, n = Number(id.replace(/\D/g, ''))) => ({
  fileId: id,
  name: `${id}.bin`,
  size: 1,
  kind: 'other',
  hasThumbnail: false,
  sharedBy: 'a',
  messageId,
  createdAt: timeOf(n),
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

type Row = ReturnType<typeof file>;
const idsOf = (data: { pages: { items: Row[] }[] } | undefined) =>
  data?.pages.flatMap((page) => page.items.map((item) => item.fileId));

/** Sets the lists up with a fake server whose answer the test changes between reads. */
function serverOf(rows: () => Row[], pageSize = 50) {
  const listFiles = vi.fn((_org: string, _id: string, _filter: unknown, before: string | undefined) => {
    const all = rows();
    const start = before === undefined ? 0 : Number(before);
    const items = all.slice(start, start + pageSize);
    return Promise.resolve({ items, next: start + pageSize < all.length ? String(start + pageSize) : null });
  });
  const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
  const queryClient = new QueryClient();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  const view = renderHook(() => useConversationFiles(api, 'o', 'c1', {}, true), { wrapper });
  return { listFiles, queryClient, view };
}

async function refreshNow(queryClient: QueryClient) {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  refreshConversationTabs(queryClient, 'o', 'c1');
  await act(async () => {
    await vi.advanceTimersByTimeAsync(1100);
  });
  vi.useRealTimers();
}

describe('The merge keeps the freshly read page as the truth for its range', () => {
  it('Refresh_AfterAnEditRemovedARowTheFirstPageHad_TakesTheRowOut', async () => {
    let rows = [file('f1'), file('f2'), file('f3'), file('f4')];
    const { queryClient, view } = serverOf(() => rows, 3);
    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toEqual(['f1', 'f2', 'f3']);
    });

    rows = [file('f1'), file('f3'), file('f4')];
    await refreshNow(queryClient);

    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toEqual(['f1', 'f3', 'f4']);
    });
  });

  it('Refresh_AfterAnEditChangedARowInPlace_ShowsTheNewValues', async () => {
    let rows = [file('f1'), file('f2'), file('f3'), file('f4')];
    const { queryClient, view } = serverOf(() => rows, 3);
    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toHaveLength(3);
    });

    rows = rows.map((row) => (row.fileId === 'f2' ? { ...row, hasThumbnail: true } : row));
    await refreshNow(queryClient);

    await waitFor(() => {
      const held = view.result.current.data?.pages.flatMap((page) => page.items);
      expect(held?.find((row) => row.fileId === 'f2')?.hasThumbnail).toBe(true);
    });
  });

  it('Refresh_AfterAnEditReplacedALinkOfAMessage_DropsTheOldAddress', async () => {
    const link = (url: string, n: number) => ({
      messageId: 'm-1',
      url,
      host: 'a.example',
      sharedBy: 'a',
      createdAt: timeOf(n),
    });
    let rows = [
      link('https://a.example/old', 1),
      link('https://a.example/x', 2),
      link('https://a.example/y', 3),
    ];
    const listLinks = vi.fn(() =>
      Promise.resolve({ items: rows.slice(0, 2), next: rows.length > 2 ? 'more' : null }),
    );
    const api = { tabs: { listFiles: vi.fn(), listLinks } } as unknown as MessagingApi;
    const queryClient = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const view = renderHook(() => useConversationLinks(api, 'o', 'c1', true), { wrapper });
    await waitFor(() => {
      expect(view.result.current.data?.pages[0]?.items).toHaveLength(2);
    });

    rows = [link('https://a.example/new', 1), link('https://a.example/x', 2), link('https://a.example/y', 3)];
    await refreshNow(queryClient);

    await waitFor(() => {
      const urls = view.result.current.data?.pages.flatMap((page) => page.items.map((item) => item.url));
      expect(urls).toEqual(['https://a.example/new', 'https://a.example/x']);
    });
  });

  it('Refresh_AfterDeletionsAndAPost_KeepsTheOrderWithoutJumpsOrDuplicates', async () => {
    let rows = Array.from({ length: 300 }, (_, n) => file(`f${String(n + 1)}`));
    const { queryClient, view } = serverOf(() => rows);
    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toHaveLength(50);
    });
    for (const n of [5, 6, 7]) {
      rows = rows.filter((row) => row.fileId !== `f${String(n)}`);
      act(() => {
        removeMessageFromTabs(queryClient, 'o', 'c1', `m-f${String(n)}`);
      });
    }
    rows = [file('n1', 'm-n1', -1), ...rows];
    await refreshNow(queryClient);

    await waitFor(() => {
      expect(idsOf(view.result.current.data)?.[0]).toBe('n1');
    });
    const held = idsOf(view.result.current.data) ?? [];
    expect(held).toEqual(rows.slice(0, held.length).map((row) => row.fileId));
    expect(new Set(held).size).toBe(held.length);
    expect(held.length).toBeGreaterThanOrEqual(50);
  });

  it('Merge_OfRandomPostsEditsDeletesAndPageLoads_AlwaysEqualsTheServersOrderWithoutDuplicates', () => {
    type Item = { id: string; createdAt: string };
    const idOf = (item: unknown) => (item as Item).id;
    const SIZE = 4;
    for (let seed = 1; seed <= 200; seed++) {
      // A small fixed-seed generator: the same runs every time.
      let state = seed * 2654435761;
      const random = (limit: number) => {
        state = (Math.imul(state ^ (state >>> 15), 2246822507) + 0x6d2b79f5) >>> 0;
        return state % limit;
      };
      let clock = 1000;
      let counter = 0;
      const make = (): Item => ({ id: `i${String(counter++)}`, createdAt: timeOf(-clock++) });
      // The server's list, newest first.
      let server: Item[] = Array.from({ length: 6 + random(10) }, make).reverse();
      const read = (cursor: string | undefined) => {
        const older = cursor === undefined ? server : server.filter((item) => item.createdAt < cursor);
        const items = older.slice(0, SIZE);
        const more = older.length > SIZE;
        return { items, next: more ? (items[items.length - 1]?.createdAt ?? null) : null };
      };
      let held: { pages: { items: unknown[]; next: string | null }[]; pageParams: (string | undefined)[] } = {
        pages: [read(undefined)],
        pageParams: [undefined],
      };
      const flat = () => held.pages.flatMap((page) => page.items.map(idOf));
      const merge = (step: number) => {
        held = mergeFirstPageInto(held, read(undefined), idOf);
        const ids = flat();
        expect(new Set(ids).size, `seed ${String(seed)} step ${String(step)} duplicates`).toBe(ids.length);
        expect(ids, `seed ${String(seed)} step ${String(step)} order`).toEqual(
          server.slice(0, ids.length).map((item) => item.id),
        );
      };
      for (let step = 0; step < 40; step++) {
        const op = random(6);
        if (op === 0) {
          server = [make(), ...server];
        } else if (op === 1 && server.length > 0) {
          // An edit that replaces a row of the first page in place (the same time, another row).
          const at = random(Math.min(SIZE, server.length));
          const old = server[at];
          if (old) {
            server = server.map((item, index) =>
              index === at ? { ...old, id: `i${String(counter++)}` } : item,
            );
            // The edit is followed by its refresh before the first page can move on.
            merge(step);
          }
        } else if (op === 2 && server.length > 0) {
          // A deletion: the live event takes the row out of the held pages at once.
          const gone = server[random(server.length)];
          server = server.filter((item) => item !== gone);
          held = {
            ...held,
            pages: held.pages.map((page) => ({
              ...page,
              items: page.items.filter((item) => idOf(item) !== gone?.id),
            })),
          };
        } else if (op === 3) {
          const next = held.pages.at(-1)?.next;
          if (next) {
            held = {
              pages: [...held.pages, read(next)],
              pageParams: [...held.pageParams, next],
            };
          }
        } else {
          merge(step);
        }
      }
    }
  });
});

describe('A removal while a read is on its way', () => {
  it('Remove_DuringTheFirstLoad_ReadsTheListAgainSoTheTabIsNotBlank', async () => {
    let rows = [file('f1'), file('f2')];
    let calls = 0;
    const listFiles = vi.fn(() => {
      calls++;
      if (calls === 1) return new Promise<never>(() => undefined);
      return Promise.resolve({ items: rows, next: null });
    });
    const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
    const queryClient = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const view = renderHook(() => useConversationFiles(api, 'o', 'c1', {}, true), { wrapper });
    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(1);
    });

    rows = [file('f1')];
    act(() => {
      removeMessageFromTabs(queryClient, 'o', 'c1', 'm-f2');
    });

    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toEqual(['f1']);
    });
    expect(listFiles).toHaveBeenCalledTimes(2);
  });

  it('Remove_DuringAMerge_RunsTheMergeAgainAfterwards', async () => {
    let rows = [file('f1'), file('f2'), file('f3')];
    const pending: (() => void)[] = [];
    const listFiles = vi.fn(() => {
      const answer = { items: rows.slice(), next: null };
      if (listFiles.mock.calls.length === 2) {
        return new Promise<typeof answer>((resolve) => {
          pending.push(() => {
            resolve(answer);
          });
        });
      }
      return Promise.resolve(answer);
    });
    const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
    const queryClient = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const view = renderHook(() => useConversationFiles(api, 'o', 'c1', {}, true), { wrapper });
    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toHaveLength(3);
    });
    await refreshNow(queryClient);
    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(2);
    });

    rows = [file('f0'), file('f1'), file('f3')];
    act(() => {
      removeMessageFromTabs(queryClient, 'o', 'c1', 'm-f2');
    });

    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(3);
    });
    await waitFor(() => {
      expect(idsOf(view.result.current.data)).toEqual(['f0', 'f1', 'f3']);
    });
  });
});

describe('A failed refresh mark', () => {
  it('RefreshAll_OfAListNoScreenShows_ClearsItsFailedMark', async () => {
    let fail = false;
    const rows = [file('f1'), file('f2')];
    const listFiles = vi.fn(() =>
      fail ? Promise.reject(new Error('offline')) : Promise.resolve({ items: rows, next: 'a' }),
    );
    const api = { tabs: { listFiles, listLinks: vi.fn() } } as unknown as MessagingApi;
    const queryClient = new QueryClient();
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const view = renderHook(
      () => ({
        list: useConversationFiles(api, 'o', 'c1', {}, true),
        failed: useRefreshFailed(filesTabKey('o', 'c1', {})),
      }),
      { wrapper },
    );
    await waitFor(() => {
      expect(view.result.current.list.data?.pages).toHaveLength(1);
    });
    fail = true;
    await refreshNow(queryClient);
    await waitFor(() => {
      expect(view.result.current.failed).toBe(true);
    });

    view.unmount();
    refreshAllConversationTabs(queryClient, 'o');

    const again = renderHook(() => useRefreshFailed(filesTabKey('o', 'c1', {})));
    expect(again.result.current).toBe(false);
  });
});
