import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import type { Channel, MessagingApi } from '../api';
import { conversationsKey, type ConversationPages } from '../queries';
import {
  mutedUntilFor,
  positionBetween,
  tomorrowNineLocal,
  useSidebarActions,
  type SidebarActions,
} from './sidebar-actions';
import { prefsOf, readSections, sectionsKey, setPrefs, writeSections } from './sidebar-cache';
import {
  DEFAULT_PREFS,
  defaultSections,
  type SidebarApi,
  type SidebarPrefs,
  type SidebarSection,
} from './types';

const ORG = 'org-1';
const section = (id: string, position: number, extra: Partial<SidebarSection> = {}): SidebarSection => ({
  id,
  kind: 'custom',
  name: id,
  position,
  collapsed: false,
  show: 'all',
  sort: 'recent',
  maxItems: null,
  ...extra,
});
const channel = (id: string, prefs: Partial<SidebarPrefs> = {}): Channel => ({
  id,
  name: id,
  createdAt: '2026-11-20T09:00:00Z',
  kind: 'public_channel',
  prefs: { ...DEFAULT_PREFS, ...prefs },
});

function setup(sections: SidebarSection[], conversations: Channel[], sidebar: Partial<SidebarApi> = {}) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  queryClient.setQueryData<ConversationPages>(conversationsKey(ORG), {
    pages: [{ conversations, next: null }],
    pageParams: [undefined],
  });
  writeSections(queryClient, ORG, () => sections);
  const api = {
    sidebar: {
      listSections: vi.fn(() => Promise.resolve([])),
      createSection: vi.fn(),
      updateSection: vi.fn(),
      deleteSection: vi.fn(() => Promise.resolve()),
      putPrefs: vi.fn(),
      ...sidebar,
    },
  } as unknown as MessagingApi;
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  const hook = renderHook(() => useSidebarActions(api, ORG), { wrapper });
  return { queryClient, hook, api: api.sidebar as SidebarApi };
}

const names = (queryClient: QueryClient) => readSections(queryClient, ORG).map(({ id }) => id);
const act2 = async (
  run: (actions: SidebarActions) => Promise<unknown> | undefined,
  hook: ReturnType<typeof setup>['hook'],
) => {
  await act(async () => {
    await run(hook.result.current.actions);
  });
};

describe('positionBetween', () => {
  it('PositionBetween_WithTwoNeighbors_IsTheirAverage', () => {
    expect(positionBetween(section('a', 1), section('b', 2))).toBe(1.5);
  });

  it('PositionBetween_WithNeighborsCloserThanTheGap_AsksForARenumber', () => {
    expect(positionBetween(section('a', 1), section('b', 1.0000001))).toBeUndefined();
  });

  it('PositionBetween_AtTheEnds_StepsOneAwayFromTheOnlyNeighbor', () => {
    expect(positionBetween(section('a', 4), undefined)).toBe(5);
    expect(positionBetween(undefined, section('b', 4))).toBe(3);
  });
});

describe('mutedUntilFor', () => {
  it('MutedUntilFor_AnHour_IsAnIsoTimeWithAZoneAtWholeMinutes', () => {
    expect(mutedUntilFor('hour', new Date('2026-12-05T10:00:30.500Z'))).toBe('2026-12-05T11:00:00Z');
  });

  it('MutedUntilFor_Forever_IsTheWordTheServerTakes', () => {
    expect(mutedUntilFor('forever', new Date())).toBe('forever');
  });

  it('TomorrowNineLocal_LateAtNight_IsNineOnTheNextCalendarDay', () => {
    const end = tomorrowNineLocal(new Date(2026, 11, 31, 23, 30));

    expect([end.getFullYear(), end.getMonth(), end.getDate(), end.getHours(), end.getMinutes()]).toEqual([
      2027, 0, 1, 9, 0,
    ]);
  });
});

