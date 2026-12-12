import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Block } from './rich-text/blocks';
import { allowsLoopbackHttpCells, CellAddressError, cellOrigin, createMessagingApi } from './api';

afterEach(() => {
  vi.restoreAllMocks();
});

describe('allowsLoopbackHttpCells', () => {
  it.each<[string, { DEV: boolean; MODE: string }, boolean]>([
    ['the development server', { DEV: true, MODE: 'development' }, true],
    ['the desktop local check', { DEV: false, MODE: 'desktop-local' }, true],
    ['a production build', { DEV: false, MODE: 'production' }, false],
    ['a build in another mode', { DEV: false, MODE: 'staging' }, false],
  ])('LoopbackHttpCells_In %s_AllowedIs%s', (_name, env, expected) => {
    expect(allowsLoopbackHttpCells(env)).toBe(expected);
  });
});

describe('cellOrigin', () => {
  it.each([
    ['https://cell.example.test', 'https://cell.example.test'],
    ['https://cell.example.test:8443/some/path?x=1#y', 'https://cell.example.test:8443'],
  ])('Origin_OfAnHttpsAddress_%s_IsItsOriginOnly', (url, expected) => {
    expect(cellOrigin(url, false)).toBe(expected);
  });

  it.each(['http://localhost:5100', 'http://127.0.0.1:5100', 'http://[::1]:5100'])(
    'Origin_OfLoopbackHttp_%s_IsAllowedOnlyInDevelopment',
    (url) => {
      expect(cellOrigin(url, true)).toBe(url);
      expect(cellOrigin(url, false)).toBeUndefined();
    },
  );

  it.each([
    'http://cell.example.test',
    'http://localhost.example.test',
    'javascript:alert(1)',
    'ftp://cell.example.test',
    'https://user:pass@cell.example.test',
    '//cell.example.test',
    'not a url',
    '',
  ])('Origin_OfAnythingElse_%s_IsRefused', (url) => {
    expect(cellOrigin(url, true)).toBeUndefined();
  });
});

describe('createMessagingApi', () => {
  it('Request_ToARefusedAddress_NeverAsksForATokenOrCallsTheNetwork', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch');
    const cellToken = vi.fn(() => Promise.resolve('cell-token'));
    const api = createMessagingApi('http://cell.example.test', cellToken, { allowLoopbackHttp: false });

    await expect(api.listConversations('org', undefined)).rejects.toBeInstanceOf(CellAddressError);
    expect(cellToken).not.toHaveBeenCalled();
    expect(fetchSpy).not.toHaveBeenCalled();
  });

  it('Request_WithoutTheOption_FollowsTheBuildsLoopbackRule', async () => {
    // Tests run as a development build, where the shared rule allows loopback http.
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValue(Response.json({ items: [], next: null }));
    const api = createMessagingApi('http://localhost:5200', () => Promise.resolve('cell-token'));

    await api.listConversations('org', undefined);

    expect(fetchSpy.mock.calls[0]?.[0]).toBe('http://localhost:5200/api/v1/orgs/org/conversations?limit=50');
  });

  it('Request_ToAnAllowedAddress_UsesOnlyItsOrigin', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValue(Response.json({ items: [], next: null }));
    const api = createMessagingApi('https://cell.example.test/ignored?x=1', () =>
      Promise.resolve('cell-token'),
    );

    await api.listConversations('org', undefined);

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(
      'https://cell.example.test/api/v1/orgs/org/conversations?limit=50',
    );
  });
});

const message = (seq: number) => ({
  id: `m${String(seq)}`,
  seq,
  clientMessageId: `c${String(seq)}`,
  authorAccountId: 'a',
  text: String(seq),
  createdAt: '2026-11-22T10:00:00Z',
});

function answer(body: unknown) {
  return vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(JSON.stringify(body)));
}

