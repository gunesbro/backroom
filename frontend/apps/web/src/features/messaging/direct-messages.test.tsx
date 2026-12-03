import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Locale } from '@backroom/i18n';
import { AuthProvider } from '@/features/auth';
import { LocaleProvider } from '@/shared/locale-provider';
import { fakeAuthClient } from '@/testing/fakes';
import { preloadWorkspaceModules } from './preload-for-tests';
import { createMessagingApi, MessagingApiContext, type ConversationKind } from './api';
import { forgetSeqs } from './seq-memory';
import { Workspace } from './workspace';

// DMs and group DMs (Phase 2, step 8): the sidebar section, the new message dialog, adding people to a group (a new
// group), converting a group into a private channel and leaving one, against a cell served by MSW.

const flags = vi.hoisted(() => ({ dms: true, readState: false, threads: false }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get dmsEnabled() {
        return flags.dms;
      },
      get threadsEnabled() {
        return flags.threads;
      },
      get readStateEnabled() {
        return flags.readState;
      },
    },
  };
});

const CELL = 'https://cell.example.test';
const ORG = '0b6f3c6e-6a49-4c1e-9d0a-3f1f0c2b7a11';
const BASE = `${CELL}/api/v1/orgs/${ORG}`;
const OWN_ID = '00000000-0000-4000-8000-000000000001';
const VELI_ID = '00000000-0000-4000-8000-000000000002';
const AYSE_ID = '00000000-0000-4000-8000-000000000003';
const CAN_ID = '00000000-0000-4000-8000-000000000004';
const CREATED_AT = '2026-11-20T09:00:00Z';

type Conversation = {
  id: string;
  kind: ConversationKind;
  name: string | null;
  /** The other people (the person themself is always in). */
  others: string[];
  unread?: number;
};
type Sent = { method: string; path: string; body: unknown };

let conversations: Conversation[] = [];
let sent: Sent[] = [];
let permissions: string[] = [];
let people: { accountId: string; displayName: string }[] = [];
/** What `POST /dms` answers instead of working, when set. */
let dmFailure:
  { status: number; code: string; reason?: string; headers?: Record<string, string> } | undefined;
/** What the convert call answers instead of working, when set. */
let convertFailure: { status: number; code: string } | undefined;
let seenAccounts: string[] = [];

const general = (): Conversation => ({
  id: 'c-general',
  kind: 'public_channel',
  name: 'general',
  others: [],
});
const dmWithVeli = (): Conversation => ({ id: 'c-veli', kind: 'dm', name: null, others: [VELI_ID] });
const groupOfThree = (): Conversation => ({
  id: 'c-group',
  kind: 'group_dm',
  name: null,
  others: [VELI_ID, AYSE_ID],
});

const find = (id: unknown) => conversations.find((conversation) => conversation.id === id);
const wire = (conversation: Conversation) => ({
  id: conversation.id,
  kind: conversation.kind,
  name: conversation.name,
  createdAt: CREATED_AT,
  ...(conversation.kind === 'dm' || conversation.kind === 'group_dm'
    ? { participantAccountIds: conversation.others }
    : {}),
  ...(flags.readState
    ? { readState: { lastReadSeq: 0, version: 0, unreadCount: conversation.unread ?? 0 } }
    : {}),
});
const detail = (conversation: Conversation) => ({
  ...wire(conversation),
  description: null,
  archivedAt: null,
  memberCount: conversation.others.length + 1,
  ownerAccountId: conversation.kind === 'private_channel' ? OWN_ID : null,
  role: conversation.kind === 'private_channel' ? 'owner' : 'member',
});
const sameSet = (a: readonly string[], b: readonly string[]) =>
  a.length === b.length && a.every((id) => b.includes(id));
const problem = (status: number, code: string, extra: Record<string, unknown> = {}, headers = {}) =>
  HttpResponse.json({ code, ...extra }, { status, headers });

