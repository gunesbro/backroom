import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import type { LexicalEditor } from 'lexical';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Channel, type Message, type MessagingApi } from '../api';
import { clearThumbnailUrls } from '../attachments/thumbnail-cache';
import type { Attachment, FilesApi } from '../attachments/types';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import { $writeBlocks } from '../rich-text/lexical-blocks';
import { forgetSeqs } from '../seq-memory';
import { Workspace } from '../workspace';
import type { ConversationFile, ConversationLink, TabPage } from './types';

const flags = vi.hoisted(() => ({ attachments: true, richText: true }));
const saved = vi.hoisted(() => ({ calls: [] as { name: string; url: string }[] }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      dmsEnabled: true,
      threadsEnabled: true,
      get richTextEnabled() {
        return flags.richText;
      },
      get attachmentsEnabled() {
        return flags.attachments;
      },
    },
  };
});

vi.mock('../attachments/save-file', () => ({
  startDownload: (url: string, name: string) => {
    saved.calls.push({ name, url });
  },
}));

const OWN_ID = '00000000-0000-4000-8000-000000000001';
const OTHER_ID = '00000000-0000-4000-8000-000000000002';
const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };

const ARCHIVE: ConversationFile = {
  fileId: 'f-fig',
  name: 'icon-set-v3.bin',
  size: Math.round(14.2 * 1024 * 1024),
  kind: 'other',
  hasThumbnail: false,
  sharedBy: OTHER_ID,
  messageId: 'm-fig',
  createdAt: '2026-10-21T10:00:00Z',
};
const SHEET: ConversationFile = {
  ...ARCHIVE,
  fileId: 'f-xls',
  name: 'sprint-takvimi.xlsx',
  size: 86 * 1024,
  kind: 'spreadsheet',
  messageId: 'm-xls',
  createdAt: '2026-10-18T10:00:00Z',
};
const LINK: ConversationLink = {
  messageId: 'm-link',
  url: 'https://example.test/roadmap',
  host: 'example.test',
  sharedBy: OTHER_ID,
  createdAt: '2026-10-12T10:00:00Z',
};

const PHOTO: Attachment = {
  fileId: 'f-photo',
  name: 'photo.png',
  size: 20_000,
  kind: 'image',
  hasThumbnail: true,
};

const message = (id: string, extra: Partial<Message> = {}): Message => ({
  id,
  seq: 2,
  versionSeq: 5,
  clientMessageId: `client-${id}`,
  authorAccountId: OTHER_ID,
  text: 'hello',
  createdAt: '2026-11-22T10:00:00Z',
  ...extra,
});

function fakeFiles(withThumbnails = false) {
  return {
    start: vi.fn(),
    put: vi.fn(),
    complete: vi.fn(),
    downloadUrl: vi.fn(() =>
      Promise.resolve({ url: 'https://store.example.test/b/k?sig=1', expiresAt: '2026-12-11T10:01:00Z' }),
    ),
    remove: vi.fn(() => Promise.resolve()),
    ...(withThumbnails
      ? {
          thumbnailUrl: vi.fn((_org: string, fileId: string, size: number) =>
            Promise.resolve({
              url: `https://store.example.test/t/${fileId}/${String(size)}?sig=1`,
              expiresAt: new Date(Date.now() + 60_000).toISOString(),
            }),
          ),
        }
      : {}),
  } as unknown as FilesApi & { downloadUrl: ReturnType<typeof vi.fn> };
}