describe('createMessagingApi listMessages', () => {
  const api = createMessagingApi('https://cell.example.test', () => Promise.resolve('t'));

  it('ListMessages_WithAfter_ReturnsNewestFirstWithTheCursorOfThePageBelow', async () => {
    const fetchSpy = answer({ items: [message(11), message(12), message(13)], next: 13 });

    const page = await api.listMessages('o', 'c', { after: 10 });

    expect(page.messages.map(({ seq }) => seq)).toEqual([13, 12, 11]);
    expect(page.next).toBe(11);
    expect(fetchSpy.mock.calls[0]?.[0] as string).toBe(
      'https://cell.example.test/api/v1/orgs/o/conversations/c/messages?limit=50&after=10',
    );
  });

  it('ListMessages_WithAfterAndNothingNewer_HasNoCursor', async () => {
    answer({ items: [], next: null });

    const page = await api.listMessages('o', 'c', { after: 99 });

    expect(page).toEqual({ messages: [], next: null, newest: true });
  });

  it('ListMessages_WithAfterAndMoreNewer_IsNotTheNewest', async () => {
    answer({ items: [message(11)], next: 11 });

    const page = await api.listMessages('o', 'c', { after: 10 });

    expect(page.newest).toBe(false);
  });

  it('ListMessages_Around_AsksWithoutAnEpochAndReadsTheCursorsAndTheEpoch', async () => {
    const fetchSpy = answer({
      items: [message(13), message(12), message(11)],
      before: 11,
      after: 13,
      anchor: { id: 'm12', seq: 12 },
      epoch: 'e7',
    });

    const page = await api.listMessages('o', 'c', { around: 'm12' });

    expect(fetchSpy.mock.calls[0]?.[0] as string).toBe(
      'https://cell.example.test/api/v1/orgs/o/conversations/c/messages?limit=50&around=m12',
    );
    expect(page).toEqual({
      messages: [message(13), message(12), message(11)],
      next: 11,
      epoch: 'e7',
      newest: false,
    });
  });

  it('ListMessages_AroundWithNothingNewer_IsTheNewest', async () => {
    answer({
      items: [message(2), message(1)],
      before: null,
      after: null,
      anchor: { id: 'm1', seq: 1 },
      epoch: 'e7',
    });

    const page = await api.listMessages('o', 'c', { around: 'm1' });

    expect(page.newest).toBe(true);
    expect(page.next).toBeNull();
  });

  it('ListMessages_WithACursorOfAnEpoch_SendsItAndKeepsItOnThePage', async () => {
    const fetchSpy = answer({ items: [message(9)], next: null });

    const page = await api.listMessages('o', 'c', { before: 10, epoch: 'e7' });

    expect(fetchSpy.mock.calls[0]?.[0] as string).toBe(
      'https://cell.example.test/api/v1/orgs/o/conversations/c/messages?limit=50&before=10&epoch=e7',
    );
    expect(page.epoch).toBe('e7');
  });

  it('ListMessages_NewestPage_KeepsTheEpochOfTheAnswerSoTheNextCursorCarriesIt', async () => {
    answer({ items: [message(9)], next: 9, epoch: 'e9' });

    const page = await api.listMessages('o', 'c', undefined);

    expect(page.epoch).toBe('e9');
  });

  it('ListMessages_WithAfterAndAnEpoch_SendsItAndKeepsTheAnswersOne', async () => {
    const fetchSpy = answer({ items: [message(11)], next: null, epoch: 'e9' });

    const page = await api.listMessages('o', 'c', { after: 10, epoch: 'e9' });

    expect(fetchSpy.mock.calls[0]?.[0] as string).toContain('after=10&epoch=e9');
    expect(page.epoch).toBe('e9');
  });

  it('ListChanged_AsksWithTheEpochAndReadsTheNextChangedAfter', async () => {
    const fetchSpy = answer({ items: [message(5)], next: 7, epoch: 'e9' });

    const page = await api.listChanged('o', 'c', 4, 'e9');

    expect(fetchSpy.mock.calls[0]?.[0] as string).toBe(
      'https://cell.example.test/api/v1/orgs/o/conversations/c/messages?limit=50&changed_after=4&epoch=e9',
    );
    expect(page).toMatchObject({ next: 7, epoch: 'e9' });
    expect(page.messages.map(({ seq }) => seq)).toEqual([5]);
  });

  it('Sync_DeltaAndSnapshot_AskForTheCursorAndThePageToken', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() => Promise.resolve(new Response(JSON.stringify({ epoch: 'e1' }))));

    await api.syncDelta('o', 'cur');
    await api.syncDelta('o', undefined);
    await api.syncSnapshot('o', 'tok');

    expect(fetchSpy.mock.calls.map((call) => call[0] as string)).toEqual([
      'https://cell.example.test/api/v1/orgs/o/sync?limit=500&since=cur',
      'https://cell.example.test/api/v1/orgs/o/sync?limit=500',
      'https://cell.example.test/api/v1/orgs/o/sync/snapshot?limit=500&after=tok',
    ]);
  });

  it('ListMessages_Around_EncodesTheMessageId', async () => {
    const fetchSpy = answer({
      items: [],
      before: null,
      after: null,
      anchor: { id: 'x', seq: 1 },
      epoch: 'e',
    });

    await api.listMessages('o', 'c', { around: 'a&b=c' });

    expect(new URL(fetchSpy.mock.calls[0]?.[0] as string).searchParams.get('around')).toBe('a&b=c');
  });
});