const server = setupServer(
  http.get(`${BASE}/members`, () =>
    HttpResponse.json({
      members: [
        { accountId: OWN_ID, displayName: 'Alice Example', email: 'alice@example.test' },
        ...people.map((person) => ({ ...person, email: null })),
      ],
      next: null,
    }),
  ),
  http.get(`${BASE}/conversations`, () =>
    HttpResponse.json({
      items: conversations.map(wire),
      next: null,
      ...(flags.readState ? { epoch: '1' } : {}),
    }),
  ),
  http.get(`${BASE}/channels`, () => HttpResponse.json({ channels: [], next: null })),
  http.get(`${BASE}/me/permissions`, () => HttpResponse.json({ permissions })),
  http.get(`${BASE}/conversations/:id`, ({ params }) => {
    const conversation = find(params.id);
    return conversation
      ? HttpResponse.json(detail(conversation))
      : problem(404, 'messaging.conversation_not_found');
  }),
  http.get(`${BASE}/conversations/:id/messages`, ({ params }) =>
    find(params.id)
      ? HttpResponse.json({
          items:
            params.id === 'c-veli' && flags.readState
              ? [
                  {
                    id: 'm-1',
                    seq: 1,
                    clientMessageId: 'cm-1',
                    authorAccountId: OWN_ID,
                    text: 'Hello Veli',
                    createdAt: CREATED_AT,
                  },
                ]
              : [],
          next: null,
        })
      : problem(404, 'messaging.conversation_not_found'),
  ),
  http.get(`${BASE}/threads`, () =>
    HttpResponse.json({
      items: [
        {
          threadId: 't-1',
          conversationId: 'c-veli',
          rootMessageId: 'm-root',
          replyCount: 2,
          lastReplyAt: CREATED_AT,
          readState: { lastReadSeq: 0, version: 0, unreadCount: 0 },
        },
      ],
      next: null,
    }),
  ),
  http.get(`${BASE}/messages/:id/seen`, () => HttpResponse.json({ accounts: seenAccounts })),
  http.post(`${BASE}/dms`, async ({ request }) => {
    const body = (await request.json()) as { accountIds: string[] };
    sent.push({ method: 'POST', path: '/dms', body });
    if (dmFailure) {
      return problem(
        dmFailure.status,
        dmFailure.code,
        dmFailure.reason ? { reason: dmFailure.reason } : {},
        dmFailure.headers,
      );
    }

    const existing = conversations.find(
      (conversation) =>
        (conversation.kind === 'dm' || conversation.kind === 'group_dm') &&
        sameSet(conversation.others, body.accountIds),
    );
    if (existing) return HttpResponse.json(wire(existing), { status: 200 });
    const created: Conversation = {
      id: `c-new-${String(conversations.length)}`,
      kind: body.accountIds.length === 1 ? 'dm' : 'group_dm',
      name: null,
      others: body.accountIds,
    };
    conversations.push(created);
    return HttpResponse.json(wire(created), { status: 201 });
  }),
  http.post(`${BASE}/conversations/:id/convert-to-private-channel`, async ({ params, request }) => {
    const body = (await request.json()) as { name: string };
    sent.push({
      method: 'POST',
      path: `/conversations/${String(params.id)}/convert-to-private-channel`,
      body,
    });
    if (convertFailure) return problem(convertFailure.status, convertFailure.code);
    const conversation = find(params.id);
    if (!conversation) return problem(404, 'messaging.conversation_not_found');
    conversation.kind = 'private_channel';
    conversation.name = body.name;
    return new HttpResponse(null, { status: 204 });
  }),
  http.post(`${BASE}/conversations/:id/leave`, ({ params }) => {
    sent.push({ method: 'POST', path: `/conversations/${String(params.id)}/leave`, body: undefined });
    conversations = conversations.filter((conversation) => conversation.id !== params.id);
    return new HttpResponse(null, { status: 204 });
  }),
);

beforeAll(async () => {
  server.listen({ onUnhandledFrame: 'error' });
  await preloadWorkspaceModules();
  await import('./dm-dialogs');
  // jsdom has no layout: the message log is 400 px tall and a row 40 px.
  const tops = new WeakMap<Element, number>();
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-threads__scroll') ? 400 : 40;
      },
    },
    offsetWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.getAttribute('role') === 'feed' || this.classList.contains('bm-threads__scroll')
          ? 400
          : 0;
      },
    },
    scrollHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return Number.parseInt(this.querySelector<HTMLElement>('ol, ul')?.style.height ?? '0', 10);
      },
    },
    scrollTo: {
      configurable: true,
      value: function (this: HTMLElement, options: { top?: number }) {
        tops.set(this, options.top ?? 0);
      },
    },
    scrollTop: {
      configurable: true,
      get: function (this: HTMLElement) {
        return tops.get(this) ?? 0;
      },
      set: function (this: HTMLElement, value: number) {
        tops.set(this, value);
      },
    },
  });
});

