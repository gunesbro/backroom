import 'fake-indexeddb/auto';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ConnectionStatus, RealtimeClient } from '@backroom/realtime';
import { AuthProvider } from '@/features/auth';
import { fakeAuthClient } from '@/testing/fakes';
import { ApiError } from '@/shared/http';
import type { Channel, Message, MessagingApi } from '../api';
import { conversationsKey, messagesKey, type ConversationPages, type MessagePages } from '../queries';
import { RealtimeContext } from '../realtime-context';
import { forgetSeqs, rememberSeq } from '../seq-memory';
import { useLiveUpdates } from '../use-live-updates';
import { closeCaches, openCache, readList, scopeOf, writeList, writeMeta } from './cache';
import type { DeltaPage } from './types';
import { useMessageSync } from './use-sync';

// The hook that ties the cache and the engine to the workspace, and the live updates' use of it.

const flags = vi.hoisted(() => ({ sync: true }));
vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get syncEnabled() {
        return flags.sync;
      },
    },
  };
});

const ORG = 'org-1';
const CELL = { id: 'cell-1', url: 'https://cell.example.test' };
const SCOPE = scopeOf(CELL.id, ORG);
const ACCOUNT = 'account-1';
const message = (seq: number): Message => ({
  id: `m${String(seq)}`,
  seq,
  versionSeq: seq,
  clientMessageId: '',
  authorAccountId: 'a',
  text: `text ${String(seq)}`,
  createdAt: '2026-12-01T10:00:00Z',
});
const channel = (id: string): Channel => ({ id, name: id, createdAt: '2026-12-01T10:00:00Z' });
const delta: DeltaPage = {
  epoch: 'e1',
  activity: [],
  conversations: [],
  next: null,
  cursor: 'c2',
  pending: false,
  degraded: false,
};

function fakeApi() {
  return {
    syncDelta: vi.fn(() => Promise.resolve(delta)),
    syncSnapshot: vi.fn(),
    listChanged: vi.fn(() => Promise.resolve({ messages: [], next: null, epoch: 'e1' })),
    listMessages: vi.fn(() => Promise.resolve({ messages: [], next: null, newest: true, epoch: 'e1' })),
  };
}

let queryClient: QueryClient;
const wrapper = ({ children }: { children: ReactNode }) => (
  <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
);

beforeEach(() => {
  queryClient = new QueryClient();
  flags.sync = true;
  forgetSeqs();
});

afterEach(async () => {
  await closeCaches();
  vi.restoreAllMocks();
});

async function prime() {
  const store = await openCache(ACCOUNT);
  await store.setCursors(SCOPE, { epoch: 'e1', feedCursor: 'c1' });
  await store.putPage(SCOPE, 'a', [message(1), message(2)]);
  await writeList(store, SCOPE, { conversations: [channel('a'), channel('b')], complete: true, epoch: 'e1' });
  await writeMeta(store, SCOPE, { a: { changeSeq: 2, lastMessageSeq: 2, synced: 2 } });
}

function render(
  api: ReturnType<typeof fakeApi>,
  props: { accountId?: string | undefined; selectedId?: string } = {},
) {
  return renderHook(
    () =>
      useMessageSync({
        api: api as unknown as MessagingApi,
        cell: CELL,
        orgId: ORG,
        accountId: 'accountId' in props ? props.accountId : ACCOUNT,
        selectedId: props.selectedId,
        onRemoved: vi.fn(),
      }),
    { wrapper },
  );
}