describe('createMessagingApi conversation routes', () => {
  const api = createMessagingApi('https://cell.example.test', () => Promise.resolve('t'));
  const base = 'https://cell.example.test/api/v1/orgs/o';

  it('ListConversations_ReadsItemsAndNext', async () => {
    const fetchSpy = answer({
      items: [{ id: 'c1', kind: 'public_channel', name: 'general', createdAt: '2026-11-22T10:00:00Z' }],
      next: 'c1',
    });

    const page = await api.listConversations('o', 'c0');

    expect(page.conversations.map(({ id }) => id)).toEqual(['c1']);
    expect(page.next).toBe('c1');
    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/conversations?limit=50&after=c0`);
  });

  it('ListConversations_WithFilterKindAndSearch_SendsThemEncodedAndReadsPrefs', async () => {
    const prefs = { starred: true, muted: false, mutedUntil: null, hidden: false, sectionId: null };
    const fetchSpy = answer({
      items: [{ id: 'c1', kind: 'dm', name: null, createdAt: 't', prefs }],
      next: null,
    });

    const page = await api.listConversations('o', undefined, undefined, {
      filter: 'groups',
      kind: 'group_dm',
      q: 'Şeyma & Ali',
    });

    expect(page.conversations[0]?.prefs).toEqual(prefs);
    expect(fetchSpy.mock.calls[0]?.[0]).toBe(
      `${base}/conversations?limit=50&filter=groups&kind=group_dm&q=%C5%9Eeyma+%26+Ali`,
    );
  });

  it('SendMessage_PostsToTheConversation', async () => {
    const fetchSpy = answer(message(1));

    await api.sendMessage('o', 'c', { clientMessageId: 'x', text: 'hi' });

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/conversations/c/messages`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe('POST');
  });

  it.each([
    ['joinConversation', 'join'],
    ['leaveConversation', 'leave'],
  ] as const)('%s_PostsToTheConversationRoute', async (method, path) => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 204 }));

    await api[method]('o', 'c');

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/conversations/c/${path}`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe('POST');
  });

  const sent = (fetchSpy: ReturnType<typeof answer>) => {
    const [url, init] = fetchSpy.mock.calls[0] ?? [];
    return {
      url,
      method: init?.method ?? 'GET',
      body: typeof init?.body === 'string' ? (JSON.parse(init.body) as unknown) : undefined,
    };
  };

  it('Reply_PostsToTheRepliesRouteAndReadsTheReplyAndItsThread', async () => {
    const fetchSpy = answer({ message: { ...message(1), thread: undefined }, threadId: 't-1' });

    const answered = await api.reply('o', 'c', 'm/1', {
      clientMessageId: 'x',
      text: 'hi',
      alsoSendToChannel: true,
    });

    expect(sent(fetchSpy)).toEqual({
      url: `${base}/conversations/c/messages/m%2F1/replies`,
      method: 'POST',
      body: { clientMessageId: 'x', text: 'hi', alsoSendToChannel: true },
    });
    expect(answered.threadId).toBe('t-1');
    expect(answered.message.id).toBe(message(1).id);
  });

  it('ListMessages_OfATombstoneWithAThread_KeepsTheThread', async () => {
    const thread = { threadId: 't-1', replyCount: 2, lastReplyAt: '2026-11-22T10:20:00Z' };
    answer({ items: [{ ...message(1), deletedAt: '2026-11-22T11:00:00Z', text: null, thread }], next: null });

    const page = await api.listMessages('o', 'c', undefined);

    expect(page.messages[0]?.thread).toEqual(thread);
    expect(page.messages[0]?.text).toBe('');
  });

  it.each([
    ['followThread', 'PUT'],
    ['unfollowThread', 'DELETE'],
  ] as const)('%s_Uses%sOnTheFollowRoute', async (method, verb) => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 204 }));

    await api[method]('o', 't 1');

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/threads/t%201/follow`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe(verb);
  });

  it('CreateChannel_Private_PostsTheDescriptionAndThePeople', async () => {
    const fetchSpy = answer({ id: 'c1', kind: 'private_channel', name: 'plans', description: 'x' });

    await api.createChannel('o', { name: 'plans', private: true, description: 'x', memberAccountIds: ['a'] });

    expect(sent(fetchSpy)).toEqual({
      url: `${base}/channels`,
      method: 'POST',
      body: { name: 'plans', private: true, description: 'x', memberAccountIds: ['a'] },
    });
  });

  it('ListConversationMembers_ReadsItemsAndNext', async () => {
    const fetchSpy = answer({ items: [{ accountId: 'a', role: 'owner', joinedAt: 'x' }], next: 'a' });

    const page = await api.listConversationMembers('o', 'c', 'a0');

    expect(page).toEqual({ members: [{ accountId: 'a', role: 'owner', joinedAt: 'x' }], next: 'a' });
    expect(sent(fetchSpy).url).toBe(`${base}/conversations/c/members?limit=50&after=a0`);
  });

  it('ManageRoutes_UseTheContractsMethodsAndBodies', async () => {
    const calls: unknown[] = [];
    const run = async (call: () => Promise<unknown>) => {
      const fetchSpy = answer({});
      await call();
      calls.push(sent(fetchSpy));
      fetchSpy.mockRestore();
    };

    await run(() => api.getConversation('o', 'c'));
    await run(() => api.updateConversation('o', 'c', { name: 'n', description: '' }));
    await run(() => api.archiveConversation('o', 'c'));
    await run(() => api.unarchiveConversation('o', 'c'));
    await run(() => api.addConversationMembers('o', 'c', ['a', 'b']));
    await run(() => api.transferOwnership('o', 'c', 'a'));

    expect(calls).toEqual([
      { url: `${base}/conversations/c`, method: 'GET', body: undefined },
      { url: `${base}/conversations/c`, method: 'PATCH', body: { name: 'n', description: '' } },
      { url: `${base}/conversations/c/archive`, method: 'POST', body: undefined },
      { url: `${base}/conversations/c/unarchive`, method: 'POST', body: undefined },
      { url: `${base}/conversations/c/members`, method: 'POST', body: { accountIds: ['a', 'b'] } },
      { url: `${base}/conversations/c/owner`, method: 'PUT', body: { accountId: 'a' } },
    ]);
  });

  it('ListMyPermissions_ReadsTheCallersKeys', async () => {
    const fetchSpy = answer({ permissions: ['channels.create-public', 'channels.manage-public'] });

    await expect(api.listMyPermissions('o')).resolves.toEqual([
      'channels.create-public',
      'channels.manage-public',
    ]);
    expect(sent(fetchSpy)).toEqual({ url: `${base}/me/permissions`, method: 'GET', body: undefined });
  });

  it('ListConversations_Archived_AsksForTheArchivedOnes', async () => {
    const fetchSpy = answer({ items: [], next: null });

    await api.listConversations('o', 'c0', undefined, { archived: true });

    expect(sent(fetchSpy).url).toBe(`${base}/conversations?limit=50&archived=true&after=c0`);
  });
});