beforeEach(() => {
  flags.dms = true;
  flags.readState = false;
  flags.threads = false;
  conversations = [general(), dmWithVeli(), groupOfThree()];
  sent = [];
  permissions = ['channels.create-private', 'channels.create-public'];
  dmFailure = undefined;
  convertFailure = undefined;
  seenAccounts = [VELI_ID];
  people = [
    { accountId: VELI_ID, displayName: 'Veli Yılmaz' },
    { accountId: AYSE_ID, displayName: 'Ayşe Demir' },
    { accountId: CAN_ID, displayName: 'Can Öztürk' },
  ];
});

afterEach(() => {
  cleanup();
  server.resetHandlers();
  forgetSeqs();
});

afterAll(() => {
  server.close();
});

function renderWorkspace(locale: Locale = 'en') {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const auth = fakeAuthClient({
    start: () =>
      Promise.resolve({
        email: 'alice@example.test',
        name: 'Alice Example',
        givenName: 'Alice',
        accountId: OWN_ID,
      }),
  });
  render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <AuthProvider client={auth}>
          <MessagingApiContext.Provider
            value={(cell) => createMessagingApi(cell.url, () => Promise.resolve('cell-token'))}
          >
            <Workspace organization={{ id: ORG, name: 'Acme', cell: { id: 'a', url: CELL } }} />
          </MessagingApiContext.Provider>
        </AuthProvider>
      </QueryClientProvider>
    </LocaleProvider>,
  );
}

const click = (name: string | RegExp, within_: HTMLElement = document.body) => {
  fireEvent.click(within(within_).getByRole('button', { name }));
};

async function expectNoViolations(element: HTMLElement) {
  const results = await axe.run(element, { rules: { 'color-contrast': { enabled: false } } });
  expect(results.violations.map((violation) => violation.id)).toEqual([]);
}

/** Opens the "New message" dialog from the sidebar's plus button. */
async function openNewMessage() {
  await screen.findByRole('button', { name: 'Veli Yılmaz' });
  click('Add to Direct messages');
  return screen.findByRole('dialog', { name: 'New message' });
}

async function pick(dialog: HTMLElement, ...names: string[]) {
  for (const name of names) {
    fireEvent.click(await within(dialog).findByRole('checkbox', { name }));
  }
}

/** Opens the followed threads once the sidebar entry is a real one (not the placeholder). */
async function openThreads() {
  await waitFor(() => {
    expect(screen.getByRole('button', { name: /^Threads/ })).not.toHaveAttribute('aria-disabled');
  });
  fireEvent.click(screen.getByRole('button', { name: /^Threads/ }));
}

/** Opens the group message from the sidebar and waits for its header. */
async function openGroup() {
  fireEvent.click(await screen.findByRole('button', { name: /Veli Yılmaz, Ayşe Demir/ }));
  await screen.findByRole('heading', { level: 2, name: 'Veli Yılmaz, Ayşe Demir' });
}

