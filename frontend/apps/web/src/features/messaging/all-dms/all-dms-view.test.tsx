import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import { ApiError } from '@/shared/http';
import type { Channel, ConversationPage, MessagingApi } from '../api';
import { AllDmsView } from './all-dms-view';
import { SEARCH_DEBOUNCE_MS } from './list';

const flags = vi.hoisted(() => ({ readState: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      get readStateEnabled() {
        return flags.readState;
      },
    },
  };
});

const OWN_ID = 'a-own';
const NAMES = new Map([
  [OWN_ID, 'Alice Example'],
  ['a-veli', 'Veli Yılmaz'],
  ['a-zeynep', 'Zeynep Arslan'],
  ['a-mert', 'Mert Şahin'],
]);

const prefs = (extra: Partial<NonNullable<Channel['prefs']>> = {}) => ({
  starred: false,
  muted: false,
  mutedUntil: null,
  hidden: false,
  sectionId: null,
  ...extra,
});
const dm = (id: string, person: string, extra: Partial<Channel> = {}): Channel => ({
  id,
  name: '',
  kind: 'dm',
  createdAt: '2026-11-20T09:00:00Z',
  participantAccountIds: [person],
  prefs: prefs(),
  ...extra,
});
const group = (id: string, extra: Partial<Channel> = {}): Channel => ({
  id,
  name: '',
  kind: 'group_dm',
  createdAt: '2026-11-20T09:00:00Z',
  participantAccountIds: ['a-veli', 'a-zeynep'],
  prefs: prefs(),
  ...extra,
});
const page = (conversations: Channel[], next: string | null = null): ConversationPage => ({
  conversations,
  next,
});

const VELI = dm('c-veli', 'a-veli', { prefs: prefs({ starred: true }) });
const ZEYNEP = dm('c-zeynep', 'a-zeynep', { readState: { lastReadSeq: 1, version: 1, unreadCount: 3 } });
const MERT = dm('c-mert', 'a-mert', { prefs: prefs({ muted: true, mutedUntil: 'forever' }) });
const GROUP = group('c-group');