describe('createMessagingApi edit and delete', () => {
  const api = createMessagingApi('https://cell.example.test', () => Promise.resolve('t'));
  const base = 'https://cell.example.test/api/v1/orgs/o';
  const blocks: Block[] = [{ type: 'paragraph', children: [{ type: 'text', text: 'new' }] }];

  it('EditMessage_PatchesTheMessageWithTheBlocksAndReadsTheAnswer', async () => {
    const fetchSpy = answer({
      ...message(1),
      versionSeq: 7,
      editedAt: '2026-11-22T10:05:00Z',
      deletedAt: null,
      epoch: 'e1',
    });

    const edited = await api.editMessage('o', 'm 1', blocks);

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/messages/m%201`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe('PATCH');
    expect(JSON.parse(fetchSpy.mock.calls[0]?.[1]?.body as string)).toEqual({ blocks });
    expect(edited.versionSeq).toBe(7);
    expect(edited.editedAt).toBe('2026-11-22T10:05:00Z');
  });

  it('DeleteMessage_SendsDeleteToTheMessageRoute', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 204 }));

    await api.deleteMessage('o', 'm1');

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/messages/m1`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe('DELETE');
  });

  it('AddAndRemoveReaction_SendPutAndDeleteWithTheEncodedEmoji', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() => Promise.resolve(new Response(null, { status: 204 })));

    await api.addReaction('o', 'm1', '👍');
    await api.removeReaction('o', 'm1', '👍');

    expect(fetchSpy.mock.calls.map((call) => [call[0], call[1]?.method])).toEqual([
      [`${base}/messages/m1/reactions/%F0%9F%91%8D`, 'PUT'],
      [`${base}/messages/m1/reactions/%F0%9F%91%8D`, 'DELETE'],
    ]);
  });

  it.each([
    [201, true],
    [200, false],
  ])('ForwardMessage_WhenAnswered%s_PostsTheBodyAndReportsCreated%s', async (status, created) => {
    const copies = [{ conversationId: 'c1', messageId: 'm2', seq: 3, epoch: 'e1' }];
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() => Promise.resolve(Response.json({ copies }, { status })));

    const answer = await api.forwardMessage('o', 'm1', {
      targets: [{ conversationId: 'c1' }, { accountIds: ['a1'] }],
      note: [{ type: 'paragraph', children: [{ type: 'text', text: 'Look' }] }],
      clientRequestId: 'r1',
    });

    expect(answer).toEqual({ copies, created });
    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/messages/m1/forward`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe('POST');
    expect(JSON.parse(fetchSpy.mock.calls[0]?.[1]?.body as string)).toEqual({
      targets: [{ conversationId: 'c1' }, { accountIds: ['a1'] }],
      note: [{ type: 'paragraph', children: [{ type: 'text', text: 'Look' }] }],
      clientRequestId: 'r1',
    });
  });

  it('PinAndUnpin_SendPutAndDeleteToThePinRoute', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() => Promise.resolve(new Response(null, { status: 204 })));

    await api.pinMessage('o', 'm1');
    await api.unpinMessage('o', 'm1');

    expect(fetchSpy.mock.calls.map((call) => [call[0], call[1]?.method])).toEqual([
      [`${base}/messages/m1/pin`, 'PUT'],
      [`${base}/messages/m1/pin`, 'DELETE'],
    ]);
  });

  it('ListPins_WithACursor_AsksForTheNextPageAndKeepsWhoPinned', async () => {
    const fetchSpy = answer({
      items: [
        {
          id: 'm2',
          seq: 2,
          versionSeq: 5,
          clientMessageId: 'c2',
          authorAccountId: 'a1',
          text: 'hello',
          createdAt: '2026-11-22T10:00:00Z',
          pinned: { by: 'a2', at: '2026-11-25T12:00:00Z' },
        },
      ],
      next: 'cursor-2',
      epoch: 'e1',
    });

    const page = await api.listPins('o', 'c1', 'cursor-1');

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/conversations/c1/pins?limit=50&after=cursor-1`);
    expect(page.next).toBe('cursor-2');
    expect(page.messages[0]?.pinned).toEqual({ by: 'a2', at: '2026-11-25T12:00:00Z' });
  });

  it('ListMessages_WithATombstone_KeepsOnlyItsPlace', async () => {
    answer({
      items: [
        {
          id: 'm2',
          seq: 2,
          versionSeq: 9,
          clientMessageId: null,
          authorAccountId: null,
          text: null,
          blocks: null,
          createdAt: '2026-11-22T10:00:00Z',
          deletedAt: '2026-11-22T10:06:00Z',
          editedAt: null,
        },
      ],
      next: null,
    });

    const page = await api.listMessages('o', 'c', undefined);

    expect(page.messages).toEqual([
      {
        id: 'm2',
        seq: 2,
        versionSeq: 9,
        createdAt: '2026-11-22T10:00:00Z',
        deletedAt: '2026-11-22T10:06:00Z',
        clientMessageId: '',
        authorAccountId: '',
        text: '',
      },
    ]);
  });
});