describe('The direct messages section', () => {
  it('Sidebar_WithDmsAndGroups_ListsThemByTheNamesOfTheirPeople', async () => {
    conversations.push({
      id: 'c-big',
      kind: 'group_dm',
      name: null,
      others: [VELI_ID, AYSE_ID, CAN_ID, 'p4', 'p5', 'p6'],
    });
    renderWorkspace();

    const section = (await screen.findByRole('heading', { name: 'Direct messages' })).closest('section');
    if (!section) throw new Error('No section');
    expect(await within(section).findByRole('button', { name: 'Veli Yılmaz' })).toBeVisible();
    expect(
      within(section).getByRole('button', { name: 'Group message, 3 people: Veli Yılmaz, Ayşe Demir' }),
    ).toBeVisible();
    // Six others: four names and "+2" (docs/design: Main); people not known by name are "Member".
    expect(
      within(section).getByRole('button', {
        name: 'Group message, 7 people: Veli Yılmaz, Ayşe Demir, Can Öztürk, Member +2',
      }),
    ).toBeVisible();
    // Channels do not list them.
    const channels = screen.getByRole('heading', { name: 'Channels' }).closest('section');
    expect(within(channels as HTMLElement).queryByRole('button', { name: /Veli/ })).not.toBeInTheDocument();
    await expectNoViolations(section);
  });

  it('Sidebar_WithUnreadMessages_ShowsTheBadgeLikeAChannel', async () => {
    flags.readState = true;
    conversations[1] = { ...dmWithVeli(), unread: 3 };
    renderWorkspace();

    const row = await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    expect(row).toHaveTextContent('3');
    expect(within(row).getByText('3 unread messages')).toBeInTheDocument();
  });

  it('Sidebar_WithTheFlagOff_HidesEverythingAndKeepsThePlaceholder', async () => {
    flags.dms = false;
    renderWorkspace();

    await screen.findByRole('button', { name: 'general' });
    expect(screen.queryByRole('button', { name: /Veli/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'New message' })).not.toBeInTheDocument();
    // The placeholder shown before this step.
    expect(screen.getByRole('button', { name: 'All DMs' })).toHaveAttribute('aria-disabled', 'true');
  });

  it('Sidebar_InTurkish_UsesTheTurkishTexts', async () => {
    renderWorkspace('tr');

    expect(
      await screen.findByRole('button', { name: 'Grup mesajı, 3 kişi: Veli Yılmaz, Ayşe Demir' }),
    ).toBeVisible();
    expect(screen.getByRole('button', { name: 'Yeni mesaj' })).toBeVisible();
  });
});