describe('Section changes', () => {
  it('CreateSection_WhileTheServerAnswers_ShowsItAtOnceAndKeepsTheServersVersion', async () => {
    let finish: (value: SidebarSection) => void = () => undefined;
    const createSection = vi.fn(() => new Promise<SidebarSection>((resolve) => (finish = resolve)));
    const { queryClient, hook } = setup(defaultSections(), [], { createSection });

    let done: Promise<boolean> | undefined;
    act(() => {
      done = hook.result.current.actions.createSection('Atlas');
    });

    expect(readSections(queryClient, ORG).at(-1)?.name).toBe('Atlas');
    expect(readSections(queryClient, ORG).at(-1)?.id.startsWith('pending-')).toBe(true);
    await act(async () => {
      finish(section('s-1', 2, { name: 'Atlas' }));
      await done;
    });
    expect(names(queryClient)).toEqual(['channels', 'dms', 's-1']);
  });

  it('CreateSection_WhenTheServerRefuses_RemovesItAndReportsTheError', async () => {
    const error = new ApiError(409, 'messaging.section_limit');
    const { queryClient, hook } = setup(defaultSections(), [], {
      createSection: () => Promise.reject(error),
    });

    await act2((actions) => actions.createSection('Atlas'), hook);

    expect(names(queryClient)).toEqual(['channels', 'dms']);
    expect(hook.result.current.error).toBe(error);
  });

  it('RenameSection_WhenTheServerRefuses_PutsTheOldNameBack', async () => {
    const { queryClient, hook } = setup([...defaultSections(), section('s-1', 2, { name: 'Old' })], [], {
      updateSection: () => Promise.reject(new ApiError(400, 'messaging.section_invalid', undefined, 'name')),
    });

    await act2((actions) => actions.renameSection('s-1', 'New'), hook);

    expect(readSections(queryClient, ORG).find(({ id }) => id === 's-1')?.name).toBe('Old');
  });

  it('DeleteSection_ReleasesItsConversationsAtOnce', async () => {
    const { queryClient, hook, api } = setup(
      [...defaultSections(), section('s-1', 2)],
      [channel('a', { sectionId: 's-1' }), channel('b')],
    );

    await act2((actions) => {
      actions.deleteSection('s-1');
    }, hook);

    expect(names(queryClient)).toEqual(['channels', 'dms']);
    expect(prefsOf(queryClient, ORG, 'a')?.sectionId).toBeNull();
    expect(api.deleteSection).toHaveBeenCalledWith(ORG, 's-1');
  });

  it('DeleteSection_WhenTheServerRefuses_BringsBackTheSectionAndItsConversations', async () => {
    const { queryClient, hook } = setup(
      [...defaultSections(), section('s-1', 2)],
      [channel('a', { sectionId: 's-1' })],
      { deleteSection: () => Promise.reject(new ApiError(500, 'x')) },
    );

    await act2((actions) => {
      actions.deleteSection('s-1');
    }, hook);

    await waitFor(() => {
      expect(names(queryClient)).toContain('s-1');
    });
    expect(prefsOf(queryClient, ORG, 'a')?.sectionId).toBe('s-1');
  });

  it('DeleteSection_OnABuiltInSection_DoesNothing', async () => {
    const { queryClient, hook, api } = setup(defaultSections(), []);

    await act2((actions) => {
      actions.deleteSection('dms');
    }, hook);

    expect(api.deleteSection).not.toHaveBeenCalled();
    expect(names(queryClient)).toEqual(['channels', 'dms']);
  });

  it('MoveSection_BetweenFarNeighbors_SendsOneRequestWithTheAverage', async () => {
    const updateSection = vi.fn((_o: string, id: string, patch: { position?: number }) =>
      Promise.resolve(section(id, patch.position ?? 0)),
    );
    const { hook } = setup([...defaultSections(), section('s-1', 2), section('s-2', 3)], [], {
      updateSection,
    });

    await act2((actions) => {
      actions.moveSection('s-2', -1);
    }, hook);

    expect(updateSection).toHaveBeenCalledTimes(1);
    expect(updateSection).toHaveBeenCalledWith(ORG, 's-2', { position: 1.5 });
  });

  it('MoveSection_BetweenNeighborsTooClose_RenumbersWithOneRequestEach', async () => {
    const updateSection = vi.fn((_o: string, id: string, patch: { position?: number }) =>
      Promise.resolve(section(id, patch.position ?? 0)),
    );
    const sections = [
      section('a', 1),
      section('b', 1.0000001),
      section('c', 1.0000002),
      section('d', 1.0000003),
    ];
    const { queryClient, hook } = setup(sections, [], { updateSection });

    await act2((actions) => {
      actions.moveSection('d', -1);
    }, hook);

    expect(updateSection).toHaveBeenCalledTimes(4);
    expect(names(queryClient)).toEqual(['a', 'b', 'd', 'c']);
    expect(readSections(queryClient, ORG).map(({ position }) => position)).toEqual([0, 1, 2, 3]);
  });

  it('CollapseAll_ExpandedSections_CollapsesEachOnce', async () => {
    const updateSection = vi.fn((_o: string, id: string) =>
      Promise.resolve(section(id, 0, { collapsed: true })),
    );
    const { hook } = setup([...defaultSections(), section('s-1', 2, { collapsed: true })], [], {
      updateSection,
    });

    await act2((actions) => {
      actions.collapseAll();
    }, hook);

    expect(updateSection.mock.calls.map((call) => call[1])).toEqual(['channels', 'dms']);
  });
});