describe('createMessagingApi read state', () => {
  const api = createMessagingApi('https://cell.example.test', () => Promise.resolve('t'));

  it('PutReadState_SendsTheChangeAndAnswersThePosition', async () => {
    const fetchSpy = answer({ lastReadSeq: 9, version: 4, epoch: 'e1' });

    const result = await api.putReadState('o', 'c', {
      mode: 'auto',
      epoch: 'e1',
      lastReadSeq: 9,
      version: 4,
    });

    expect(result).toEqual({ lastReadSeq: 9, version: 4, epoch: 'e1' });
    const [url, init] = fetchSpy.mock.calls[0] ?? [];
    expect(url).toBe('https://cell.example.test/api/v1/orgs/o/conversations/c/read-state');
    expect(init?.method).toBe('PUT');
    expect(JSON.parse(init?.body as string)).toEqual({
      mode: 'auto',
      epoch: 'e1',
      lastReadSeq: 9,
      version: 4,
    });
  });

  it('PutReadState_WhenTheAnswerIsStale_ThrowsTheCurrentStateInTheExtensions', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(
        JSON.stringify({ code: 'messaging.read_state_stale', lastReadSeq: 12, version: 6, epoch: 'e1' }),
        { status: 409 },
      ),
    );

    await expect(
      api.putReadState('o', 'c', { mode: 'auto', epoch: 'e1', lastReadSeq: 9, version: 4 }),
    ).rejects.toMatchObject({
      status: 409,
      code: 'messaging.read_state_stale',
      extensions: { lastReadSeq: 12, version: 6, epoch: 'e1' },
    });
  });

  it('MarkAllRead_PostsAndAcceptsNoContent', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 204 }));

    await expect(api.markAllRead('o')).resolves.toBeUndefined();

    const [url, init] = fetchSpy.mock.calls[0] ?? [];
    expect(url).toBe('https://cell.example.test/api/v1/orgs/o/read-states/mark-all-read');
    expect(init?.method).toBe('POST');
  });

  it('GetSeen_AsksForTheMessageAndAnswersACountOrPeople', async () => {
    const fetchSpy = answer({ count: 3 });
    await expect(api.getSeen('o', 'm 1')).resolves.toEqual({ count: 3 });
    expect(fetchSpy.mock.calls[0]?.[0]).toBe('https://cell.example.test/api/v1/orgs/o/messages/m%201/seen');

    answer({ accounts: ['a1'] });
    await expect(api.getSeen('o', 'm')).resolves.toEqual({ accounts: ['a1'] });
  });

  it('ListConversations_WithReadState_KeepsTheItemsReadStateAndThePagesEpoch', async () => {
    answer({
      items: [
        { id: 'c', name: 'n', createdAt: 'x', readState: { lastReadSeq: 1, version: 2, unreadCount: 3 } },
      ],
      next: null,
      epoch: 'e7',
    });

    const page = await api.listConversations('o', undefined);

    expect(page.epoch).toBe('e7');
    expect(page.conversations[0]?.readState).toEqual({ lastReadSeq: 1, version: 2, unreadCount: 3 });
  });

  it('ListConversations_WithoutReadState_HasNoEpoch', async () => {
    answer({ items: [{ id: 'c', name: 'n', createdAt: 'x' }], next: null });

    const page = await api.listConversations('o', undefined);

    expect('epoch' in page).toBe(false);
    expect(page.conversations[0]?.readState).toBeUndefined();
  });
});

