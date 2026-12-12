import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient, noSyncApi } from '@/testing/fakes';
import { MessagingApiContext, type Channel, type Message, type MessagingApi } from '../api';
import { preloadWorkspaceModules } from '../preload-for-tests';
import { RealtimeContext } from '../realtime-context';
import { forgetSeqs } from '../seq-memory';
import { Workspace } from '../workspace';
import type { Attachment, FilesApi } from './types';

function required<T>(value: T | null | undefined): T {
  if (value === null || value === undefined) throw new Error('Expected a value.');
  return value;
}

/** A failure is shown in the row and told again in the polite status, so its text is found more than once. */
const findFirstText = async (text: string | RegExp) => required((await screen.findAllByText(text))[0]);

const flags = vi.hoisted(() => ({ attachments: true }));
const saved = vi.hoisted(() => ({ calls: [] as { name: string; url: string }[] }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      dmsEnabled: true,
      threadsEnabled: true,
      richTextEnabled: false,
      get attachmentsEnabled() {
        return flags.attachments;
      },
    },
  };
});

// The browser's download manager is not part of the page: the URL handed to it is what counts.
vi.mock('./save-file', () => ({
  startDownload: (url: string, name: string) => {
    saved.calls.push({ name, url });
  },
}));

const OWN_ID = '00000000-0000-4000-8000-000000000001';
const OTHER_ID = '00000000-0000-4000-8000-000000000002';
const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };

const REPORT: Attachment = {
  fileId: 'f-report',
  name: 'tasarim-v2.pdf',
  size: Math.round(2.4 * 1024 * 1024),
  kind: 'document',
  hasThumbnail: false,
};
const PHOTO: Attachment = {
  fileId: 'f-photo',
  name: 'photo.png',
  size: 20_000,
  kind: 'image',
  hasThumbnail: false,
};

const withFiles = (
  id: string,
  author: string,
  files: Attachment[],
  text = 'New version is ready.',
): Message => ({
  id,
  seq: id === 'm-own' ? 3 : 2,
  versionSeq: 5,
  clientMessageId: `client-${id}`,
  authorAccountId: author,
  text,
  createdAt: '2026-11-22T10:00:00Z',
  attachments: files,
});

function fakeFiles() {
  return {
    start: vi.fn((_org: string, input: { name: string }) =>
      Promise.resolve({
        fileId: `up-${input.name}`,
        uploadUrl: 'https://store.example.test/b/k?sig=1',
        method: 'PUT',
        headers: {},
        expiresAt: '2026-12-11T10:15:00Z',
      }),
    ),
    put: vi.fn(() => Promise.resolve()),
    complete: vi.fn((_org: string, fileId: string) =>
      Promise.resolve({ id: fileId, status: 'ready' as const, kind: 'document', size: 5, name: 'x' }),
    ),
    downloadUrl: vi.fn(() =>
      Promise.resolve({ url: 'https://store.example.test/b/k?sig=1', expiresAt: '2026-12-11T10:01:00Z' }),
    ),
    remove: vi.fn(() => Promise.resolve()),
  } satisfies FilesApi;
}