beforeAll(() => {
  // jsdom has no layout: the scroll area is 400 px tall and a row 56 px.
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-alldms__scroll') ? 400 : 56;
      },
    },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: {
      configurable: true,
      get: function (this: HTMLElement) {
        return this.classList.contains('bm-alldms__scroll') ? 400 : 0;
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

const tops = new WeakMap<Element, number>();
/** Scrolls the list to an offset, as the person's wheel would. */
function scrollTo(offset: number) {
  const area = document.querySelector<HTMLElement>('.bm-alldms__scroll');
  if (!area) throw new Error('no list');
  area.scrollTop = offset;
  fireEvent.scroll(area);
  return area;
}

beforeEach(() => {
  flags.readState = true;
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

type ListFn = MessagingApi['listConversations'];

function renderView(
  listConversations: ListFn,
  props: { onOpen?: (conversation: Channel) => void; onNeedNames?: () => void; locale?: 'en' | 'tr' } = {},
) {
  const api = { listConversations } as unknown as MessagingApi;
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const locale = props.locale ?? 'en';
  const view = render(
    <LocaleProvider locale={locale}>
      <QueryClientProvider client={queryClient}>
        <AllDmsView
          api={api}
          orgId="org-1"
          locale={locale}
          titleOf={(conversation) =>
            (conversation.participantAccountIds ?? []).map((id) => NAMES.get(id) ?? '?').join(', ')
          }
          ownAccountId={OWN_ID}
          authorName={(id) => NAMES.get(id)}
          isNameKnown={(id) => NAMES.has(id)}
          onNeedNames={props.onNeedNames ?? vi.fn()}
          onOpen={props.onOpen ?? vi.fn()}
          onNew={vi.fn()}
        />
      </QueryClientProvider>
    </LocaleProvider>,
  );
  return { ...view, queryClient };
}

const listOf = (...conversations: Channel[]) => vi.fn<ListFn>(() => Promise.resolve(page(conversations)));
const lastOptions = (list: ReturnType<typeof listOf>) => list.mock.calls.at(-1)?.[3];

describe('AllDmsView', () => {
  it('Render_WithDirectMessages_ShowsNamesStarMuteAndUnreadCount', async () => {
    renderView(listOf(VELI, ZEYNEP, MERT, GROUP));
    const veli = await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    expect(within(veli).getByRole('img', { name: 'Starred' })).toBeTruthy();
    expect(within(screen.getByRole('button', { name: /^Zeynep Arslan/ })).getByText('3')).toBeTruthy();
    const mert = screen.getByRole('button', { name: /^Mert Şahin/ });
    expect(within(mert).getByRole('img', { name: 'Muted' })).toBeTruthy();
    expect(mert.className).toContain('--muted');
    const groupRow = screen.getByRole('button', { name: /^Group message, 3 people/ });
    expect(groupRow.textContent).toContain('Veli Yılmaz, Zeynep Arslan');
  });

  it('Preview_OwnOthersInGroupAndPlainDm_FollowsTheDesign', async () => {
    const now = new Date();
    renderView(
      listOf(
        dm('c-veli', 'a-veli', {
          lastMessageAt: now.toISOString(),
          preview: { messageId: 'm1', authorAccountId: OWN_ID, text: 'Tamam, gönderiyorum.' },
        }),
        dm('c-mert', 'a-mert', {
          preview: { messageId: 'm2', authorAccountId: 'a-mert', text: 'Toplantı notlarını paylaştım' },
        }),
        group('c-group', {
          preview: { messageId: 'm3', authorAccountId: 'a-zeynep', text: 'Öğle yemeği 12:30 mu?' },
        }),
        dm('c-none', 'a-zeynep'),
      ),
    );
    const veli = await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    expect(veli.textContent).toContain('You: Tamam, gönderiyorum.');
    expect(screen.getByRole('button', { name: /^Mert Şahin/ }).textContent).toContain(
      'Toplantı notlarını paylaştım',
    );
    expect(screen.getByRole('button', { name: /^Mert Şahin/ }).textContent).not.toContain('Mert: ');
    expect(screen.getByRole('button', { name: /^Group message/ }).textContent).toContain(
      'Zeynep: Öğle yemeği 12:30 mu?',
    );
    expect(screen.getByRole('button', { name: /^Zeynep Arslan/ }).querySelector('time')).toBeNull();
  });

  it('Preview_InTurkish_UsesSenForTheOwnMessage', async () => {
    renderView(
      listOf(
        dm('c-veli', 'a-veli', {
          preview: { messageId: 'm1', authorAccountId: OWN_ID, text: 'Teşekkürler!' },
        }),
      ),
      { locale: 'tr' },
    );
    expect((await screen.findByRole('button', { name: /^Veli Yılmaz/ })).textContent).toContain(
      'Sen: Teşekkürler!',
    );
  });

  it('Time_TodayShowsTheTimeAndAnotherDayTheDate', async () => {
    const now = new Date();
    const old = new Date(now.getFullYear() - 1, 9, 12, 10, 0);
    renderView(
      listOf(
        dm('c-veli', 'a-veli', { lastMessageAt: now.toISOString() }),
        dm('c-mert', 'a-mert', { lastMessageAt: old.toISOString() }),
      ),
    );
    const veli = await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    const time = veli.querySelector('time');
    expect(time?.getAttribute('datetime')).toBe(now.toISOString());
    expect(time?.textContent).toMatch(/^\d{1,2}:\d{2}\s?(AM|PM)$/);
    expect(screen.getByRole('button', { name: /^Mert Şahin/ }).querySelector('time')?.textContent).toBe(
      `Oct 12, ${String(old.getFullYear())}`,
    );
  });

  it('Render_InTurkish_ShowsDesignTexts', async () => {
    renderView(listOf(VELI), { locale: 'tr' });
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    const chips = within(screen.getByRole('group', { name: 'Filtre' }));
    for (const name of ['Tümü', 'Okunmamış', 'Gruplar', 'Kişiler', 'Yıldızlı', 'Sessizde']) {
      expect(chips.getByRole('button', { name })).toBeTruthy();
    }
    expect(screen.getByRole('heading', { name: 'Doğrudan mesajlar' })).toBeTruthy();
    expect(screen.getByRole('img', { name: 'Yıldızlı' })).toBeTruthy();
  });

  it('Filters_EachChip_AsksTheServerForItsFilter', async () => {
    const list = listOf(VELI);
    renderView(list);
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    expect(lastOptions(list)).toEqual({ kind: 'direct' });
    const cases = [
      ['Unread', 'unread'],
      ['Groups', 'groups'],
      ['People', 'people'],
      ['Starred', 'starred'],
      ['Muted', 'muted'],
    ] as const;
    for (const [label, filter] of cases) {
      fireEvent.click(screen.getByRole('button', { name: label }));
      await waitFor(() => {
        expect(lastOptions(list)).toEqual({ kind: 'direct', filter });
      });
      expect(screen.getByRole('button', { name: label }).getAttribute('aria-pressed')).toBe('true');
    }
    // The plain list was read before: it comes back from the cache without another request.
    const calls = list.mock.calls.length;
    fireEvent.click(screen.getByRole('button', { name: 'All' }));
    expect(screen.getByRole('button', { name: 'All' }).getAttribute('aria-pressed')).toBe('true');
    expect(list.mock.calls.length).toBe(calls);
  });

  it('Search_TypedText_IsSentOnceAfterThePauseTrimmed', async () => {
    const list = listOf(VELI);
    renderView(list);
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const box = screen.getByRole('searchbox', { name: 'Search people or groups' });
    fireEvent.change(box, { target: { value: ' ve' } });
    fireEvent.change(box, { target: { value: ' vel ' } });
    const callsBefore = list.mock.calls.length;
    await act(async () => {
      await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS - 50);
    });
    expect(list.mock.calls.length).toBe(callsBefore);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(100);
    });
    await waitFor(() => {
      expect(lastOptions(list)).toEqual({ kind: 'direct', q: 'vel' });
    });
    expect(list.mock.calls.length).toBe(callsBefore + 1);
  });

  it('Search_LimitsTheTextToTheServersMaximum', () => {
    renderView(listOf(VELI));
    expect(screen.getByRole('searchbox').getAttribute('maxlength')).toBe('100');
  });

  it('Search_Cleared_ShowsThePlainListAtOnce', async () => {
    const list = vi.fn<ListFn>((_org, _after, _signal, options) =>
      Promise.resolve(page([options?.q === undefined ? VELI : ZEYNEP])),
    );
    renderView(list);
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const box = screen.getByRole('searchbox');
    fireEvent.change(box, { target: { value: 'vel' } });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS + 10);
    });
    await screen.findByRole('button', { name: /^Zeynep Arslan/ });
    fireEvent.change(box, { target: { value: '   ' } });
    expect(await screen.findByRole('button', { name: /^Veli Yılmaz/ })).toBeTruthy();
  });

  it('Search_SlowOlderAnswer_NeverReplacesTheNewerOne', async () => {
    let releaseOld: (value: ConversationPage) => void = () => undefined;
    const signals: (AbortSignal | undefined)[] = [];
    const list = vi.fn<ListFn>((_org, _after, signal, options) => {
      signals.push(signal);
      if (options?.q === 've') {
        return new Promise<ConversationPage>((resolve) => {
          releaseOld = resolve;
        });
      }
      return Promise.resolve(page(options?.q === 'vel' ? [VELI] : [ZEYNEP]));
    });
    renderView(list);
    await screen.findByRole('button', { name: /^Zeynep Arslan/ });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const box = screen.getByRole('searchbox');
    fireEvent.change(box, { target: { value: 've' } });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS + 10);
    });
    fireEvent.change(box, { target: { value: 'vel' } });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS + 10);
    });
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    // The request for "ve" was cancelled, and its late answer changes nothing.
    expect(signals[1]?.aborted).toBe(true);
    await act(async () => {
      releaseOld(page([ZEYNEP]));
      await Promise.resolve();
    });
    expect(screen.getByRole('button', { name: /^Veli Yılmaz/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /^Zeynep Arslan/ })).toBeNull();
  });

  it('Paging_ReachingTheEnd_AsksForTheNextPageWithTheCursor', async () => {
    const list = vi.fn<ListFn>((_org, after) =>
      Promise.resolve(after === 'cursor-1' ? page([MERT]) : page([VELI, ZEYNEP], 'cursor-1')),
    );
    renderView(list);
    await screen.findByRole('button', { name: /^Mert Şahin/ });
    expect(list.mock.calls.map((call) => call[1])).toEqual([undefined, 'cursor-1']);
  });

  it('Empty_NoConversations_SaysSo', async () => {
    renderView(listOf());
    expect(await screen.findByText("You don't have any direct messages yet.")).toBeTruthy();
  });

  it('Empty_WithFilter_SaysNothingMatches', async () => {
    const list = listOf(VELI);
    renderView(list);
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    list.mockImplementation(() => Promise.resolve(page([])));
    fireEvent.click(screen.getByRole('button', { name: 'Muted' }));
    expect(await screen.findByText('No conversations match.')).toBeTruthy();
  });

  it('Open_PressingARow_OpensThatConversation', async () => {
    const onOpen = vi.fn();
    renderView(listOf(VELI, ZEYNEP), { onOpen });
    fireEvent.click(await screen.findByRole('button', { name: /^Zeynep Arslan/ }));
    expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ id: 'c-zeynep' }));
  });

  it('Names_UnknownParticipant_AsksForMoreNames', async () => {
    const onNeedNames = vi.fn();
    renderView(listOf(dm('c-x', 'a-unknown')), { onNeedNames });
    await waitFor(() => {
      expect(onNeedNames).toHaveBeenCalled();
    });
  });

  it('Unread_ServerSaysUnavailable_HidesTheChipAndShowsThePlainList', async () => {
    const list = vi.fn<ListFn>((_org, _after, _signal, options) =>
      options?.filter === 'unread'
        ? Promise.reject(new ApiError(400, 'messaging.filter_invalid', undefined, 'unread_unavailable'))
        : Promise.resolve(page([VELI])),
    );
    renderView(list);
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    fireEvent.click(screen.getByRole('button', { name: 'Unread' }));
    await waitFor(() => {
      expect(screen.queryByRole('button', { name: 'Unread' })).toBeNull();
    });
    expect(await screen.findByRole('button', { name: /^Veli Yılmaz/ })).toBeTruthy();
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByRole('button', { name: 'All' }).getAttribute('aria-pressed')).toBe('true');
  });

  it('Unread_ReadStateFlagOff_HasNoUnreadChip', async () => {
    flags.readState = false;
    renderView(listOf(VELI));
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    expect(screen.queryByRole('button', { name: 'Unread' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Groups' })).toBeTruthy();
  });

  it('Errors_RateLimited_ShowsTheWaitAndRetries', async () => {
    const list = vi
      .fn<ListFn>()
      .mockRejectedValueOnce(new ApiError(429, 'messaging.rate_limited', 120))
      .mockResolvedValue(page([VELI]));
    renderView(list);
    expect((await screen.findByRole('alert')).textContent).toContain('2 minutes');
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByRole('button', { name: /^Veli Yılmaz/ })).toBeTruthy();
  });

  it('Errors_OtherFailure_ShowsTheLoadFailedText', async () => {
    renderView(vi.fn<ListFn>(() => Promise.reject(new ApiError(500, 'server_error'))));
    expect((await screen.findByRole('alert')).textContent).toBe("Couldn't load your conversations.");
  });

  /** Twenty DMs per page; the preview says which version of the data and which page a row came from. */
  const manyPages = (state: { version: number }, failSecond?: () => boolean) => {
    const signals: (AbortSignal | undefined)[] = [];
    const list = vi.fn<ListFn>((_org, after, signal) => {
      signals.push(signal);
      const second = after === 'p2';
      if (second && failSecond?.()) return Promise.reject(new ApiError(500, 'server_error'));
      return Promise.resolve(
        page(
          Array.from({ length: 20 }, (_, index) =>
            dm(`c-${second ? 'b' : 'a'}${String(index)}`, 'a-veli', {
              preview: {
                messageId: 'm',
                authorAccountId: 'a-veli',
                text: `v${String(state.version)} ${second ? 'p2' : 'p1'} ${String(index)}`,
              },
            }),
          ),
          second ? null : 'p2',
        ),
      );
    });
    return { list, signals };
  };
  const shown = () => document.querySelector('.bm-alldms__scroll')?.textContent ?? '';
  const SCOPE = ['orgs', 'org-1', 'all-dms'];

  it('Refresh_ScrolledDeepThroughTwoPages_ReadsBothPagesInPlaceAndKeepsThePosition', async () => {
    const state = { version: 1 };
    const { list, signals } = manyPages(state);
    const { queryClient } = renderView(list);
    await waitFor(() => {
      expect(shown()).toContain('v1 p1 0');
    });
    scrollTo(700);
    await waitFor(() => {
      expect(list.mock.calls.length).toBe(2);
    });
    const area = scrollTo(1300);
    await waitFor(() => {
      expect(shown()).toContain('v1 p2');
    });
    state.version = 2;
    await act(async () => {
      await queryClient.invalidateQueries({ queryKey: SCOPE });
    });
    await waitFor(() => {
      expect(shown()).toContain('v2 p2');
    });
    expect(shown()).not.toContain('v1 p2');
    expect(area.scrollTop).toBe(1300);
    // Both pages were read again, first page first, and nothing was cancelled by a next-page read.
    expect(list.mock.calls.map((call) => call[1])).toEqual([undefined, 'p2', undefined, 'p2']);
    expect(signals.every((signal) => signal?.aborted !== true)).toBe(true);
  });

  it('Scroll_NewFilter_StartsAtTheTop', async () => {
    const { list } = manyPages({ version: 1 });
    renderView(list);
    await waitFor(() => {
      expect(shown()).toContain('v1 p1 0');
    });
    const area = scrollTo(700);
    expect(area.scrollTop).toBe(700);
    fireEvent.click(screen.getByRole('button', { name: 'Groups' }));
    await waitFor(() => {
      expect(area.scrollTop).toBe(0);
    });
  });

  it('Search_ClearedThenTypedAgain_NeverShowsTheOldSearchWhileWaiting', async () => {
    const list = vi.fn<ListFn>((_org, _after, _signal, options) =>
      Promise.resolve(page([options?.q === 'vel' ? ZEYNEP : VELI])),
    );
    renderView(list);
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const box = screen.getByRole('searchbox');
    fireEvent.change(box, { target: { value: 'vel' } });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS + 10);
    });
    await screen.findByRole('button', { name: /^Zeynep Arslan/ });
    fireEvent.change(box, { target: { value: '' } });
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    // Typing again: until the pause is over the plain list stays, and "vel" is not asked for again.
    const calls = list.mock.calls.length;
    fireEvent.change(box, { target: { value: 'v' } });
    expect(screen.getByRole('button', { name: /^Veli Yılmaz/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /^Zeynep Arslan/ })).toBeNull();
    expect(list.mock.calls.length).toBe(calls);
  });

  it('Errors_FailedRefresh_TryAgainReadsTheListAgainNotTheNextPage', async () => {
    const state = { version: 1 };
    const { list } = manyPages(state);
    const { queryClient } = renderView(list);
    await waitFor(() => {
      expect(shown()).toContain('v1 p1 0');
    });
    list.mockRejectedValueOnce(new ApiError(500, 'server_error'));
    await act(async () => {
      await queryClient.invalidateQueries({ queryKey: SCOPE });
    });
    expect(await screen.findByRole('alert')).toBeTruthy();
    // The list stays on screen, and no next page is read on its own meanwhile.
    expect(shown()).toContain('v1 p1 0');
    expect(list.mock.calls.map((call) => call[1])).toEqual([undefined, undefined]);
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => {
      expect(screen.queryByRole('alert')).toBeNull();
    });
    expect(list.mock.calls.map((call) => call[1])).toEqual([undefined, undefined, undefined]);
  });

  it('Errors_FailedNextPage_TryAgainAsksForThatPageOnly', async () => {
    let failing = true;
    const { list } = manyPages({ version: 1 }, () => failing);
    renderView(list);
    await waitFor(() => {
      expect(shown()).toContain('v1 p1 0');
    });
    scrollTo(700);
    expect(await screen.findByRole('alert')).toBeTruthy();
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(list.mock.calls.map((call) => call[1])).toEqual([undefined, 'p2']);
    failing = false;
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => {
      expect(screen.queryByRole('alert')).toBeNull();
    });
    expect(list.mock.calls.map((call) => call[1])).toEqual([undefined, 'p2', 'p2']);
  });

  it('Accessibility_TheScreen_HasNoAxeViolations', async () => {
    const { container } = renderView(listOf(VELI, ZEYNEP, MERT, GROUP));
    await screen.findByRole('button', { name: /^Veli Yılmaz/ });
    const results = await axe.run(container, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } },
    });
    expect(results.violations).toEqual([]);
  });
});
