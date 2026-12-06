import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import type { Channel, Message, MessagingApi } from '../api';
import { savedUnavailableKey } from './saved-cache';
import { SavedView } from './saved-view';
import type { SavedApi, SavedItem, SavedPage, SavedTab } from './types';

const flags = vi.hoisted(() => ({ saved: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get savedEnabled() {
        return flags.saved;
      },
    },
  };
});

const ORG = 'org-1';
const NAMES = new Map([
  ['a-veli', 'Veli Yilmaz'],
  ['a-zeynep', 'Zeynep Arslan'],
]);
const GENERAL: Channel = { id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' };
const REMIND = '2026-12-09T09:00:00Z';

const item = (n: number, extra: Partial<SavedItem> = {}, saved: Message['saved'] = {}): SavedItem => ({
  conversationId: GENERAL.id,
  savedAt: '2026-12-01T10:00:00Z',
  message: {
    id: `m-${String(n)}`,
    seq: n,
    clientMessageId: `client-${String(n)}`,
    authorAccountId: n % 2 === 0 ? 'a-zeynep' : 'a-veli',
    text: `saved text ${String(n)}`,
    createdAt: '2026-12-01T09:00:00Z',
    saved,
  },
  ...extra,
});
const page = (items: SavedItem[], next: string | null = null): SavedPage => ({ items, next, epoch: 'e1' });

beforeAll(() => {
  // jsdom has no layout: the scroll area is 400 px tall and a row 100 px.
  const tops = new WeakMap<Element, number>();
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-saved__scroll') ? 400 : 100;
      },
    },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-saved__scroll') ? 400 : 0;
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
  flags.saved = true;
});

afterEach(() => {
  cleanup();
});

function fakeSaved(extra: Partial<SavedApi> = {}): SavedApi {
  return {
    list: vi.fn(() => Promise.resolve(page([]))),
    save: vi.fn((_org: string, messageId: string) => Promise.resolve({ messageId })),
    unsave: vi.fn(() => Promise.resolve()),
    ...extra,
  };
}

function renderView(
  saved: SavedApi,
  props: { onOpen?: (item: SavedItem) => void; locale?: 'en' | 'tr' } = {},
) {
  const api = { saved } as unknown as MessagingApi;
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const locale = props.locale ?? 'en';
  const view = render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <SavedView
          api={api}
          orgId={ORG}
          conversation={(id) => (id === GENERAL.id ? GENERAL : undefined)}
          titleOf={(conversation) => conversation.name}
          authorName={(id) => NAMES.get(id) ?? 'Member'}
          locale={locale}
          onOpen={props.onOpen ?? vi.fn()}
        />
      </QueryClientProvider>
    </LocaleProvider>,
  );
  return { ...view, queryClient };
}

const byTab = (lists: Record<SavedTab, SavedPage[]>) =>
  vi.fn((_org: string, tab: SavedTab, after: string | undefined) => {
    const pages = lists[tab];
    const index = after === undefined ? 0 : Number(after);
    return Promise.resolve(pages[index] ?? page([]));
  });

/** A server that remembers: its lists follow what was saved, unsaved and set, as the real one's do. */
function serverWith(initial: SavedItem[], overrides: Partial<SavedApi> = {}): SavedApi {
  let items = initial;
  const withReminder = (entry: SavedItem, remindAt: string | undefined): SavedItem => ({
    ...entry,
    remindAt,
    message: { ...entry.message, saved: remindAt === undefined ? {} : { remindAt } },
  });
  return fakeSaved({
    list: vi.fn((_org: string, tab: SavedTab) =>
      Promise.resolve(page(tab === 'saved' ? items : items.filter((entry) => entry.remindAt !== undefined))),
    ),
    save: vi.fn((_org: string, messageId: string, remindAt?: string | null) => {
      items = items.map((entry) =>
        entry.message.id !== messageId || remindAt === undefined
          ? entry
          : withReminder(entry, remindAt ?? undefined),
      );
      const own = items.find((entry) => entry.message.id === messageId);
      return Promise.resolve({
        messageId,
        ...(own?.remindAt === undefined ? {} : { remindAt: own.remindAt }),
      });
    }),
    unsave: vi.fn((_org: string, messageId: string) => {
      items = items.filter((entry) => entry.message.id !== messageId);
      return Promise.resolve();
    }),
    ...overrides,
  });
}