function fakeApi({
  files = fakeFiles(),
  messages = [],
  listFiles = vi.fn(() =>
    Promise.resolve({ items: [ARCHIVE, SHEET], next: null } as TabPage<ConversationFile>),
  ),
  listLinks = vi.fn(() => Promise.resolve({ items: [LINK], next: null } as TabPage<ConversationLink>)),
  listConversationMembers = vi.fn(() => Promise.resolve({ members: [], next: null })),
  listMembers = vi.fn(() =>
    Promise.resolve({
      members: [
        { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
        { accountId: OTHER_ID, displayName: 'Veli Yilmaz', email: null },
      ],
      next: null,
    }),
  ),
  listMessages = vi.fn(() => Promise.resolve({ messages, next: null })),
}: {
  files?: FilesApi;
  messages?: Message[];
  listFiles?: ReturnType<typeof vi.fn>;
  listLinks?: ReturnType<typeof vi.fn>;
  listConversationMembers?: ReturnType<typeof vi.fn>;
  listMembers?: ReturnType<typeof vi.fn>;
  listMessages?: ReturnType<typeof vi.fn>;
} = {}) {
  return {
    files,
    tabs: { listFiles, listLinks },
    listConversations: () => Promise.resolve({ conversations: [GENERAL], next: null }),
    browseChannels: () => Promise.resolve({ channels: [GENERAL], next: null }),
    getConversation: (_org: string, conversationId: string) =>
      Promise.resolve({
        id: conversationId,
        kind: 'public_channel' as const,
        name: GENERAL.name,
        description: null,
        createdAt: GENERAL.createdAt,
        archivedAt: null,
        memberCount: 2,
        ownerAccountId: null,
        role: 'member' as const,
      }),
    listConversationMembers,
    listMyPermissions: () => Promise.resolve([]),
    listMessages,
    listFollowedThreads: vi.fn(() => Promise.resolve({ threads: [], next: null })),
    putReadState: vi.fn(),
    getSeen: vi.fn(() => Promise.resolve({})),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    ...noSyncApi,
    listMembers,
  } as unknown as MessagingApi;
}

const listeners = new Map<string, ((payload: never) => void)[]>();
const statusListeners: ((status: string, reconnected: boolean) => void)[] = [];
const emit = (event: string, payload: unknown) => {
  act(() => {
    for (const listener of listeners.get(event) ?? []) listener(payload as never);
  });
};

function renderWorkspace(api: MessagingApi, locale: 'en' | 'tr' = 'en') {
  forgetSeqs();
  listeners.clear();
  statusListeners.length = 0;
  const realtime = {
    start: vi.fn(),
    stop: vi.fn(() => Promise.resolve()),
    subscribeOrganization: vi.fn(),
    unsubscribeOrganization: vi.fn(),
    subscribeConversation: vi.fn(),
    unsubscribeConversation: vi.fn(),
    watchPresence: vi.fn(),
    reportActivity: vi.fn(),
    typing: vi.fn(),
    on: (event: string, listener: (payload: never) => void) => {
      listeners.set(event, [...(listeners.get(event) ?? []), listener]);
      return () => undefined;
    },
    onStatus: (listener: (status: string, reconnected: boolean) => void) => {
      statusListeners.push(listener);
      return () => undefined;
    },
    status: () => 'connected',
  } as unknown as RealtimeClient;
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const view = render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <MessagingApiContext.Provider value={() => api}>
            <RealtimeContext.Provider value={() => realtime}>
              <Workspace
                organization={{
                  id: 'org-1',
                  name: 'Acme',
                  cell: { id: 'a', url: 'https://cell.example.test' },
                }}
              />
            </RealtimeContext.Provider>
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
  return { ...view, queryClient };
}

beforeAll(async () => {
  await preloadWorkspaceModules();
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 56 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.getAttribute('role') === 'feed' ||
          this.className.includes('bm-pins__scroll') ||
          this.className.includes('bm-tabs__scroll')
          ? 400
          : 0;
      },
    },
  });
});