function fakeApi(files: FilesApi | undefined, initial: Message[] = [], replies: Message[] = []) {
  return {
    ...(files ? { files } : {}),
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
    listConversationMembers: () => Promise.resolve({ members: [], next: null }),
    listMyPermissions: () => Promise.resolve([]),
    listMessages: vi.fn((_org: string, conversationId: string) =>
      Promise.resolve({ messages: conversationId === 't-1' ? replies : initial, next: null }),
    ),
    listFollowedThreads: vi.fn(() => Promise.resolve({ threads: [], next: null })),
    putReadState: vi.fn(),
    getSeen: vi.fn(() => Promise.resolve({})),
    listPins: vi.fn(() => Promise.resolve({ messages: [], next: null })),
    sendMessage: vi.fn((_org: string, _id: string, input: { clientMessageId: string; text: string }) =>
      Promise.resolve({
        id: 'm-sent',
        seq: 9,
        versionSeq: 9,
        clientMessageId: input.clientMessageId,
        authorAccountId: OWN_ID,
        text: input.text,
        createdAt: '2026-11-22T11:00:00Z',
        attachments: [{ ...REPORT, fileId: 'up-notes.txt', name: 'notes.txt' }],
      } satisfies Message),
    ),
    reply: vi.fn(
      (_org: string, _id: string, _root: string, input: { clientMessageId: string; text: string }) =>
        Promise.resolve({
          threadId: 't-1',
          created: true,
          message: {
            id: 'r-new',
            seq: 2,
            versionSeq: 2,
            clientMessageId: input.clientMessageId,
            authorAccountId: OWN_ID,
            text: input.text,
            createdAt: '2026-11-22T11:00:00Z',
            attachments: [{ ...REPORT, fileId: 'up-notes.txt', name: 'notes.txt' }],
          } satisfies Message,
        }),
    ),
    followThread: vi.fn(() => Promise.resolve()),
    unfollowThread: vi.fn(() => Promise.resolve()),
    ...noSyncApi,
    listMembers: () =>
      Promise.resolve({
        members: [
          { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
          { accountId: OTHER_ID, displayName: 'Veli Yilmaz', email: 'veli@example.test' },
        ],
        next: null,
      }),
  } as unknown as MessagingApi & { sendMessage: ReturnType<typeof vi.fn>; reply: ReturnType<typeof vi.fn> };
}

const listeners = new Map<string, ((payload: never) => void)[]>();
const emit = (event: string, payload: unknown) => {
  act(() => {
    for (const listener of listeners.get(event) ?? []) listener(payload as never);
  });
};

function renderWorkspace(api: MessagingApi, locale: 'en' | 'tr' = 'en') {
  return renderWorkspaceWithClient(api, locale);
}

function renderWorkspaceWithClient(api: MessagingApi, locale: 'en' | 'tr' = 'en') {
  forgetSeqs();
  listeners.clear();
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
    onStatus: () => () => undefined,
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
        return this.getAttribute('role') === 'feed' ? 400 : 0;
      },
    },
  });
});