describe('Opening a DM', () => {
  it('OpenDm_WithInlinePlaceholderAndEmptyState_ReadsLikeAConversationWithThePerson', async () => {
    renderWorkspace();
    fireEvent.click(await screen.findByRole('button', { name: 'Veli Yılmaz' }));

    expect(await screen.findByRole('heading', { level: 2, name: 'Veli Yılmaz' })).toBeVisible();
    expect(await screen.findByText('No messages yet. Say hello.')).toBeVisible();
    expect(await screen.findByLabelText('Message Veli Yılmaz')).toBeVisible();
    // No channel info, no group menu, and so no way to leave a DM.
    expect(screen.queryByRole('button', { name: 'Channel info' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Group options' })).not.toBeInTheDocument();
  });

  it('SeenLine_InADm_NamesNobodyButSaysSeen', async () => {
    flags.readState = true;
    renderWorkspace();
    fireEvent.click(await screen.findByRole('button', { name: /^Veli Yılmaz/ }));

    expect(await screen.findByText('Hello Veli')).toBeVisible();
    expect(await screen.findByText('Seen')).toBeVisible();
  });
});

describe('The new message dialog', () => {
  it('Create_WithOnePerson_OpensTheNewDmAndNavigatesToIt', async () => {
    people.push({ accountId: 'p-new', displayName: 'Deniz Kaya' });
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Deniz Kaya');
    expect(within(dialog).queryByText(/group message/)).not.toBeInTheDocument();
    click('Start conversation', dialog);

    expect(await screen.findByRole('heading', { level: 2, name: 'Deniz Kaya' })).toBeVisible();
    expect(sent).toEqual([{ method: 'POST', path: '/dms', body: { accountIds: ['p-new'] } }]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(await screen.findByRole('button', { name: 'Deniz Kaya' })).toHaveAttribute('aria-current', 'true');
  });

  it('Create_WithTheSamePerson_ReopensTheExistingDmWithoutAnotherRow', async () => {
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Veli Yılmaz');
    click('Start conversation', dialog);

    expect(await screen.findByRole('heading', { level: 2, name: 'Veli Yılmaz' })).toBeVisible();
    expect(screen.getAllByRole('button', { name: 'Veli Yılmaz' })).toHaveLength(1);
  });

  it('Create_WithSeveralPeople_ExplainsTheGroupAndOpensIt', async () => {
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Veli Yılmaz', 'Can Öztürk');
    expect(within(dialog).getByText(/this is a group message/)).toBeVisible();
    expect(within(dialog).getByRole('list', { name: 'People to add' })).toHaveTextContent('Can Öztürk');
    click('Start conversation', dialog);

    expect(await screen.findByRole('heading', { level: 2, name: 'Veli Yılmaz, Can Öztürk' })).toBeVisible();
    expect(sent[0]?.body).toEqual({ accountIds: [VELI_ID, CAN_ID] });
  });

  it('Create_WithTheSetOfAnExistingGroup_OpensThatGroup', async () => {
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Veli Yılmaz', 'Ayşe Demir');
    click('Start conversation', dialog);

    expect(await screen.findByRole('heading', { level: 2, name: 'Veli Yılmaz, Ayşe Demir' })).toBeVisible();
    expect(conversations.filter(({ kind }) => kind === 'group_dm')).toHaveLength(1);
  });

  it('Picker_NeverOffersThePersonThemselfAndStopsAtEightPeople', async () => {
    people = Array.from({ length: 9 }, (_, index) => ({
      accountId: `p-${String(index)}`,
      displayName: `Person ${String(index)}`,
    }));
    renderWorkspace();
    await screen.findByRole('button', { name: 'general' });
    click('Add to Direct messages');
    const dialog = await screen.findByRole('dialog', { name: 'New message' });

    expect(await within(dialog).findByRole('checkbox', { name: 'Person 0' })).toBeVisible();
    expect(within(dialog).queryByRole('checkbox', { name: 'Alice Example' })).not.toBeInTheDocument();
    await pick(dialog, ...Array.from({ length: 8 }, (_, index) => `Person ${String(index)}`));
    expect(within(dialog).getByRole('checkbox', { name: 'Person 8' })).toBeDisabled();
    expect(within(dialog).getByText('You can message up to 8 people at a time.')).toBeVisible();
  });

  it('Create_WithNobodyChosen_CannotBeSent', async () => {
    renderWorkspace();
    const dialog = await openNewMessage();

    expect(within(dialog).getByRole('button', { name: 'Start conversation' })).toBeDisabled();
  });

  it('Dialog_WhenOpen_HasNoViolationsAndEscapeClosesIt', async () => {
    renderWorkspace();
    const dialog = await openNewMessage();
    await pick(dialog, 'Veli Yılmaz');

    await expectNoViolations(dialog);
    fireEvent.keyDown(dialog, { key: 'Escape' });
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });
  });

  it.each([
    ['self', 'You cannot start a conversation with only yourself.'],
    ['count', 'Choose between 1 and 8 people.'],
    ['member', 'One of the people you chose cannot be messaged. They may have left the organization.'],
    ['other', 'These people cannot be messaged.'],
  ])('Create_WhenTheServerRefusesWithReason_%s_SaysSo', async (reason, text) => {
    dmFailure = { status: 400, code: 'messaging.dm_invalid', reason };
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Can Öztürk');
    click('Start conversation', dialog);

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(text);
    // The dialog stays, so the choice can be changed.
    expect(within(dialog).getByRole('checkbox', { name: 'Can Öztürk' })).toBeChecked();
  });

  it('Create_WhenRateLimited_SaysWhenToTryAgain', async () => {
    dmFailure = { status: 429, code: 'messaging.rate_limited', headers: { 'Retry-After': '120' } };
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Can Öztürk');
    click('Start conversation', dialog);

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/Try again in/);
  });

  it('Create_WhenDirectMessagesAreUnavailable_SaysSo', async () => {
    dmFailure = { status: 404, code: 'messaging.direct_messages_unavailable' };
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Can Öztürk');
    click('Start conversation', dialog);

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'Direct messages are not available yet.',
    );
  });

  it('Create_WhenTheRequestFails_ShowsAGenericError', async () => {
    dmFailure = { status: 500, code: 'server.error' };
    renderWorkspace();
    const dialog = await openNewMessage();

    await pick(dialog, 'Can Öztürk');
    click('Start conversation', dialog);

    expect(await within(dialog).findByRole('alert')).toBeVisible();
  });
});