beforeEach(() => {
  flags.attachments = true;
  flags.richText = true;
  saved.calls.length = 0;
  clearThumbnailUrls();
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

const openTab = async (name: string) => {
  fireEvent.click(await screen.findByRole('tab', { name }));
  return screen.findByRole('tabpanel', { name });
};
const openFiles = () => openTab('Files');

/** Lets the one-second wait before a list is read again pass, without waiting for it. */
async function passDebounce() {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  await act(async () => {
    await vi.advanceTimersByTimeAsync(1100);
  });
  vi.useRealTimers();
}

const posted = (extra: Partial<Message>) => ({
  orgId: 'org-1',
  conversationId: 'c-general',
  changeSeq: 4,
  epoch: 'e1',
  message: message('m-new', { seq: 3, ...extra }),
});
const edited = (messageId: string, extra: Record<string, unknown>) => ({
  orgId: 'org-1',
  conversationId: 'c-general',
  messageId,
  versionSeq: 9,
  changeSeq: 5,
  blocks: [],
  text: 'edited',
  editedAt: '2026-11-22T10:05:00Z',
  epoch: 'e1',
  ...extra,
});
const deleted = (messageId: string) => ({
  orgId: 'org-1',
  conversationId: 'c-general',
  messageId,
  versionSeq: 9,
  changeSeq: 6,
  epoch: 'e1',
});
const LINK_BLOCKS = [
  {
    type: 'paragraph',
    children: [{ type: 'text', text: 'see', marks: [{ type: 'link', href: 'https://example.test/a' }] }],
  },
];
const pageOf = (page: number, size = 50) =>
  Array.from({ length: size }, (_, index) => {
    const n = page * size + index;
    return {
      ...ARCHIVE,
      fileId: `f${String(n)}`,
      name: `file-${String(n)}.bin`,
      messageId: `m${String(n)}`,
    };
  });
/** Scrolls so that the last row of what is loaded is in view (as a person does), not beyond it. */
const scrollToLoadedEnd = (container: HTMLElement, loaded: number) => {
  const scroller = container.querySelector<HTMLElement>('.bm-tabs__scroll');
  if (!scroller) throw new Error('no scroller');
  const rows = [...container.querySelectorAll<HTMLElement>('.bm-tabs__row')].filter(
    (row) => Number(row.dataset.index) > 0,
  );
  const row = rows.at(-1);
  const start = Number(/translateY\((-?[\d.]+)px\)/.exec(row?.style.transform ?? '')?.[1] ?? 0);
  const height = start / Number(row?.dataset.index ?? 1);
  act(() => {
    scroller.scrollTop = (loaded - 1) * height;
    fireEvent.scroll(scroller);
  });
};
const scrollToTop = (container: HTMLElement) => {
  const scroller = container.querySelector<HTMLElement>('.bm-tabs__scroll');
  if (!scroller) throw new Error('no scroller');
  act(() => {
    scroller.scrollTop = 0;
    fireEvent.scroll(scroller);
  });
};
const FLAT = (before: string | undefined) => (before === undefined ? 0 : Number(before));

describe('The tab row in the workspace', () => {
  it('TabRow_OffersMessagesFilesAndLinks_OnlyWithTheirFlags', async () => {
    flags.richText = false;
    const { unmount } = renderWorkspace(fakeApi());
    await screen.findByRole('textbox', { name: 'Message #general' });
    expect(screen.getAllByRole('tab').map((tab) => tab.textContent)).toEqual(['Messages', 'Files']);
    unmount();

    flags.richText = true;
    flags.attachments = false;
    renderWorkspace(fakeApi());
    await screen.findByRole('textbox', { name: 'Message #general' });
    expect(screen.getAllByRole('tab').map((tab) => tab.textContent)).toEqual(['Messages', 'Links']);
  });

  it('TabRow_WithNeitherFlag_IsNotThereAndTheMessagesAreNotWrapped', async () => {
    flags.richText = false;
    flags.attachments = false;
    renderWorkspace(fakeApi());

    await screen.findByRole('textbox', { name: 'Message #general' });

    expect(screen.queryByRole('tablist')).toBeNull();
    expect(screen.queryByRole('tabpanel')).toBeNull();
  });

  it('TabRow_FollowsTheTabsPattern_AndSwitchesWithTheArrowKeysAndHomeAndEnd', async () => {
    renderWorkspace(fakeApi());
    const messagesTab = await screen.findByRole('tab', { name: 'Messages' });
    expect(messagesTab).toHaveAttribute('aria-selected', 'true');
    expect(messagesTab).toHaveAttribute('tabindex', '0');
    expect(screen.getByRole('tab', { name: 'Files' })).toHaveAttribute('tabindex', '-1');

    fireEvent.keyDown(messagesTab, { key: 'ArrowRight' });
    const files = await screen.findByRole('tab', { name: 'Files' });
    expect(files).toHaveAttribute('aria-selected', 'true');
    expect(files).toHaveFocus();
    expect(await screen.findByRole('tabpanel', { name: 'Files' })).toBeInTheDocument();

    fireEvent.keyDown(files, { key: 'End' });
    expect(screen.getByRole('tab', { name: 'Links' })).toHaveAttribute('aria-selected', 'true');
    fireEvent.keyDown(screen.getByRole('tab', { name: 'Links' }), { key: 'ArrowRight' });
    expect(screen.getByRole('tab', { name: 'Messages' })).toHaveAttribute('aria-selected', 'true');
    fireEvent.keyDown(screen.getByRole('tab', { name: 'Messages' }), { key: 'ArrowLeft' });
    expect(screen.getByRole('tab', { name: 'Links' })).toHaveAttribute('aria-selected', 'true');
    fireEvent.keyDown(screen.getByRole('tab', { name: 'Links' }), { key: 'Home' });
    expect(screen.getByRole('tab', { name: 'Messages' })).toHaveFocus();
  });

  it('TabRow_InTurkish_UsesTheDesignTexts', async () => {
    renderWorkspace(fakeApi(), 'tr');

    const tabs = await screen.findAllByRole('tab');
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Mesajlar', 'Dosyalar', 'Bağlantılar']);
    fireEvent.click(screen.getByRole('tab', { name: 'Dosyalar' }));
    const panel = await screen.findByRole('tabpanel', { name: 'Dosyalar' });

    expect(await within(panel).findByText('Veli Yilmaz · 21 Eki · 14,2 MB')).toBeInTheDocument();
    for (const name of ['Tümü', 'Belgeler', 'Görseller', 'Tablolar']) {
      expect(within(panel).getByRole('button', { name })).toBeInTheDocument();
    }
    expect(within(panel).getByRole('button', { name: /^Paylaşan/ })).toBeInTheDocument();
  });

  it('SwitchingBack_KeepsTheDraftAndTheMessagesInThePage', async () => {
    renderWorkspace(fakeApi({ messages: [message('m-1')] }));
    const field = await screen.findByRole('textbox', { name: 'Message #general' });
    act(() => {
      (field as HTMLElement & { __lexicalEditor?: LexicalEditor }).__lexicalEditor?.update(
        () => {
          $writeBlocks([{ type: 'paragraph', children: [{ type: 'text', text: 'half a thought' }] }]);
        },
        { discrete: true },
      );
    });
    expect(field).toHaveTextContent('half a thought');
    const view = field.closest('.bm-view');

    await openFiles();
    expect(view).toHaveAttribute('data-away', 'true');
    expect(view).toHaveAttribute('inert');
    expect(field).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'Messages' }));

    expect(view).not.toHaveAttribute('data-away');
    expect(view).not.toHaveAttribute('inert');
    expect(screen.getByRole('textbox', { name: 'Message #general' })).toBe(field);
    expect(field).toHaveTextContent('half a thought');
  });
});

