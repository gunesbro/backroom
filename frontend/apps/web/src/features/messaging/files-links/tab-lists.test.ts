import { QueryClient } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  filesTabKey,
  hasLinkMark,
  linksTabKey,
  refreshAllConversationTabs,
  refreshConversationTabs,
  removeMessageFromTabs,
} from './tab-lists';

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

describe('refreshConversationTabs', () => {
  it('Refresh_WithSeveralChangesInASecond_MarksTheListsOnceAndLeavesOthersAlone', () => {
    vi.useFakeTimers();
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), { pages: [], pageParams: [] });
    queryClient.setQueryData(linksTabKey('o', 'c1'), { pages: [], pageParams: [] });
    queryClient.setQueryData(filesTabKey('o', 'c2', {}), { pages: [], pageParams: [] });
    queryClient.setQueryData(['orgs', 'o', 'conversations', 'c1', 'pins'], { pages: [], pageParams: [] });
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');

    refreshConversationTabs(queryClient, 'o', 'c1');
    refreshConversationTabs(queryClient, 'o', 'c1');
    refreshConversationTabs(queryClient, 'o', 'c1');
    expect(invalidate).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1100);

    expect(invalidate).toHaveBeenCalledOnce();
    expect(queryClient.getQueryState(filesTabKey('o', 'c1', {}))?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(linksTabKey('o', 'c1'))?.isInvalidated).toBe(true);
    expect(queryClient.getQueryState(filesTabKey('o', 'c2', {}))?.isInvalidated).toBe(false);
    expect(queryClient.getQueryState(['orgs', 'o', 'conversations', 'c1', 'pins'])?.isInvalidated).toBe(
      false,
    );
  });
});

const file = (id: string, messageId: string) => ({ fileId: id, messageId });
const twoPages = {
  pages: [
    { items: [file('f1', 'm1'), file('f2', 'm2')], next: 'a' },
    { items: [file('f3', 'm3')], next: null },
  ],
  pageParams: [undefined, 'a'],
};

describe('refreshConversationTabs first page', () => {
  it('Refresh_OfAListOfTwoPages_CutsItBackToTheFirstPageBeforeReading', () => {
    vi.useFakeTimers();
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);

    refreshConversationTabs(queryClient, 'o', 'c1');
    vi.advanceTimersByTime(1100);

    const data = queryClient.getQueryData<typeof twoPages>(filesTabKey('o', 'c1', {}));
    expect(data?.pages).toHaveLength(1);
    expect(data?.pageParams).toEqual([undefined]);
  });
});

describe('refreshAllConversationTabs', () => {
  it('RefreshAll_AfterAReconnect_CutsEveryCachedListBackAndMarksItOld', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);
    queryClient.setQueryData(filesTabKey('o', 'c2', {}), twoPages);
    queryClient.setQueryData(filesTabKey('other', 'c3', {}), twoPages);

    refreshAllConversationTabs(queryClient, 'o');

    expect(queryClient.getQueryData<typeof twoPages>(filesTabKey('o', 'c1', {}))?.pages).toHaveLength(1);
    expect(queryClient.getQueryData<typeof twoPages>(filesTabKey('o', 'c2', {}))?.pages).toHaveLength(1);
    expect(queryClient.getQueryState(filesTabKey('o', 'c2', {}))?.isInvalidated).toBe(true);
    expect(queryClient.getQueryData<typeof twoPages>(filesTabKey('other', 'c3', {}))?.pages).toHaveLength(2);
  });
});

describe('removeMessageFromTabs', () => {
  it('Remove_OfAMessageInASecondPage_TakesItsRowsOutWithoutARequest', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');

    expect(removeMessageFromTabs(queryClient, 'o', 'c1', 'm3')).toBe(true);

    const data = queryClient.getQueryData<typeof twoPages>(filesTabKey('o', 'c1', {}));
    expect(data?.pages.map((page) => page.items.length)).toEqual([2, 0]);
    expect(invalidate).not.toHaveBeenCalled();
  });

  it('Remove_OfAMessageWithNoRows_ReportsThatNothingWasFound', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(filesTabKey('o', 'c1', {}), twoPages);

    expect(removeMessageFromTabs(queryClient, 'o', 'c1', 'm9')).toBe(false);
  });
});