beforeEach(() => {
  flags.attachments = true;
  saved.calls.length = 0;
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

describe('Attachments in the workspace', () => {
  it('Message_WithFiles_ShowsNameSizeAndKindWithoutAnyImage', async () => {
    const { container } = renderWorkspace(
      fakeApi(fakeFiles(), [withFiles('m-1', OTHER_ID, [REPORT, PHOTO])]),
    );

    const list = await screen.findByRole('list', { name: 'Files' });
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(within(required(items[0])).getByText('tasarim-v2.pdf')).toBeInTheDocument();
    expect(within(required(items[0])).getByText(/2\.4 MB/)).toBeInTheDocument();
    expect(within(required(items[0])).getByText('PDF')).toBeInTheDocument();
    expect(within(required(items[1])).getByText(/19\.5 KB|20 KB/)).toBeInTheDocument();
    // Originals are never drawn inline, and there are no thumbnails before step 25.
    expect(container.querySelector('img[src*="f-photo"]')).toBeNull();
    expect(screen.getByText('New version is ready.')).toBeInTheDocument();
  });

  it('Message_WithFilesInTurkish_UsesTheDesignTextsAndTheDecimalComma', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-1', OTHER_ID, [REPORT])]), 'tr');

    const item = within(await screen.findByRole('list', { name: 'Dosyalar' })).getByRole('listitem');
    expect(within(item).getByText(/2,4 MB/)).toBeInTheDocument();
    expect(within(item).getByRole('button', { name: 'tasarim-v2.pdf dosyasını indir' })).toHaveTextContent(
      'İndir',
    );
  });

  it('Message_WithOnlyFiles_ShowsNoEmptyText', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-1', OTHER_ID, [REPORT], '')]));

    await screen.findByRole('list', { name: 'Files' });
    expect(document.querySelector('.bm-message__body .bm-text')).toBeNull();
  });

  it('Download_ThroughTheApi_HandsTheSignedUrlToTheBrowserUnderTheFileName', async () => {
    const files = fakeFiles();
    renderWorkspace(fakeApi(files, [withFiles('m-1', OTHER_ID, [REPORT])]));

    fireEvent.click(await screen.findByRole('button', { name: 'Download tasarim-v2.pdf' }));

    await waitFor(() => {
      expect(saved.calls).toEqual([{ name: 'tasarim-v2.pdf', url: 'https://store.example.test/b/k?sig=1' }]);
    });
    expect(files.downloadUrl).toHaveBeenCalledWith('org-1', 'f-report');
  });

  it.each([
    [new ApiError(404, 'files.not_found'), 'This file is no longer available.'],
    [new ApiError(409, 'client.download_failed'), 'This file is still being checked.'],
    [new ApiError(500, 'server.error'), 'The file could not be downloaded.'],
  ])('Download_WhenTheApiAnswers%s_SaysSoWithoutSaving', async (error, text) => {
    const files = fakeFiles();
    files.downloadUrl.mockRejectedValue(error);
    renderWorkspace(fakeApi(files, [withFiles('m-1', OTHER_ID, [REPORT])]));

    fireEvent.click(await screen.findByRole('button', { name: 'Download tasarim-v2.pdf' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(text);
    expect(saved.calls).toEqual([]);
  });

  it('Delete_OfOwnFile_AsksThenRemovesItThroughTheApi', async () => {
    const files = fakeFiles();
    renderWorkspace(fakeApi(files, [withFiles('m-own', OWN_ID, [REPORT, PHOTO])]));

    fireEvent.click(await screen.findByRole('button', { name: 'Delete tasarim-v2.pdf' }));
    const ask = screen.getByRole('group', { name: 'Delete tasarim-v2.pdf for everyone?' });
    expect(files.remove).not.toHaveBeenCalled();
    fireEvent.click(within(ask).getByRole('button', { name: 'Delete' }));

    await waitFor(() => {
      expect(screen.queryByText('tasarim-v2.pdf')).not.toBeInTheDocument();
    });
    expect(files.remove).toHaveBeenCalledWith('org-1', 'f-report');
    expect(screen.getByText('photo.png')).toBeInTheDocument();
  });

  it('Delete_FocusGoesToTheQuestionThenBackToTheButtonOnCancel', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-own', OWN_ID, [REPORT, PHOTO])]));

    const open = await screen.findByRole('button', { name: 'Delete tasarim-v2.pdf' });
    open.focus();
    fireEvent.click(open);
    const ask = screen.getByRole('group', { name: 'Delete tasarim-v2.pdf for everyone?' });
    expect(within(ask).getByRole('button', { name: 'Delete' })).toHaveFocus();
    // One name for the group: its text, not a second label that says the same.
    expect(ask).not.toHaveAttribute('aria-label');

    fireEvent.click(within(ask).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Delete tasarim-v2.pdf' })).toHaveFocus();
    });
  });

  it('Delete_OfAFile_MovesTheFocusToTheNextFileAndPatchesTheCachedMessage', async () => {
    const { queryClient } = renderWorkspaceWithClient(
      fakeApi(fakeFiles(), [withFiles('m-own', OWN_ID, [REPORT, PHOTO])]),
    );

    fireEvent.click(await screen.findByRole('button', { name: 'Delete tasarim-v2.pdf' }));
    fireEvent.click(within(screen.getByRole('group')).getByRole('button', { name: 'Delete' }));

    await waitFor(() => {
      expect(screen.queryByText('tasarim-v2.pdf')).not.toBeInTheDocument();
    });
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Download photo.png' })).toHaveFocus();
    });
    const cached = queryClient.getQueryData<{ pages: { messages: Message[] }[] }>([
      'orgs',
      'org-1',
      'conversations',
      'c-general',
      'messages',
    ]);
    expect(cached?.pages[0]?.messages[0]?.attachments?.map((file) => file.fileId)).toEqual(['f-photo']);
  });

  it('Delete_OfTheLastFile_MovesTheFocusToTheMessage', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-own', OWN_ID, [REPORT])]));

    fireEvent.click(await screen.findByRole('button', { name: 'Delete tasarim-v2.pdf' }));
    fireEvent.click(within(screen.getByRole('group')).getByRole('button', { name: 'Delete' }));

    await waitFor(() => {
      expect(screen.queryByRole('list', { name: 'Files' })).not.toBeInTheDocument();
    });
    expect(screen.getByText('New version is ready.').closest('[role="article"]')).toHaveFocus();
  });

  it('Discard_OfAMessageWhoseAnswerWasLost_DeletesNothing', async () => {
    // The server may have stored the message and attached the files: a delete could remove files of a delivered message.
    const files = fakeFiles();
    const api = fakeApi(files, []);
    api.sendMessage.mockRejectedValue(new ApiError(503, 'server.unavailable'));
    const { container } = renderWorkspace(api);
    await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.change(required(container.querySelector<HTMLInputElement>('input[type="file"]')), {
      target: { files: [new File(['hello'], 'notes.txt', { type: 'text/plain' })] },
    });
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Discard' }));

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull();
    });
    expect(files.remove).not.toHaveBeenCalled();
  });

  it('Unmount_AfterTheMessageWasSent_DeletesNothing', async () => {
    const files = fakeFiles();
    const api = fakeApi(files, []);
    const { container, unmount } = renderWorkspace(api);
    await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.change(required(container.querySelector<HTMLInputElement>('input[type="file"]')), {
      target: { files: [new File(['hello'], 'notes.txt', { type: 'text/plain' })] },
    });
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    await waitFor(() => {
      expect(api.sendMessage).toHaveBeenCalled();
    });
    unmount();

    expect(files.remove).not.toHaveBeenCalled();
  });

  it('Delete_OfTheLastFileOfTheThreadRoot_MovesTheFocusToTheRoot', async () => {
    const root: Message = {
      ...withFiles('m-root', OWN_ID, [REPORT], 'Root with a file'),
      kind: 'text',
      thread: { threadId: 't-1', replyCount: 1, lastReplyAt: '2026-11-22T10:20:00Z' },
    };
    renderWorkspace(fakeApi(fakeFiles(), [root], [{ ...withFiles('r-1', OTHER_ID, [], 'a reply'), seq: 1 }]));

    fireEvent.click(await screen.findByRole('button', { name: /1 reply/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    fireEvent.click(await within(panel).findByRole('button', { name: 'Delete tasarim-v2.pdf' }));
    fireEvent.click(within(within(panel).getByRole('group')).getByRole('button', { name: 'Delete' }));

    await waitFor(() => {
      expect(within(panel).queryByRole('list', { name: 'Files' })).not.toBeInTheDocument();
    });
    expect(within(panel).getByText('Root with a file').closest('[role="article"]')).toHaveFocus();
  });

  it('Delete_WhenAskedAndCancelled_CallsNothing', async () => {
    const files = fakeFiles();
    renderWorkspace(fakeApi(files, [withFiles('m-own', OWN_ID, [REPORT])]));

    fireEvent.click(await screen.findByRole('button', { name: 'Delete tasarim-v2.pdf' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

    expect(files.remove).not.toHaveBeenCalled();
    expect(screen.getByText('tasarim-v2.pdf')).toBeInTheDocument();
  });

  it('Delete_WhenTheApiFails_KeepsTheFileAndShowsTheError', async () => {
    const files = fakeFiles();
    files.remove.mockRejectedValue(new ApiError(500, 'server.error'));
    renderWorkspace(fakeApi(files, [withFiles('m-own', OWN_ID, [REPORT])]));

    fireEvent.click(await screen.findByRole('button', { name: 'Delete tasarim-v2.pdf' }));
    fireEvent.click(within(screen.getByRole('group')).getByRole('button', { name: 'Delete' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('The file could not be deleted.');
    expect(screen.getByText('tasarim-v2.pdf')).toBeInTheDocument();
  });

  it('Delete_OfSomeoneElsesFile_IsNotOffered', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-1', OTHER_ID, [REPORT])]));

    await screen.findByRole('button', { name: 'Download tasarim-v2.pdf' });
    expect(screen.queryByRole('button', { name: /^Delete / })).toBeNull();
  });

  it('LiveEvent_MessageEditedWithANewList_ReplacesTheFilesAndAnEmptyListRemovesThem', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-1', OTHER_ID, [REPORT, PHOTO])]));
    await screen.findByText('photo.png');

    emit('MessageEdited', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-1',
      versionSeq: 6,
      changeSeq: 7,
      epoch: 'e1',
      blocks: [],
      text: 'New version is ready.',
      editedAt: '2026-11-22T10:05:00Z',
      attachments: [PHOTO],
    });
    await waitFor(() => {
      expect(screen.queryByText('tasarim-v2.pdf')).not.toBeInTheDocument();
    });
    expect(screen.getByText('photo.png')).toBeInTheDocument();

    emit('MessageEdited', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-1',
      versionSeq: 7,
      changeSeq: 8,
      epoch: 'e1',
      blocks: [],
      text: 'New version is ready.',
      editedAt: '2026-11-22T10:05:00Z',
      attachments: [],
    });
    await waitFor(() => {
      expect(screen.queryByText('photo.png')).not.toBeInTheDocument();
    });
    expect(screen.queryByRole('list', { name: 'Files' })).toBeNull();
  });

  it('LiveEvent_MessageEditedWithoutAttachments_LeavesTheFilesAsTheyAre', async () => {
    renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-1', OTHER_ID, [REPORT])]));
    await screen.findByText('tasarim-v2.pdf');

    emit('MessageEdited', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-1',
      versionSeq: 6,
      changeSeq: 7,
      epoch: 'e1',
      blocks: [],
      text: 'Edited text.',
      editedAt: '2026-11-22T10:05:00Z',
    });

    expect(await screen.findByText('Edited text.')).toBeInTheDocument();
    expect(screen.getByText('tasarim-v2.pdf')).toBeInTheDocument();
  });

  it('LiveEvent_MessagePostedWithFiles_ShowsThem', async () => {
    renderWorkspace(fakeApi(fakeFiles(), []));
    await screen.findByRole('textbox', { name: 'Message #general' });

    emit('MessagePosted.v2', {
      orgId: 'org-1',
      conversationId: 'c-general',
      changeSeq: 4,
      epoch: 'e1',
      message: withFiles('m-live', OTHER_ID, [PHOTO], 'look'),
    });

    expect(await screen.findByText('photo.png')).toBeInTheDocument();
  });

  it('ForwardedCopy_ShowsTheOriginalsFilesFromEitherShape', async () => {
    const copy = (id: string, extra: Partial<Message>): Message => ({
      id,
      seq: 2,
      versionSeq: 5,
      clientMessageId: `client-${id}`,
      authorAccountId: OWN_ID,
      text: '',
      createdAt: '2026-11-22T10:00:00Z',
      forward: {
        source: { kind: 'public_channel', name: 'announcements' },
        deleted: false,
        text: 'Original',
        authorAccountId: OTHER_ID,
        createdAt: '2026-11-22T09:00:00Z',
      },
      ...extra,
    });
    renderWorkspace(fakeApi(fakeFiles(), [copy('m-copy', { attachments: [REPORT] })]));
    await screen.findByText('tasarim-v2.pdf');
    // The forwarder cannot delete the original's file.
    expect(screen.queryByRole('button', { name: /^Delete / })).toBeNull();

    emit('MessageEdited', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-copy',
      versionSeq: 6,
      changeSeq: 7,
      epoch: 'e1',
      blocks: [],
      text: '',
      editedAt: '2026-11-22T10:05:00Z',
      forward: {
        source: { kind: 'public_channel', name: 'announcements' },
        deleted: false,
        text: 'Original',
        attachments: [PHOTO],
      },
    });
    await screen.findByText('photo.png');
    expect(screen.queryByText('tasarim-v2.pdf')).not.toBeInTheDocument();

    // The original was deleted: the copy has no files.
    emit('MessageEdited', {
      orgId: 'org-1',
      conversationId: 'c-general',
      messageId: 'm-copy',
      versionSeq: 7,
      changeSeq: 8,
      epoch: 'e1',
      blocks: [],
      text: '',
      editedAt: '2026-11-22T10:06:00Z',
      forward: { source: { kind: 'public_channel', name: 'announcements' }, deleted: true },
    });
    await waitFor(() => {
      expect(screen.queryByText('photo.png')).not.toBeInTheDocument();
    });
  });

  it('ForwardedCopy_OfAHiddenOriginal_ShowsNoFilesEvenIfTheServerSentSome', async () => {
    const hidden: Message = {
      id: 'm-hidden',
      seq: 2,
      versionSeq: 5,
      clientMessageId: 'client-hidden',
      authorAccountId: OWN_ID,
      text: '',
      createdAt: '2026-11-22T10:00:00Z',
      forward: { source: { kind: 'public_channel', name: 'announcements' }, deleted: false, hidden: true },
      attachments: [REPORT],
    };
    renderWorkspace(fakeApi(fakeFiles(), [hidden]));
    await screen.findByRole('textbox', { name: 'Message #general' });
    await waitFor(() => {
      expect(screen.getByRole('feed')).toBeInTheDocument();
    });

    expect(screen.queryByText('tasarim-v2.pdf')).toBeNull();
  });

  it('FlagOff_NoFilesAreDrawnNoAttachButtonAndNoFileCall', async () => {
    flags.attachments = false;
    const files = fakeFiles();
    renderWorkspace(fakeApi(files, [withFiles('m-own', OWN_ID, [REPORT])]));

    expect(await screen.findByText('New version is ready.')).toBeInTheDocument();
    expect(screen.queryByText('tasarim-v2.pdf')).toBeNull();
    expect(screen.getByRole('button', { name: 'Attach file' })).toHaveAttribute('aria-disabled', 'true');
    expect(files.downloadUrl).not.toHaveBeenCalled();
    expect(files.start).not.toHaveBeenCalled();
  });

  it('Send_WithAnUploadedFile_NamesItsIdInTheRequestAndShowsTheSentFiles', async () => {
    const files = fakeFiles();
    const api = fakeApi(files, []);
    const { container } = renderWorkspace(api);
    await screen.findByRole('textbox', { name: 'Message #general' });

    const input = required(container.querySelector<HTMLInputElement>('input[type="file"]'));
    fireEvent.change(input, {
      target: { files: [new File(['hello'], 'notes.txt', { type: 'text/plain' })] },
    });
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));

    await waitFor(() => {
      expect(api.sendMessage).toHaveBeenCalledTimes(1);
    });
    expect(api.sendMessage.mock.calls[0]?.[1]).toBe('c-general');
    expect(api.sendMessage.mock.calls[0]?.[2]).toMatchObject({ text: '', attachments: ['up-notes.txt'] });
    expect(files.start).toHaveBeenCalledWith('org-1', {
      conversationId: 'c-general',
      name: 'notes.txt',
      size: 5,
      contentType: 'text/plain',
    });
    expect(await screen.findByRole('list', { name: 'Files' })).toBeInTheDocument();
  });

  it('Send_WhenTheServerRefusesTheFiles_ExplainsAndKeepsRetryOut', async () => {
    const api = fakeApi(fakeFiles(), []);
    api.sendMessage.mockRejectedValue(
      new ApiError(400, 'messaging.attachment_invalid', undefined, 'attachments.files'),
    );
    const { container } = renderWorkspace(api);
    await screen.findByRole('textbox', { name: 'Message #general' });
    fireEvent.change(required(container.querySelector<HTMLInputElement>('input[type="file"]')), {
      target: { files: [new File(['hello'], 'notes.txt', { type: 'text/plain' })] },
    });
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));

    expect(await screen.findByText(/One or more files can no longer be attached/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Try again' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Discard' })).toBeInTheDocument();
  });

  it('Thread_ShowsTheRootsFilesAndASentReplyCarriesItsOwnUpload', async () => {
    const files = fakeFiles();
    const root: Message = {
      ...withFiles('m-root', OTHER_ID, [REPORT], 'Root with a file'),
      kind: 'text',
      thread: { threadId: 't-1', replyCount: 1, lastReplyAt: '2026-11-22T10:20:00Z' },
    };
    const api = fakeApi(files, [root], [{ ...withFiles('r-1', OTHER_ID, [PHOTO], 'a reply'), seq: 1 }]);
    renderWorkspace(api);

    fireEvent.click(await screen.findByRole('button', { name: /1 reply/ }));
    const panel = await screen.findByRole('complementary', { name: 'Thread' });
    // The root and the reply show their files (the same card in both places).
    await waitFor(() => {
      expect(within(panel).getAllByRole('list', { name: 'Files' })).toHaveLength(2);
    });

    // The reply's upload goes to the parent conversation.
    const input = required(panel.querySelector<HTMLInputElement>('input[type="file"]'));
    fireEvent.change(input, {
      target: { files: [new File(['hello'], 'notes.txt', { type: 'text/plain' })] },
    });
    await within(panel).findByText(/Ready/);
    fireEvent.click(within(panel).getByRole('button', { name: 'Send' }));

    await waitFor(() => {
      expect(api.reply).toHaveBeenCalledTimes(1);
    });
    expect(files.start.mock.calls[0]?.[1]).toMatchObject({ conversationId: 'c-general', name: 'notes.txt' });
    expect(api.reply.mock.calls[0]?.[3]).toMatchObject({ attachments: ['up-notes.txt'] });
  });

  it('Files_Accessibility_HasNoViolations', async () => {
    const { container } = renderWorkspace(fakeApi(fakeFiles(), [withFiles('m-own', OWN_ID, [REPORT])]));
    await screen.findByRole('list', { name: 'Files' });

    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);
  });
});