describe('useMessageSync', () => {
  it('Start_FlagOff_OpensNoDatabaseAndMakesNoSyncCall', async () => {
    flags.sync = false;
    const open = vi.spyOn(indexedDB, 'open');
    const api = fakeApi();

    const { result } = render(api, { selectedId: 'a' });
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(open).not.toHaveBeenCalled();
    expect(api.syncDelta).not.toHaveBeenCalled();
    expect(api.syncSnapshot).not.toHaveBeenCalled();
    expect(api.listChanged).not.toHaveBeenCalled();
    const action = vi.fn();
    result.current.defer(action);
    expect(action).toHaveBeenCalledOnce();
  });

  it('PurgeStored_BeforeTheCacheIsOpen_DeletesTheContentAndTheListEntry', async () => {
    await prime();
    const api = fakeApi();
    api.syncDelta.mockImplementation(() => new Promise(() => undefined));
    const { result } = render(api);

    result.current.purgeStored('a');

    const store = await openCache(ACCOUNT);
    await waitFor(async () => {
      expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
      expect((await readList(store, SCOPE))?.conversations.map(({ id }) => id)).toEqual(['b']);
    });
  });

  it('Start_ServerHasNoSync_StopsWritingTheCacheAndDeletesIt', async () => {
    await prime();
    const api = fakeApi();
    api.syncDelta.mockRejectedValue(new ApiError(404, 'messaging.sync_unavailable'));
    render(api, { selectedId: 'a' });
    const store = await openCache(ACCOUNT);
    await waitFor(async () => {
      expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
    });

    // The screen goes on showing messages; nothing of it is written back any more.
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [message(5)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(await store.getMessages(SCOPE, 'a')).toBeUndefined();
  });

  it('Start_NoAccountId_CachesNothing', async () => {
    const open = vi.spyOn(indexedDB, 'open');
    const api = fakeApi();

    render(api, { accountId: undefined, selectedId: 'a' });
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(open).not.toHaveBeenCalled();
    expect(api.syncDelta).not.toHaveBeenCalled();
  });

  it('Start_FlagOn_DrawsTheSidebarAndTheOpenConversationFromTheCacheBeforeTheSyncAnswers', async () => {
    await prime();
    const api = fakeApi();
    // The cell answers late, or not at all: the screen must not wait for it.
    api.syncDelta.mockImplementation(() => new Promise(() => undefined));

    render(api, { selectedId: 'a' });

    await waitFor(() => {
      expect(
        queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))?.pages[0]?.conversations,
      ).toHaveLength(2);
      expect(
        queryClient
          .getQueryData<MessagePages>(messagesKey(ORG, 'a'))
          ?.pages[0]?.messages.map(({ seq }) => seq),
      ).toEqual([2, 1]);
    });
    // The sync starts from the stored cursor.
    await waitFor(() => {
      expect(api.syncDelta).toHaveBeenCalledWith(ORG, 'c1', expect.anything());
    });
    // The drawn conversation is caught up with what changed, with the epoch.
    await waitFor(() => {
      expect(api.listChanged).toHaveBeenCalledWith(ORG, 'a', 2, 'e1', undefined);
    });
  });

  it('Start_ConversationMovedAtTheSync_CatchesTheOpenOneUpAtOnce', async () => {
    await prime();
    const api = fakeApi();
    api.syncDelta.mockResolvedValue({
      ...delta,
      conversations: [
        { conversationId: 'a', kind: 'public_channel', changeSeq: 9, lastMessageSeq: 2, archived: false },
      ],
    });
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [message(2), message(1)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });

    render(api, { selectedId: 'a' });

    await waitFor(() => {
      expect(api.listChanged).toHaveBeenCalled();
    });
  });

  it('Run_Triggered_SyncsAndHoldsLiveEventsUntilItIsOver', async () => {
    await prime();
    const api = fakeApi();
    const { result } = render(api);
    await waitFor(() => {
      expect(api.syncDelta).toHaveBeenCalledTimes(1);
    });
    await waitFor(() => {
      expect(result.current.run).not.toBe(undefined);
    });
    let release: ((value: typeof delta) => void) | undefined;
    api.syncDelta.mockImplementationOnce(
      () =>
        new Promise<typeof delta>((resolve) => {
          release = resolve;
        }),
    );
    const order: string[] = [];

    const running = result.current.run('reconnect');
    result.current.defer(() => order.push('live event'));
    expect(order).toEqual([]);
    await waitFor(() => {
      expect(release).toBeDefined();
    });
    release?.(delta);
    await running;

    expect(order).toEqual(['live event']);
  });
});

