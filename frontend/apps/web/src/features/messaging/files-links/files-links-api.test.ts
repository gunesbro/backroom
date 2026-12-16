import { afterEach, describe, expect, it, vi } from 'vitest';
import { createConversationTabsApi } from './files-links-api';

afterEach(() => {
  vi.unstubAllGlobals();
});

const conversation = (org: string, id: string) =>
  `https://cell.example.test/api/v1/orgs/${org}/conversations/${id}`;
const token = () => Promise.resolve('t');

function answer(body: unknown) {
  const fetchMock = vi.fn(() =>
    Promise.resolve(
      new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    ),
  );
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

const calledUrl = (fetchMock: ReturnType<typeof vi.fn>) =>
  new URL(String((fetchMock.mock.calls[0] as unknown[])[0]));

describe('createConversationTabsApi', () => {
  it('ListFiles_SendsTheFiltersAndTheCursor', async () => {
    const fetchMock = answer({ items: [], next: null });

    await createConversationTabsApi(conversation, token).listFiles(
      'o1',
      'c1',
      { kind: 'image', sharedBy: 'a1' },
      'cursor-1',
    );

    const url = calledUrl(fetchMock);
    expect(url.pathname).toBe('/api/v1/orgs/o1/conversations/c1/files');
    expect(Object.fromEntries(url.searchParams)).toEqual({
      limit: '50',
      kind: 'image',
      sharedBy: 'a1',
      before: 'cursor-1',
    });
  });

  it('ListFiles_ReadsItemsAndSkipsWhatIsMissingTheIds', async () => {
    answer({
      items: [
        {
          fileId: 'f1',
          name: 'a.png',
          size: 5,
          kind: 'image',
          hasThumbnail: true,
          sharedBy: 'a1',
          messageId: 'm1',
          createdAt: 'x',
        },
        { name: 'no id' },
        'junk',
      ],
      next: 'n1',
    });

    const page = await createConversationTabsApi(conversation, token).listFiles('o1', 'c1', {}, undefined);

    expect(page).toEqual({
      items: [
        {
          fileId: 'f1',
          name: 'a.png',
          size: 5,
          kind: 'image',
          hasThumbnail: true,
          sharedBy: 'a1',
          messageId: 'm1',
          createdAt: 'x',
        },
      ],
      next: 'n1',
    });
  });

  it('ListLinks_ReadsItemsAndTheEnd', async () => {
    const fetchMock = answer({
      items: [
        { messageId: 'm1', url: 'https://a.example/x', host: 'a.example', sharedBy: 'a1', createdAt: 'x' },
      ],
      next: null,
    });

    const page = await createConversationTabsApi(conversation, token).listLinks('o1', 'c1', undefined);

    expect(calledUrl(fetchMock).pathname).toBe('/api/v1/orgs/o1/conversations/c1/links');
    expect(page.items).toHaveLength(1);
    expect(page.next).toBeNull();
  });
});