describe('Prefs changes', () => {
  const stored = (extra: Partial<SidebarPrefs>): SidebarPrefs => ({ ...DEFAULT_PREFS, ...extra });

  it('Star_BeforeTheServerAnswers_ShowsTheStarAndKeepsTheStoredPrefs', async () => {
    const putPrefs = vi.fn(() => Promise.resolve(stored({ starred: true })));
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], { putPrefs });

    await act2((actions) => {
      actions.star('a', true);
    }, hook);

    expect(putPrefs).toHaveBeenCalledWith(ORG, 'a', { starred: true });
    await waitFor(() => {
      expect(prefsOf(queryClient, ORG, 'a')?.starred).toBe(true);
    });
  });

  it('Mute_WhenTheServerRefuses_RestoresThePrefsAndReports', async () => {
    const error = new ApiError(400, 'messaging.prefs_invalid', undefined, 'muted_until');
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], {
      putPrefs: () => Promise.reject(error),
    });

    await act2((actions) => {
      actions.mute('a', 'forever');
    }, hook);

    await waitFor(() => {
      expect(hook.result.current.error).toBe(error);
    });
    expect(prefsOf(queryClient, ORG, 'a')).toEqual(DEFAULT_PREFS);
  });

  it('Hide_RemembersTheNewestMessageNumber', async () => {
    const { queryClient, hook } = setup(defaultSections(), [{ ...channel('a'), lastMessageSeq: 7 }], {
      putPrefs: () => new Promise(() => undefined),
    });

    await act2((actions) => {
      actions.hide('a');
    }, hook);

    const item = queryClient.getQueryData<ConversationPages>(conversationsKey(ORG))?.pages[0]
      ?.conversations[0];
    expect(item?.prefs?.hidden).toBe(true);
    expect(item?.hiddenAtSeq).toBe(7);
  });

  it('MoveToSection_SendsTheSectionIdOrNull', async () => {
    const putPrefs = vi.fn((_o: string, _c: string, patch: { sectionId?: string | null }) =>
      Promise.resolve(stored({ sectionId: patch.sectionId ?? null })),
    );
    const { hook } = setup(defaultSections(), [channel('a')], { putPrefs });

    await act2((actions) => {
      actions.moveToSection('a', 's-1');
      actions.moveToSection('a', null);
    }, hook);

    expect(putPrefs.mock.calls.map((call) => call[2])).toEqual([{ sectionId: 's-1' }, { sectionId: null }]);
  });
});