describe('useLiveUpdates', () => {
  function fakeRealtime() {
    const statusListeners: ((status: ConnectionStatus, reconnected: boolean) => void)[] = [];
    const client = {
      start: vi.fn(),
      stop: vi.fn(() => Promise.resolve()),
      subscribeOrganization: vi.fn(),
      unsubscribeOrganization: vi.fn(),
      subscribeConversation: vi.fn(),
      unsubscribeConversation: vi.fn(),
      watchPresence: vi.fn(),
      reportActivity: vi.fn(),
      typing: vi.fn(),
      on: vi.fn(() => () => undefined),
      onStatus: (listener: (status: ConnectionStatus, reconnected: boolean) => void) => {
        statusListeners.push(listener);
        return () => undefined;
      },
      status: () => 'connected' as ConnectionStatus,
    };
    return {
      client: client as unknown as RealtimeClient,
      reconnect: async () => {
        // The provider shows its children after the sign-in check.
        await waitFor(() => {
          expect(statusListeners.length).toBeGreaterThan(0);
        });
        act(() => {
          for (const listener of statusListeners) listener('connected', true);
        });
      },
    };
  }

  function renderLive(sync: {
    defer: (a: () => void) => void;
    run: () => Promise<void>;
    purgeStored: () => void;
  }) {
    const realtime = fakeRealtime();
    const api = fakeApi();
    const live = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={fakeAuthClient()}>
          <RealtimeContext.Provider value={() => realtime.client}>{children}</RealtimeContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    );
    renderHook(
      () =>
        useLiveUpdates({
          cell: CELL,
          api: api as unknown as MessagingApi,
          sync,
          orgId: ORG,
          channelIds: [],
          selectedId: 'a',
          ownAccountId: undefined,
        }),
      { wrapper: live },
    );
    return { realtime, api };
  }

  it('Reconnect_FlagOn_SyncsBeforeTheOpenChannelIsCaughtUp', async () => {
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [message(1)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    const order: string[] = [];
    let finish: (() => void) | undefined;
    const sync = {
      defer: (action: () => void) => {
        action();
      },
      run: vi.fn(
        () =>
          new Promise<void>((resolve) => {
            order.push('sync started');
            finish = () => {
              order.push('sync done');
              resolve();
            };
          }),
      ),
      purgeStored: vi.fn(),
    };
    const { realtime, api } = renderLive(sync);
    rememberSeq(ORG, 'a', 1);
    api.listMessages.mockImplementation(() => {
      order.push('catch-up');
      return Promise.resolve({ messages: [], next: null, newest: true, epoch: 'e1' });
    });

    // The open channel's catch-up when it was selected is not what is under test.
    await waitFor(() => {
      expect(order).toContain('catch-up');
    });
    order.length = 0;

    await realtime.reconnect();

    expect(sync.run).toHaveBeenCalledWith('reconnect');
    expect(order).toEqual(['sync started']);
    finish?.();
    await waitFor(() => {
      expect(order).toContain('catch-up');
    });
    expect(order.indexOf('sync done')).toBeLessThan(order.indexOf('catch-up'));
  });

  it('Reconnect_FlagOff_CatchesUpWithoutWaitingForASync', async () => {
    flags.sync = false;
    queryClient.setQueryData<MessagePages>(messagesKey(ORG, 'a'), {
      pages: [{ messages: [message(1)], next: null, epoch: 'e1' }],
      pageParams: [undefined],
    });
    const sync = {
      defer: (a: () => void) => {
        a();
      },
      run: vi.fn(() => Promise.resolve()),
      purgeStored: vi.fn(),
    };
    const { realtime, api } = renderLive(sync);
    rememberSeq(ORG, 'a', 1);

    await realtime.reconnect();

    // No sync: the channel is caught up at once, as before the cache existed.
    await waitFor(() => {
      expect(api.listMessages).toHaveBeenCalledWith(ORG, 'a', { after: 1, epoch: 'e1' }, expect.anything());
    });
    expect(sync.run).not.toHaveBeenCalled();
  });
});