describe('A group message', () => {
  it('AddPeople_InAGroup_StartsANewGroupWithTheOldPeopleAndTheNewOnesAndSaysSo', async () => {
    renderWorkspace();
    await openGroup();

    click('Group options');
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Add people' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add people' });
    expect(within(dialog).getByText('In this group: Veli Yılmaz, Ayşe Demir')).toBeVisible();
    expect(within(dialog).getByText(/does not have the messages of this one/)).toBeVisible();
    // The people in the group are not offered again.
    expect(await within(dialog).findByRole('checkbox', { name: 'Can Öztürk' })).toBeVisible();
    expect(within(dialog).queryByRole('checkbox', { name: 'Veli Yılmaz' })).not.toBeInTheDocument();
    await pick(dialog, 'Can Öztürk');
    click('Start new group', dialog);

    expect(
      await screen.findByRole('heading', { level: 2, name: 'Veli Yılmaz, Ayşe Demir, Can Öztürk' }),
    ).toBeVisible();
    expect(sent).toEqual([
      { method: 'POST', path: '/dms', body: { accountIds: [VELI_ID, AYSE_ID, CAN_ID] } },
    ]);
    // The old group stays in the list.
    expect(screen.getByRole('button', { name: /^Group message, 3 people/ })).toBeVisible();
  });

  it('Menu_InAGroup_OffersAddConvertAndLeave', async () => {
    renderWorkspace();
    await openGroup();

    click('Group options');
    const menu = await screen.findByRole('menu');
    expect(
      within(menu)
        .getAllByRole('menuitem')
        .map((item) => item.textContent),
    ).toEqual(['Add people', 'Convert to private channel', 'Leave group']);
  });

  it('Menu_WhenThePersonMayNotCreatePrivateChannels_LeavesConvertOut', async () => {
    permissions = ['channels.create-public'];
    renderWorkspace();
    await openGroup();

    click('Group options');
    expect(await screen.findByRole('menuitem', { name: 'Leave group' })).toBeVisible();
    // The permissions arrive after the menu is built: the entry goes when they say the person lacks it.
    await waitFor(() => {
      expect(screen.queryByRole('menuitem', { name: 'Convert to private channel' })).not.toBeInTheDocument();
    });
  });

  it('Menu_WhenTheGroupIsFull_DoesNotOfferAddPeople', async () => {
    conversations[2] = {
      ...groupOfThree(),
      others: Array.from({ length: 8 }, (_, index) => `p-${String(index)}`),
    };
    renderWorkspace();
    fireEvent.click(await screen.findByRole('button', { name: /^Group message, 9 people/ }));

    fireEvent.click(await screen.findByRole('button', { name: 'Group options' }));
    expect(await screen.findByRole('menuitem', { name: 'Leave group' })).toBeVisible();
    expect(screen.queryByRole('menuitem', { name: 'Add people' })).not.toBeInTheDocument();
  });

  it('Convert_WithAName_MakesThePrivateChannelInPlaceAndShowsIt', async () => {
    renderWorkspace();
    await openGroup();

    click('Group options');
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Convert to private channel' }));
    const dialog = await screen.findByRole('dialog', { name: 'Convert to private channel' });
    await expectNoViolations(dialog);
    fireEvent.change(within(dialog).getByLabelText('Channel name'), { target: { value: ' launch ' } });
    click('Convert', dialog);

    expect(await screen.findByRole('heading', { level: 2, name: 'Private channel launch' })).toBeVisible();
    expect(sent).toEqual([
      { method: 'POST', path: '/conversations/c-group/convert-to-private-channel', body: { name: 'launch' } },
    ]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    // It moved from the direct messages to the channels.
    const channels = screen.getByRole('heading', { name: 'Channels' }).closest('section');
    expect(
      await within(channels as HTMLElement).findByRole('button', { name: 'Private channel launch' }),
    ).toBeVisible();
    expect(screen.queryByRole('button', { name: /^Group message/ })).not.toBeInTheDocument();
  });

  it('Convert_WithoutAName_AsksForOneAndSendsNothing', async () => {
    renderWorkspace();
    await openGroup();

    click('Group options');
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Convert to private channel' }));
    const dialog = await screen.findByRole('dialog');
    click('Convert', dialog);

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/1–80 characters/);
    expect(sent).toEqual([]);
  });

  it.each([
    [403, 'permissions.forbidden', "You don't have permission to create private channels."],
    [409, 'messaging.not_a_group_dm', 'This conversation is not a group message any more.'],
  ])('Convert_WhenTheServerAnswers_%i_%s_SaysSo', async (status, code, text) => {
    convertFailure = { status, code };
    renderWorkspace();
    await openGroup();

    click('Group options');
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Convert to private channel' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('Channel name'), { target: { value: 'launch' } });
    click('Convert', dialog);

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(text);
  });

  it('Leave_AfterConfirming_LeavesTheGroupAndDropsItFromTheList', async () => {
    renderWorkspace();
    await openGroup();

    click('Group options');
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Leave group' }));
    const dialog = await screen.findByRole('dialog', { name: 'Leave this group message?' });
    // The safe button has the focus, and nothing was sent yet.
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus();
    expect(sent).toEqual([]);
    await expectNoViolations(dialog);
    click('Leave group', dialog);

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: /^Group message/ })).not.toBeInTheDocument();
    });
    expect(sent).toEqual([{ method: 'POST', path: '/conversations/c-group/leave', body: undefined }]);
    // Leaving yourself needs no notice about losing the conversation.
    expect(screen.queryByText(/no longer have access/i)).not.toBeInTheDocument();
  });

  it('Leave_WhenCancelled_SendsNothing', async () => {
    renderWorkspace();
    await openGroup();

    click('Group options');
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Leave group' }));
    click('Cancel', await screen.findByRole('dialog'));

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });
    expect(sent).toEqual([]);
  });
});