describe('Live scan outcomes in the workspace', () => {
  it.each([
    ['FileReady', { status: 'ready', kind: 'document' }, /Ready/],
    ['FileRejected', { reason: 'malware' }, /blocked by the security check/],
  ])('LiveEvent_%s_EndsTheWaitOfTheUpload', async (event, extra, text) => {
    const files = fakeFiles();
    files.complete.mockResolvedValue({
      id: 'up-notes.txt',
      status: 'scanning',
      kind: 'document',
      size: 5,
      name: 'x',
    } as never);
    const { container } = renderWorkspace(fakeApi(files, []));
    await screen.findByRole('textbox', { name: 'Message #general' });

    fireEvent.change(required(container.querySelector<HTMLInputElement>('input[type="file"]')), {
      target: { files: [new File(['hello'], 'notes.txt', { type: 'text/plain' })] },
    });
    await screen.findByText(/Checking…/);
    // An event of another organization or another file changes nothing.
    emit(event, { orgId: 'org-2', fileId: 'up-notes.txt', ...extra });
    emit(event, { orgId: 'org-1', fileId: 'someone-else', ...extra });
    expect(screen.getByText(/Checking…/)).toBeInTheDocument();
    emit(event, { orgId: 'org-1', fileId: 'up-notes.txt', ...extra });

    expect(await findFirstText(text)).toBeInTheDocument();
  });
});