describe('The Files tab', () => {
  it('Files_ListsRowsWithNameDateAndSize_InTheDesignsOrder', async () => {
    renderWorkspace(fakeApi());

    const panel = await openFiles();

    expect(await within(panel).findByText('icon-set-v3.bin')).toBeInTheDocument();
    expect(within(panel).getByText('Veli Yilmaz · Oct 21 · 14.2 MB')).toBeInTheDocument();
    expect(within(panel).getByText('Veli Yilmaz · Oct 18 · 86 KB')).toBeInTheDocument();
  });

  it('Files_SharedBySomeoneWhoseNameIsOnALaterMemberPage_ReadsFurtherPagesForTheName', async () => {
    const listMembers = vi
      .fn()
      .mockResolvedValueOnce({
        members: [{ accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' }],
        next: 'p2',
      })
      .mockResolvedValueOnce({
        members: [{ accountId: OTHER_ID, displayName: 'Veli Yilmaz', email: null }],
        next: null,
      });
    renderWorkspace(fakeApi({ listMembers }));

    const panel = await openFiles();

    expect(await within(panel).findByText('Veli Yilmaz · Oct 21 · 14.2 MB')).toBeInTheDocument();
    expect(listMembers).toHaveBeenCalledTimes(2);
  });

  it('Filters_AskTheServerForTheKind', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    fireEvent.click(within(panel).getByRole('button', { name: 'Documents' }));

    await waitFor(() => {
      expect(listFiles).toHaveBeenLastCalledWith(
        'org-1',
        'c-general',
        { kind: 'document' },
        undefined,
        expect.anything(),
      );
    });
    expect(within(panel).getByRole('button', { name: 'Documents' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('SharedBy_ListsTheChannelsMembersAcrossPagesWithSearch_AndFiltersBySharer', async () => {
    const listConversationMembers = vi
      .fn()
      .mockResolvedValueOnce({
        members: [{ accountId: OWN_ID, role: 'owner', joinedAt: '2026-11-20T09:00:00Z' }],
        next: 'm2',
      })
      .mockResolvedValueOnce({
        members: [{ accountId: OTHER_ID, role: 'member', joinedAt: '2026-11-21T09:00:00Z' }],
        next: null,
      });
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles, listConversationMembers }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    fireEvent.click(within(panel).getByRole('button', { name: 'Shared by' }));
    const group = await screen.findByRole('group', { name: 'People who can share in this conversation' });

    // The second page of members is read, so the person on it is offered.
    await within(group).findByRole('button', { name: 'Veli Yilmaz' });
    expect(listConversationMembers).toHaveBeenCalledTimes(2);
    fireEvent.change(within(group).getByRole('searchbox'), { target: { value: 'ali' } });
    expect(within(group).queryByRole('button', { name: 'Veli Yilmaz' })).toBeNull();
    expect(within(group).getByRole('button', { name: 'Alice Example' })).toBeInTheDocument();
    fireEvent.change(within(group).getByRole('searchbox'), { target: { value: '' } });
    fireEvent.click(within(group).getByRole('button', { name: 'Veli Yilmaz' }));

    await waitFor(() => {
      expect(listFiles).toHaveBeenLastCalledWith(
        'org-1',
        'c-general',
        { sharedBy: OTHER_ID },
        undefined,
        expect.anything(),
      );
    });
    expect(screen.queryByRole('group', { name: 'People who can share in this conversation' })).toBeNull();
    expect(within(panel).getByRole('button', { name: 'Shared by: Veli Yilmaz' })).toHaveFocus();
  });

  it('Files_WhenAPageIsEmptyButPointsOn_KeepsFollowingIt', async () => {
    const listFiles = vi
      .fn()
      .mockResolvedValueOnce({ items: [], next: 'c1' })
      .mockResolvedValueOnce({ items: [], next: 'c2' })
      .mockResolvedValueOnce({ items: [ARCHIVE], next: null });
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();

    expect(await within(panel).findByText('icon-set-v3.bin')).toBeInTheDocument();
    expect(listFiles.mock.calls.map((call) => call[3] as unknown)).toEqual([undefined, 'c1', 'c2']);
  });

  it('Files_WhenManyPagesInARowAreEmpty_StopsAndOffersLoadMore', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [], next: 'more' }));
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();

    const more = await within(panel).findByRole('button', { name: 'Load more' });
    const calls = listFiles.mock.calls.length;
    expect(calls).toBeLessThanOrEqual(10);
    await act(async () => {
      await Promise.resolve();
    });
    expect(listFiles.mock.calls.length).toBe(calls);

    fireEvent.click(more);
    await waitFor(() => {
      expect(listFiles.mock.calls.length).toBeGreaterThan(calls);
    });
  });

  it('Files_ScrolledThroughMoreThanTwentyPages_ReadsOnlyAsScrolledAndKeepsTheStart', async () => {
    const listFiles = vi.fn((_org: string, _id: string, _filter: unknown, before: string | undefined) => {
      const page = FLAT(before);
      return Promise.resolve({ items: pageOf(page), next: page < 24 ? String(page + 1) : null });
    });
    const { container } = renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('file-0.bin');
    // Nothing runs on by itself: one page until the person scrolls.
    await act(async () => {
      await Promise.resolve();
    });
    expect(listFiles).toHaveBeenCalledTimes(1);

    for (let page = 2; page <= 25; page++) {
      scrollToLoadedEnd(container, (page - 1) * 50);
      await waitFor(() => {
        expect(listFiles).toHaveBeenCalledTimes(page);
      });
    }

    // Every page was asked for once, in order, and the first page is still the start of the list.
    expect(listFiles.mock.calls.map((call) => call[3] as unknown)).toEqual([
      undefined,
      ...Array.from({ length: 24 }, (_, index) => String(index + 1)),
    ]);
    scrollToTop(container);
    expect(await within(panel).findByText('file-0.bin')).toBeInTheDocument();
  });

  it('Files_AfterFortyPages_StopsReadingAndSaysTheListShowsTheNewestOnes', async () => {
    const listFiles = vi.fn((_org: string, _id: string, _filter: unknown, before: string | undefined) => {
      const page = FLAT(before);
      return Promise.resolve({ items: pageOf(page), next: String(page + 1) });
    });
    const { container } = renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('file-0.bin');

    for (let page = 2; page <= 40; page++) {
      scrollToLoadedEnd(container, (page - 1) * 50);
      await waitFor(() => {
        expect(listFiles).toHaveBeenCalledTimes(page);
      });
    }
    scrollToLoadedEnd(container, 2000);

    expect(await within(panel).findByText(/Showing the newest 2000\./)).toBeInTheDocument();
    await act(async () => {
      await Promise.resolve();
    });
    expect(listFiles).toHaveBeenCalledTimes(40);
  });

  it('Files_WhenTheServerHasNoFileList_SaysItIsNotAvailableWithoutRetry', async () => {
    const listFiles = vi.fn(() => Promise.reject(new ApiError(404, 'files.attachments_unavailable')));
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();

    expect(await within(panel).findByText('The file list is not available yet.')).toBeInTheDocument();
    expect(within(panel).queryByRole('button', { name: 'Try again' })).toBeNull();
  });

  it('Files_WhenEmpty_SaysSo', async () => {
    renderWorkspace(fakeApi({ listFiles: vi.fn(() => Promise.resolve({ items: [], next: null })) }));
    const panel = await openFiles();

    expect(
      await within(panel).findByText('No files have been shared in this conversation yet.'),
    ).toBeInTheDocument();
  });

  it('Rows_HaveIconButtonsNamedInFull', async () => {
    renderWorkspace(fakeApi());
    const panel = await openFiles();

    const download = await within(panel).findByRole('button', { name: 'Download icon-set-v3.bin' });
    const goTo = within(panel).getByRole('button', { name: 'Go to the message with icon-set-v3.bin' });

    // No visible text of their own: a picture, named by the label and the tooltip.
    expect(download).toHaveTextContent('');
    expect(download).toHaveAttribute('title', 'Download icon-set-v3.bin');
    expect(goTo).toHaveTextContent('');
    expect(goTo).toHaveAttribute('title', 'Go to the message with icon-set-v3.bin');
  });

  it('Download_FromARow_UsesTheSignedAddressOfTheApiAndAnnouncesIt', async () => {
    const files = fakeFiles();
    let release: (() => void) | undefined;
    const downloadUrl = vi.fn(
      () =>
        new Promise<{ url: string; expiresAt: string }>((resolve) => {
          release = () => {
            resolve({ url: 'https://store.example.test/b/k?sig=1', expiresAt: '2026-12-11T10:01:00Z' });
          };
        }),
    );
    Object.assign(files, { downloadUrl });
    renderWorkspace(fakeApi({ files }));
    const panel = await openFiles();

    fireEvent.click(await within(panel).findByRole('button', { name: 'Download icon-set-v3.bin' }));

    expect(await within(panel).findByText('Downloading…')).toBeInTheDocument();
    act(() => {
      release?.();
    });
    await waitFor(() => {
      expect(saved.calls).toEqual([{ name: 'icon-set-v3.bin', url: 'https://store.example.test/b/k?sig=1' }]);
    });
    expect(files.downloadUrl).toHaveBeenCalledWith('org-1', 'f-fig');
    await waitFor(() => {
      expect(within(panel).queryByText('Downloading…')).toBeNull();
    });
  });
});

describe('Go to message from a tab', () => {
  const goToFile = async () => {
    const panel = await openFiles();
    fireEvent.click(
      await within(panel).findByRole('button', { name: 'Go to the message with icon-set-v3.bin' }),
    );
  };

  it('GoToMessage_OfALoadedMessage_ShowsTheMessagesAndKeepsTheFocusInTheTabRow', async () => {
    renderWorkspace(fakeApi({ messages: [message('m-fig')] }));

    await goToFile();

    await waitFor(() => {
      expect(screen.getByRole('tab', { name: 'Messages' })).toHaveAttribute('aria-selected', 'true');
    });
    expect(screen.queryByRole('tabpanel', { name: 'Files' })).toBeNull();
  });

  it('GoToMessage_OfAMessageThatIsNotLoaded_ReadsTheWindowAroundIt', async () => {
    const listMessages = vi.fn((_org: string, _id: string, params?: { around?: string }) =>
      Promise.resolve({
        messages: params?.around === 'm-fig' ? [message('m-fig', { seq: 1 })] : [message('m-1')],
        next: null,
        ...(params?.around === undefined ? {} : { newest: true }),
      }),
    );
    renderWorkspace(fakeApi({ listMessages }));

    await goToFile();

    await waitFor(() => {
      expect(listMessages).toHaveBeenCalledWith('org-1', 'c-general', { around: 'm-fig' }, expect.anything());
    });
  });

  it('GoToMessage_WhenTheMessageIsGone_SaysSoInTheMessagesView', async () => {
    const listMessages = vi.fn((_org: string, _id: string, params?: { around?: string }) =>
      params?.around === undefined
        ? Promise.resolve({ messages: [message('m-1')], next: null })
        : Promise.reject(new ApiError(404, 'messaging.message_not_found')),
    );
    renderWorkspace(fakeApi({ listMessages }));

    await goToFile();

    expect(await screen.findByText(/This message can no longer be shown\./)).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Messages' })).toHaveFocus();
  });

  it('GoToMessage_WhenTheReadFails_SaysSomethingWentWrong', async () => {
    const listMessages = vi.fn((_org: string, _id: string, params?: { around?: string }) =>
      params?.around === undefined
        ? Promise.resolve({ messages: [message('m-1')], next: null })
        : Promise.reject(new ApiError(500, 'server.error')),
    );
    renderWorkspace(fakeApi({ listMessages }));

    await goToFile();

    expect(await screen.findByText(/Something went wrong\. Try again\./)).toBeInTheDocument();
  });

  it('GoToMessage_OfAReplyInAThread_OpensTheThread', async () => {
    const reply: ConversationFile = { ...ARCHIVE, threadId: 'th-1', rootMessageId: 'm-root' };
    const listMessages = vi.fn((_org: string, id: string) =>
      Promise.resolve({
        messages:
          id === 'th-1'
            ? [message('m-fig')]
            : [
                message('m-root', {
                  kind: 'text',
                  thread: { threadId: 'th-1', replyCount: 1, lastReplyAt: '2026-11-22T10:00:00Z' },
                }),
              ],
        next: null,
      }),
    );
    renderWorkspace(
      fakeApi({
        listMessages,
        listFiles: vi.fn(() => Promise.resolve({ items: [reply], next: null })),
      }),
    );

    await goToFile();

    expect(await screen.findByRole('button', { name: 'Close thread' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Messages' })).toHaveAttribute('aria-selected', 'true');
  });
});

describe('The Links tab', () => {
  it('Links_ShowTheRealAddressAsASafeLink_WithHostSharerAndDate', async () => {
    renderWorkspace(fakeApi());
    const panel = await openTab('Links');

    const link = await within(panel).findByRole('link', { name: 'https://example.test/roadmap' });

    expect(link).toHaveAttribute('href', 'https://example.test/roadmap');
    expect(link).toHaveAttribute('rel', 'noopener noreferrer');
    expect(link).toHaveAttribute('target', '_blank');
    expect(within(panel).getByText('Link · example.test · Veli Yilmaz · Oct 12')).toBeInTheDocument();
  });

  it('Links_WithAnUnsafeAddress_AreShownAsTextNotAsALink', async () => {
    const listLinks = vi.fn(() =>
      Promise.resolve({ items: [{ ...LINK, url: 'javascript:alert(1)', host: 'x' }], next: null }),
    );
    renderWorkspace(fakeApi({ listLinks }));
    const panel = await openTab('Links');

    expect(await within(panel).findByText('javascript:alert(1)')).toBeInTheDocument();
    expect(within(panel).queryByRole('link')).toBeNull();
  });

  it('Links_WhenTheServerHasNoLinkList_SaysItIsNotAvailable', async () => {
    const listLinks = vi.fn(() => Promise.reject(new ApiError(404, 'messaging.links_unavailable')));
    renderWorkspace(fakeApi({ listLinks }));
    const panel = await openTab('Links');

    expect(await within(panel).findByText('The link list is not available yet.')).toBeInTheDocument();
  });

  it('Tabs_Accessibility_HasNoViolations', async () => {
    const { container } = renderWorkspace(fakeApi({ messages: [message('m-1')] }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);
  });
});

describe('The lists follow live changes', () => {
  const withFiles = (id: string) => message(id, { attachments: [{ ...PHOTO, hasThumbnail: false }] });

  it('LiveMessage_WithAFile_ReadsOnlyTheFirstPageAgain', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');
    expect(listFiles).toHaveBeenCalledTimes(1);

    emit('MessagePosted.v2', posted({ attachments: [{ ...PHOTO, hasThumbnail: false }] }));
    await passDebounce();

    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(2);
    });
    expect(listFiles).toHaveBeenLastCalledWith('org-1', 'c-general', {}, undefined, expect.anything());
  });

  it('LiveMessage_WithoutFilesOrLinks_ReadsNothing', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessagePosted.v2', posted({}));
    await passDebounce();

    expect(listFiles).toHaveBeenCalledTimes(1);
  });

  it('LiveMessage_ForwardedWithALinkInItsNote_ReadsTheLinksAgain', async () => {
    const listLinks = vi.fn(() => Promise.resolve({ items: [LINK], next: null }));
    renderWorkspace(fakeApi({ listLinks }));
    const panel = await openTab('Links');
    await within(panel).findByText('https://example.test/roadmap');

    emit(
      'MessagePosted.v2',
      posted({
        noteBlocks: LINK_BLOCKS,
        forward: { source: { kind: 'public_channel', name: 'x' }, deleted: false },
      }),
    );
    await passDebounce();

    await waitFor(() => {
      expect(listLinks).toHaveBeenCalledTimes(2);
    });
  });

  it('LiveEdit_OfAPlainTextMessage_ReadsNothing', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles, messages: [message('m-plain')] }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessageEdited', edited('m-plain', {}));
    await passDebounce();

    expect(listFiles).toHaveBeenCalledTimes(1);
  });

  it('LiveEdit_ThatTakesTheFilesAway_RemovesTheRowWithoutARequest', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE, SHEET], next: null }));
    renderWorkspace(fakeApi({ listFiles, messages: [withFiles('m-fig')] }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessageEdited', edited('m-fig', { attachments: [] }));

    await waitFor(() => {
      expect(within(panel).queryByText('icon-set-v3.bin')).toBeNull();
    });
    expect(within(panel).getByText('sprint-takvimi.xlsx')).toBeInTheDocument();
    await passDebounce();
    expect(listFiles).toHaveBeenCalledTimes(1);
  });

  it('LiveEdit_ThatKeepsFiles_ReadsTheFirstPageAgain', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles, messages: [withFiles('m-fig')] }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessageEdited', edited('m-fig', { attachments: [{ ...PHOTO, hasThumbnail: false }] }));
    await passDebounce();

    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(2);
    });
  });

  it('LiveEdit_ThatAddsALink_ReadsTheLinksAgain', async () => {
    const listLinks = vi.fn(() => Promise.resolve({ items: [LINK], next: null }));
    renderWorkspace(fakeApi({ listLinks, messages: [message('m-plain')] }));
    const panel = await openTab('Links');
    await within(panel).findByText('https://example.test/roadmap');

    emit('MessageEdited', edited('m-plain', { blocks: LINK_BLOCKS }));
    await passDebounce();

    await waitFor(() => {
      expect(listLinks).toHaveBeenCalledTimes(2);
    });
  });

  it('LiveDelete_OfAMessageWithFiles_RemovesTheRowWithoutARequest', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE, SHEET], next: null }));
    renderWorkspace(fakeApi({ listFiles, messages: [withFiles('m-fig')] }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessageDeleted', deleted('m-fig'));

    await waitFor(() => {
      expect(within(panel).queryByText('icon-set-v3.bin')).toBeNull();
    });
    await passDebounce();
    expect(listFiles).toHaveBeenCalledTimes(1);
  });

  it('LiveDelete_OfAPlainTextMessage_ReadsNothing', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles, messages: [message('m-plain')] }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessageDeleted', deleted('m-plain'));
    await passDebounce();

    expect(listFiles).toHaveBeenCalledTimes(1);
  });

  it('Reconnect_ReadsTheFirstPageOfTheOpenListsAgain', async () => {
    const listFiles = vi.fn(() => Promise.resolve({ items: [ARCHIVE], next: null }));
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');
    expect(statusListeners.length).toBeGreaterThan(0);

    act(() => {
      for (const listener of statusListeners) listener('connected', true);
    });

    await waitFor(() => {
      expect(listFiles).toHaveBeenCalledTimes(2);
    });
  });

  it('Refresh_ThatFails_KeepsTheRowsAndTryAgainReadsTheListAgain', async () => {
    const listFiles = vi
      .fn()
      .mockResolvedValueOnce({ items: [ARCHIVE], next: null })
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce({ items: [ARCHIVE, SHEET], next: null });
    renderWorkspace(fakeApi({ listFiles }));
    const panel = await openFiles();
    await within(panel).findByText('icon-set-v3.bin');

    emit('MessagePosted.v2', posted({ attachments: [{ ...PHOTO, hasThumbnail: false }] }));
    await passDebounce();
    const retry = await within(panel).findByRole('button', { name: 'Try again' });
    expect(within(panel).getByText('icon-set-v3.bin')).toBeInTheDocument();
    expect(listFiles).toHaveBeenCalledTimes(2);

    fireEvent.click(retry);

    expect(await within(panel).findByText('sprint-takvimi.xlsx')).toBeInTheDocument();
    expect(listFiles).toHaveBeenCalledTimes(3);
  });
});