describe('Followed threads', () => {
  it('ThreadsView_ForAThreadInADm_NamesThePersonAsTheWhere', async () => {
    flags.threads = true;
    renderWorkspace();

    await openThreads();

    const open = await waitFor(() => {
      const found = document.querySelector<HTMLElement>('.bm-threads__open');
      if (!found) throw new Error('No thread yet');
      return found;
    });
    expect(within(open).getByText('Veli Yılmaz')).toBeVisible();
  });
});

describe('With the flag off', () => {
  beforeEach(() => {
    flags.dms = false;
    // The server lists the DM first: it must not be the conversation that opens.
    conversations = [dmWithVeli(), groupOfThree(), general()];
  });

  it('Workspace_WhenTheServerListsDms_NeverListsOrOpensThem', async () => {
    renderWorkspace();

    expect(await screen.findByRole('heading', { level: 2, name: 'general' })).toBeVisible();
    expect(screen.queryByRole('button', { name: /Veli|Group message/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('heading', { level: 2, name: /Veli/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'New message' })).not.toBeInTheDocument();
    // The placeholder's plus button does not open a dialog.
    fireEvent.click(screen.getByRole('button', { name: 'Add to Direct messages' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('ThreadsView_ForAThreadInADm_DoesNotNameIt', async () => {
    flags.threads = true;
    renderWorkspace();

    await openThreads();

    const open = await waitFor(() => {
      const found = document.querySelector<HTMLElement>('.bm-threads__open');
      if (!found) throw new Error('No thread yet');
      return found;
    });
    expect(within(open).queryByText('Veli Yılmaz')).not.toBeInTheDocument();
  });
});

describe('Details', () => {
  it('Dialog_WhenOpened_PutsTheFocusInTheSearchField', async () => {
    renderWorkspace();
    const dialog = await openNewMessage();

    expect(within(dialog).getByRole('searchbox')).toHaveFocus();
  });

  it('AddPeople_InAGroupWithRoomForOne_SaysHowManyMoreMayBeAdded', async () => {
    people = Array.from({ length: 8 }, (_, index) => ({
      accountId: `p-${String(index)}`,
      displayName: `Person ${String(index)}`,
    }));
    conversations[2] = {
      ...groupOfThree(),
      others: Array.from({ length: 7 }, (_, index) => `p-${String(index)}`),
    };
    renderWorkspace();
    fireEvent.click(await screen.findByRole('button', { name: /^Group message, 8 people/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'Group options' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Add people' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add people' });

    fireEvent.click(await within(dialog).findByRole('checkbox', { name: 'Person 7' }));
    expect(within(dialog).getByText('You can add up to 1 more.')).toBeVisible();
  });

  it('Title_OfADmWithNobodyElse_IsNotCalledAGroup', async () => {
    conversations[1] = { ...dmWithVeli(), others: [] };
    renderWorkspace();

    const row = await screen.findByRole('button', { name: 'Member' });
    expect(row).toBeVisible();
    expect(screen.queryByRole('button', { name: /^Group message$/ })).not.toBeInTheDocument();
  });
});