describe('SavedView', () => {
  it('View_ByDefault_ListsTheSavedMessagesWithAuthorConversationAndText', async () => {
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1), item(2)])], reminders: [] }) }));

    const [first, second] = await screen.findAllByTitle('Go to message');
    expect(first).toHaveTextContent('general');
    expect(first).toHaveTextContent('saved text 1');
    expect(second).toHaveTextContent('Zeynep Arslan');
    expect(second).toHaveTextContent('saved text 2');
    expect(screen.getByRole('tab', { name: 'Saved', selected: true })).toBeInTheDocument();
  });

  it('View_WhenNothingIsSaved_SaysSo', async () => {
    renderView(fakeSaved());

    expect(await screen.findByText('You have not saved any messages yet.')).toBeInTheDocument();
  });

  it('Tabs_OpeningReminders_AsksForThatTabAndShowsTheReminderTime', async () => {
    const list = byTab({
      saved: [page([item(1)])],
      reminders: [page([item(2, { remindAt: REMIND }, { remindAt: REMIND })])],
    });
    renderView(fakeSaved({ list }));
    await screen.findByText('saved text 1');

    fireEvent.click(screen.getByRole('tab', { name: 'Reminders' }));

    expect(await screen.findByText('saved text 2')).toBeInTheDocument();
    expect(screen.queryByText('saved text 1')).toBeNull();
    expect(screen.getByText(/^Reminder /)).toBeInTheDocument();
    expect(list.mock.calls.map((call) => call[1])).toEqual(['saved', 'reminders']);
  });

  it('Tabs_WithTheArrowKeys_MoveBetweenTheTabs', async () => {
    renderView(fakeSaved());
    await screen.findByText('You have not saved any messages yet.');

    const tab = screen.getByRole('tab', { name: 'Saved' });
    tab.focus();
    fireEvent.keyDown(tab, { key: 'ArrowRight' });

    expect(screen.getByRole('tab', { name: 'Reminders', selected: true })).toHaveFocus();
    expect(await screen.findByText('You have no reminders.')).toBeInTheDocument();
  });

  it('Tabs_WithHomeAndEnd_MoveToTheFirstAndLastTab', async () => {
    renderView(fakeSaved());
    await screen.findByText('You have not saved any messages yet.');
    const tab = screen.getByRole('tab', { name: 'Saved' });
    tab.focus();

    fireEvent.keyDown(tab, { key: 'End' });
    expect(screen.getByRole('tab', { name: 'Reminders', selected: true })).toHaveFocus();
    fireEvent.keyDown(screen.getByRole('tab', { name: 'Reminders' }), { key: 'Home' });

    expect(screen.getByRole('tab', { name: 'Saved', selected: true })).toHaveFocus();
  });

  it('View_WhenTheCellHasSavedItemsOff_RemembersItForTheOrganization', async () => {
    const list = vi.fn(() => Promise.reject(new ApiError(404, 'messaging.saved_items_unavailable')));
    const { queryClient } = renderView(fakeSaved({ list }));
    await screen.findByText('Saved messages are not available right now.');

    await waitFor(() => {
      expect(queryClient.getQueryData(savedUnavailableKey(ORG))).toBe(true);
    });
  });

  it('Paging_WhenTheEndIsReached_ReadsTheNextPageWithItsCursor', async () => {
    const many = Array.from({ length: 6 }, (_unused, at) => item(at + 1));
    const list = byTab({ saved: [page(many, '1'), page([item(7), item(8)])], reminders: [] });
    renderView(fakeSaved({ list }));
    await screen.findByText('saved text 1');

    const area = document.querySelector<HTMLElement>('.bm-saved__scroll');
    if (!area) throw new Error('no list');
    area.scrollTop = 600;
    fireEvent.scroll(area);

    await waitFor(() => {
      expect(list.mock.calls.map((call) => call[2])).toEqual([undefined, '1']);
    });
    expect(list.mock.calls.at(-1)?.[1]).toBe('saved');
  });

  it('Open_PressingAMessage_GoesToIt', async () => {
    const onOpen = vi.fn<(opened: SavedItem) => void>();
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1)])], reminders: [] }) }), { onOpen });

    fireEvent.click((await screen.findAllByTitle('Go to message'))[0] as HTMLElement);

    expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ conversationId: GENERAL.id }));
    expect(onOpen.mock.calls[0]?.[0].message.id).toBe('m-1');
  });

  it('Remove_PressingTheButton_TakesTheItemOutAtOnceAndAsksTheServer', async () => {
    const saved = serverWith([item(1), item(2)]);
    renderView(saved);
    await screen.findByText('saved text 1');

    fireEvent.click(screen.getByRole('button', { name: 'Remove from saved: Veli Yilmaz' }));

    await waitFor(() => {
      expect(screen.queryByText('saved text 1')).toBeNull();
    });
    expect(saved.unsave).toHaveBeenCalledWith(ORG, 'm-1');
    expect(screen.getByText('saved text 2')).toBeInTheDocument();
  });

  it('Remove_WhenTheServerRefuses_ShowsTheMessageAgainWithAnExplanation', async () => {
    const unsave = vi.fn(() => Promise.reject(new ApiError(429, 'messaging.rate_limited')));
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1)])], reminders: [] }), unsave }));

    fireEvent.click(await screen.findByRole('button', { name: 'Remove from saved: Veli Yilmaz' }));

    expect(await screen.findByText('Too many changes. Try again in a minute.')).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.getByText('saved text 1')).toBeInTheDocument();
    });
  });

  it('Reminder_ChoosingAPreset_SendsATimeWithAZoneAndShowsIt', async () => {
    const saved = serverWith([item(1)]);
    renderView(saved);

    fireEvent.click(await screen.findByRole('button', { name: /Options for the saved message/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'In 1 hour' }));

    await waitFor(() => {
      expect(saved.save).toHaveBeenCalledTimes(1);
    });
    const [, , remindAt] = vi.mocked(saved.save).mock.calls[0] ?? [];
    expect(remindAt).toMatch(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:00Z$/);
    expect(await screen.findByText(/^Reminder /)).toBeInTheDocument();
  });

  it('Reminder_Clearing_SendsNullAndKeepsTheMessage', async () => {
    const saved = serverWith([item(1, { remindAt: REMIND }, { remindAt: REMIND })]);
    renderView(saved);

    fireEvent.click(await screen.findByRole('button', { name: /Options for the saved message/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Clear reminder' }));

    await waitFor(() => {
      expect(saved.save).toHaveBeenCalledWith(ORG, 'm-1', null);
    });
    expect(screen.getByText('saved text 1')).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByText(/^Reminder /)).toBeNull();
    });
  });

  it('Reminder_CustomTime_OutsideTheRange_IsRefusedInTheDialog', async () => {
    const save = vi.fn();
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1)])], reminders: [] }), save }));

    fireEvent.click(await screen.findByRole('button', { name: /Options for the saved message/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Custom time…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Remind me about this message' });
    fireEvent.change(within(dialog).getByLabelText('Date'), { target: { value: '2020-01-01' } });
    fireEvent.change(within(dialog).getByLabelText('Time'), { target: { value: '09:00' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Set reminder' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'Choose a time at least 1 minute from now.',
    );
    expect(save).not.toHaveBeenCalled();
  });

  it('Reminder_CustomTime_WithinTheRange_IsSentWithAZone', async () => {
    const save = vi.fn((_org: string, messageId: string, remindAt?: string | null) =>
      Promise.resolve({ messageId, ...(typeof remindAt === 'string' ? { remindAt } : {}) }),
    );
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1)])], reminders: [] }), save }));

    fireEvent.click(await screen.findByRole('button', { name: /Options for the saved message/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Custom time…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Remind me about this message' });
    const inThreeDays = new Date(Date.now() + 3 * 86_400_000);
    const day = `${String(inThreeDays.getFullYear())}-${String(inThreeDays.getMonth() + 1).padStart(2, '0')}-${String(inThreeDays.getDate()).padStart(2, '0')}`;
    fireEvent.change(within(dialog).getByLabelText('Date'), { target: { value: day } });
    fireEvent.change(within(dialog).getByLabelText('Time'), { target: { value: '09:30' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Set reminder' }));

    await waitFor(() => {
      expect(save).toHaveBeenCalledTimes(1);
    });
    expect(save.mock.calls[0]?.[2]).toMatch(/Z$/);
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
  });

  it('View_WhenTheCellHasSavedItemsOff_SaysItIsNotAvailable', async () => {
    const list = vi.fn(() => Promise.reject(new ApiError(404, 'messaging.saved_items_unavailable')));
    renderView(fakeSaved({ list }));

    expect(await screen.findByText('Saved messages are not available right now.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Try again' })).toBeNull();
  });

  it('View_WhenTheListFails_OffersToTryAgain', async () => {
    const list = vi
      .fn<SavedApi['list']>()
      .mockRejectedValueOnce(new ApiError(500, 'internal'))
      .mockResolvedValue(page([item(1)]));
    renderView(fakeSaved({ list }));

    fireEvent.click(await screen.findByRole('button', { name: 'Try again' }));

    expect(await screen.findByText('saved text 1')).toBeInTheDocument();
  });

  it('View_InTurkish_UsesTheDesignTexts', async () => {
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1)])], reminders: [] }) }), { locale: 'tr' });
    await screen.findByText('saved text 1');

    expect(screen.getByRole('tab', { name: 'Kaydedilenler' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Hatırlatıcılar' })).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /için seçenekler/ }));
    expect(await screen.findByRole('menuitem', { name: '20 dakika sonra' })).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Yarın 09:00' })).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Gelecek hafta' })).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Özel zaman…' })).toBeInTheDocument();
  });

  it('Accessibility_TheViewAndItsMenu_HaveNoAxeViolations', async () => {
    const { container } = renderView(
      fakeSaved({ list: byTab({ saved: [page([item(1), item(2)])], reminders: [] }) }),
    );
    await screen.findByText('saved text 1');
    const rules = { 'color-contrast': { enabled: false }, region: { enabled: false } };

    expect((await axe.run(container, { rules })).violations).toEqual([]);

    fireEvent.click(
      screen.getAllByRole('button', { name: /Options for the saved message/ })[0] as HTMLElement,
    );
    await screen.findByRole('menu');
    expect((await axe.run(document.body, { rules })).violations).toEqual([]);
  });

  it('Accessibility_TheCustomTimeDialog_HasNoAxeViolations', async () => {
    renderView(fakeSaved({ list: byTab({ saved: [page([item(1)])], reminders: [] }) }));
    fireEvent.click(await screen.findByRole('button', { name: /Options for the saved message/ }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Custom time…' }));
    const dialog = await screen.findByRole('dialog');

    const results = await axe.run(dialog, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } },
    });

    expect(results.violations).toEqual([]);
  });
});