describe('Out-of-order answers and undo', () => {
  const stored = (extra: Partial<SidebarPrefs>): SidebarPrefs => ({ ...DEFAULT_PREFS, ...extra });
  const deferred = <T,>() => {
    let resolve: (value: T) => void = () => undefined;
    let reject: (error: unknown) => void = () => undefined;
    const promise = new Promise<T>((ok, no) => {
      resolve = ok;
      reject = no;
    });
    return { promise, resolve, reject };
  };

  it('Star_AnOlderAnswerArrivingLate_DoesNotOverwriteTheNewerChange', async () => {
    const first = deferred<SidebarPrefs>();
    const second = deferred<SidebarPrefs>();
    const putPrefs = vi.fn().mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], { putPrefs });

    await act2((actions) => {
      actions.star('a', true);
      actions.star('a', false);
    }, hook);
    await act(async () => {
      second.resolve(stored({ starred: false }));
      first.resolve(stored({ starred: true }));
      await Promise.resolve();
    });

    expect(prefsOf(queryClient, ORG, 'a')?.starred).toBe(false);
  });

  it('Star_AnOlderRefusalArrivingLate_DoesNotUndoTheNewerChange', async () => {
    const first = deferred<SidebarPrefs>();
    const second = deferred<SidebarPrefs>();
    const putPrefs = vi.fn().mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], { putPrefs });

    await act2((actions) => {
      actions.star('a', true);
      actions.mute('a', 'forever');
    }, hook);
    await act(async () => {
      first.reject(new ApiError(400, 'messaging.prefs_invalid'));
      await Promise.resolve();
    });

    expect(prefsOf(queryClient, ORG, 'a')).toMatchObject({ starred: true, muted: true });
    await act(async () => {
      second.resolve(stored({ starred: true, muted: true, mutedUntil: 'forever' }));
      await Promise.resolve();
    });
  });

  it('RenameSection_AnOlderAnswerArrivingLate_DoesNotOverwriteTheNewerName', async () => {
    const first = deferred<SidebarSection>();
    const second = deferred<SidebarSection>();
    const updateSection = vi.fn().mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    const { queryClient, hook } = setup([...defaultSections(), section('s-1', 2)], [], { updateSection });

    await act2((actions) => {
      void actions.renameSection('s-1', 'One');
      void actions.renameSection('s-1', 'Two');
    }, hook);
    await act(async () => {
      second.resolve(section('s-1', 2, { name: 'Two' }));
      first.resolve(section('s-1', 2, { name: 'One' }));
      await Promise.resolve();
    });

    expect(readSections(queryClient, ORG).find(({ id }) => id === 's-1')?.name).toBe('Two');
  });

  it('Mute_WhenALiveChangeArrivedMeanwhile_KeepsTheLiveChangeAfterTheRefusal', async () => {
    const pending = deferred<SidebarPrefs>();
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], {
      putPrefs: () => pending.promise,
    });

    await act2((actions) => {
      actions.mute('a', 'forever');
    }, hook);
    act(() => {
      setPrefs(queryClient, ORG, 'a', stored({ starred: true }));
    });
    await act(async () => {
      pending.reject(new ApiError(500, 'x'));
      await Promise.resolve();
    });

    expect(prefsOf(queryClient, ORG, 'a')).toEqual(stored({ starred: true }));
  });

  it('Star_WhenTheServerRefuses_ShowsTheMessageAndReadsTheSectionsAgain', async () => {
    const error = new ApiError(400, 'messaging.prefs_invalid');
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], {
      putPrefs: () => Promise.reject(error),
    });
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries');

    await act2((actions) => {
      actions.star('a', true);
    }, hook);

    await waitFor(() => {
      expect(hook.result.current.error).toBe(error);
    });
    expect(invalidate).toHaveBeenCalledWith({ queryKey: sectionsKey(ORG) });
  });

  it('CreateSection_WhenTheTemporaryOneIsGoneBeforeTheAnswer_AddsTheCreatedOneAndMovesTheConversation', async () => {
    const created = deferred<SidebarSection>();
    const putPrefs = vi.fn(() => Promise.resolve(stored({ sectionId: 's-new' })));
    const { queryClient, hook } = setup(defaultSections(), [channel('a')], {
      createSection: () => created.promise,
      putPrefs,
    });

    let done: Promise<boolean> | undefined;
    act(() => {
      done = hook.result.current.actions.createSection('New', 'a');
    });
    // A sync replaces the whole list meanwhile: the temporary section is gone.
    act(() => {
      writeSections(queryClient, ORG, () => defaultSections());
    });
    await act(async () => {
      created.resolve(section('s-new', 2, { name: 'New' }));
      await done;
    });

    expect(names(queryClient)).toEqual(['channels', 'dms', 's-new']);
    expect(putPrefs).toHaveBeenCalledWith(ORG, 'a', { sectionId: 's-new' });
  });

  it('MoveSection_WithHiddenSections_IgnoresThemAsNeighbors', async () => {
    const updateSection = vi.fn((_o: string, id: string, patch: { position?: number }) =>
      Promise.resolve(section(id, patch.position ?? 0)),
    );
    const { hook } = setup([...defaultSections(), section('s-1', 5)], [], { updateSection });

    await act2((actions) => {
      actions.moveSection('s-1', -1, ['dms']);
    }, hook);

    // Visible neighbors are only "channels" (0): the section goes before it.
    expect(updateSection).toHaveBeenCalledWith(ORG, 's-1', { position: -1 });
  });
});

describe('sectionsKey', () => {
  it('SectionsKey_IsPerOrganization', () => {
    expect(sectionsKey('a')).not.toEqual(sectionsKey('b'));
  });
});