describe('Thumbnails in messages', () => {
  it('Message_WithAnImageThumbnail_ShowsThe360PictureWithEmptyAlternativeText', async () => {
    const files = fakeFiles(true);
    const { container } = renderWorkspace(
      fakeApi({ files, messages: [message('m-1', { attachments: [PHOTO] })] }),
    );

    await screen.findByText('photo.png');
    const image = await waitFor(() => {
      const found = container.querySelector('img.bm-thumb__image');
      if (!found) throw new Error('no picture yet');
      return found;
    });

    expect(image).toHaveAttribute('src', 'https://store.example.test/t/f-photo/360?sig=1');
    expect(image).toHaveAttribute('alt', '');
    expect(image).toHaveAttribute('referrerpolicy', 'no-referrer');
    expect(image).toHaveAttribute('loading', 'lazy');
  });

  it('Message_WithoutAThumbnailFlag_AsksForNoPicture', async () => {
    const files = fakeFiles(true);
    const { container } = renderWorkspace(
      fakeApi({
        files,
        messages: [message('m-1', { attachments: [{ ...PHOTO, hasThumbnail: false }] })],
      }),
    );

    await screen.findByText('photo.png');

    expect(container.querySelector('img.bm-thumb__image')).toBeNull();
    expect(
      (files as unknown as { thumbnailUrl: ReturnType<typeof vi.fn> }).thumbnailUrl,
    ).not.toHaveBeenCalled();
  });

  it('LiveEdit_ThatTurnsHasThumbnailOn_ShowsThePicture', async () => {
    const files = fakeFiles(true);
    const { container } = renderWorkspace(
      fakeApi({
        files,
        messages: [message('m-1', { attachments: [{ ...PHOTO, hasThumbnail: false }] })],
      }),
    );
    await screen.findByText('photo.png');

    emit('MessageEdited', edited('m-1', { attachments: [PHOTO], text: 'hello' }));

    await waitFor(() => {
      expect(container.querySelector('img.bm-thumb__image')).not.toBeNull();
    });
  });
});