describe('createMessagingApi plan limits', () => {
  const api = createMessagingApi('https://cell.example.test', () => Promise.resolve('t'));
  const boundary = { visibleFrom: '2026-11-27T10:00:00Z', visibleFromSeq: 3, reason: 'plan' };

  it('ListMessages_PageReachedTheBoundary_CarriesTheBoundaryAndTheFlag', async () => {
    answer({
      items: [message(4), message(3)],
      next: null,
      historyBoundary: boundary,
      historyBoundaryReached: true,
    });

    const page = await api.listMessages('o', 'c', { before: 5 });

    expect(page).toMatchObject({ next: null, historyBoundary: boundary, historyBoundaryReached: true });
  });

  it('ListMessages_AroundWithABoundary_CarriesItToo', async () => {
    answer({ items: [message(4)], before: null, after: null, epoch: 'e1', historyBoundary: boundary });

    const page = await api.listMessages('o', 'c', { around: 'm4' });

    expect(page.historyBoundary).toEqual(boundary);
    expect(page.historyBoundaryReached).toBeUndefined();
  });

  it('ListMessages_WithoutALimit_HasNeitherField', async () => {
    answer({ items: [message(4)], next: null });

    expect(await api.listMessages('o', 'c', undefined)).toEqual({
      messages: [expect.anything()],
      next: null,
    });
  });

  it('ListConversations_LastMessageAtNull_MarksNoVisibleMessages', async () => {
    answer({
      items: [
        { id: 'c1', name: null, kind: 'dm', createdAt: '2026-11-20T09:00:00Z', lastMessageAt: null },
        { id: 'c2', name: null, kind: 'dm', createdAt: '2026-11-20T09:00:00Z' },
        {
          id: 'c3',
          name: null,
          kind: 'dm',
          createdAt: '2026-11-20T09:00:00Z',
          lastMessageAt: '2026-11-28T10:00:00Z',
        },
      ],
      next: null,
    });

    const { conversations } = await api.listConversations('o', undefined);

    expect(conversations[0]).toMatchObject({ noVisibleMessages: true });
    expect(conversations[0]).not.toHaveProperty('lastMessageAt');
    expect(conversations[1]).not.toHaveProperty('noVisibleMessages');
    expect(conversations[2]).toMatchObject({ lastMessageAt: '2026-11-28T10:00:00Z' });
  });

  it('ListConversations_ServerFlagNoVisibleMessages_IsKept', async () => {
    answer({
      items: [
        { id: 'c1', name: null, kind: 'dm', createdAt: '2026-11-20T09:00:00Z', noVisibleMessages: true },
      ],
      next: null,
    });

    const { conversations } = await api.listConversations('o', undefined);

    expect(conversations[0]).toMatchObject({ noVisibleMessages: true });
  });

  it('PlanLimits_Get_ReadsTheMembersLimitsWithNullAsUnlimited', async () => {
    const fetchSpy = answer({ visibleHistoryDays: 14 });

    expect(await api.planLimits?.get('o')).toEqual({ visibleHistoryDays: 14, fileQuotaBytes: null });
    expect(fetchSpy.mock.calls[0]?.[0] as string).toBe(
      'https://cell.example.test/api/v1/orgs/o/settings/limits',
    );
  });
});
