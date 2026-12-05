import { describe, expect, it } from 'vitest';
import type { Channel } from '../api';
import { buildSections, isMuted, nextMuteEnd, type SectionCache } from './sidebar-model';
import { defaultSections, DEFAULT_PREFS, type SidebarPrefs, type SidebarSection } from './types';

const channel = (id: string, extra: Partial<Channel> = {}, prefs: Partial<SidebarPrefs> = {}): Channel => ({
  id,
  name: id,
  createdAt: '2026-11-20T09:00:00Z',
  kind: 'public_channel',
  prefs: { ...DEFAULT_PREFS, ...prefs },
  ...extra,
});
const dm = (id: string, prefs: Partial<SidebarPrefs> = {}) => channel(id, { kind: 'dm' }, prefs);

const custom = (id: string, extra: Partial<SidebarSection> = {}): SidebarSection => ({
  id,
  kind: 'custom',
  name: id,
  position: 2,
  collapsed: false,
  show: 'all',
  sort: 'recent',
  maxItems: null,
  ...extra,
});

function build(
  conversations: Channel[],
  sections: SidebarSection[] = defaultSections(),
  options: { unread?: string[]; selectedId?: string; locale?: string } = {},
) {
  const views = buildSections({
    sections,
    conversations,
    selectedId: options.selectedId,
    isUnread: ({ id }) => options.unread?.includes(id) ?? false,
    titleOf: ({ name }) => name,
    collator: new Intl.Collator(options.locale ?? 'en'),
    now: 0,
  });
  return Object.fromEntries(views.map((view) => [view.section.id, view.rows.map((row) => row.channel.id)]));
}

describe('buildSections', () => {
  it('BuildSections_WithoutPersonalSections_SplitsChannelsAndDirectMessages', () => {
    const rows = build([channel('general'), dm('veli'), channel('random')]);

    expect(rows).toEqual({ channels: ['general', 'random'], dms: ['veli'] });
  });

  it('BuildSections_WithALimit_CutsTheRestButKeepsUnreadAndStarred', () => {
    const sections = defaultSections().map((section) =>
      section.id === 'dms' ? { ...section, maxItems: 5 as const } : section,
    );
    const conversations = ['a', 'b', 'c', 'd', 'e', 'f'].map((id) => dm(id));
    conversations.push(dm('g', { starred: true }), dm('h'));

    const rows = build(conversations, sections, { unread: ['h'] });

    expect(rows.dms).toEqual(['a', 'b', 'c', 'd', 'e', 'g', 'h']);
  });

  it('BuildSections_WithACollapsedSection_ShowsOnlyUnreadStarredAndTheOpenOne', () => {
    const sections = defaultSections().map((section) =>
      section.id === 'channels' ? { ...section, collapsed: true } : section,
    );
    const conversations = [
      channel('a'),
      channel('b'),
      channel('c', {}, { starred: true }),
      channel('d'),
      channel('e'),
    ];

    const rows = build(conversations, sections, { unread: ['b'], selectedId: 'e' });

    expect(rows.channels).toEqual(['b', 'c', 'e']);
  });

  it('BuildSections_WithMutedConversations_SortsThemLastInTheirSection', () => {
    const rows = build([
      channel('a', {}, { muted: true }),
      channel('b'),
      channel('c', {}, { muted: true }),
      channel('d'),
    ]);

    expect(rows.channels).toEqual(['b', 'd', 'a', 'c']);
  });

  it('BuildSections_WithAMutedUnreadConversationOverTheLimit_StillShowsIt', () => {
    const sections = [
      { ...(defaultSections()[0] as SidebarSection), maxItems: 5 as const },
      ...defaultSections().slice(1),
    ];
    const conversations = ['a', 'b', 'c', 'd', 'e'].map((id) => channel(id));
    conversations.push(channel('z', {}, { muted: true }));

    const rows = build(conversations, sections, { unread: ['z'] });

    expect(rows.channels).toEqual(['a', 'b', 'c', 'd', 'e', 'z']);
  });

  it('BuildSections_WithAHiddenConversation_LeavesItOut', () => {
    const rows = build([channel('a'), channel('b', {}, { hidden: true })]);

    expect(rows.channels).toEqual(['a']);
  });

  it('BuildSections_WithUnreadOnly_ShowsUnreadAndTheOpenConversation', () => {
    const sections = defaultSections().map((section) =>
      section.id === 'dms' ? { ...section, show: 'unread' as const, maxItems: null } : section,
    );

    const rows = build([dm('a'), dm('b'), dm('c')], sections, { unread: ['b'], selectedId: 'c' });

    expect(rows.dms).toEqual(['b', 'c']);
  });

  it('BuildSections_WithUnreadOnly_KeepsStarredConversationsToo', () => {
    const sections = defaultSections().map((section) =>
      section.id === 'dms' ? { ...section, show: 'unread' as const, maxItems: null } : section,
    );

    const rows = build([dm('a'), dm('b', { starred: true }), dm('c')], sections, { unread: ['c'] });

    expect(rows.dms).toEqual(['b', 'c']);
  });

  it('BuildSections_WithLiveActivity_PutsTheNewestActiveConversationFirstThenTheListOrder', () => {
    const conversations = [
      channel('a'),
      channel('b', { lastActivityAt: 100 }),
      channel('c', { lastActivityAt: 200 }),
      channel('d'),
    ];

    expect(build(conversations).channels).toEqual(['c', 'b', 'a', 'd']);
  });

  it('BuildSections_WithACache_BuildsOnlyTheSectionWhoseRowsChanged', () => {
    const cache: SectionCache = new Map();
    const sections = defaultSections();
    const a = channel('a');
    const veli = dm('veli');
    const options = {
      sections,
      selectedId: undefined,
      isUnread: () => false,
      titleOf: ({ name }: Channel) => name,
      collator: new Intl.Collator('en'),
      cache,
      now: 0,
    };
    const first = buildSections({ ...options, conversations: [a, veli] });

    const second = buildSections({ ...options, conversations: [{ ...a, lastActivityAt: 5 }, veli] });

    expect(second[0]).not.toBe(first[0]);
    expect(second[1]).toBe(first[1]);
  });

  it('BuildSections_WithNameOrder_ComparesWithTheLocale', () => {
    const sections = defaultSections().map((section) =>
      section.id === 'channels' ? { ...section, sort: 'name' as const } : section,
    );
    const conversations = ['ırmak', 'izmir', 'iğne', 'ılık'].map((id) => channel(id));

    expect(build(conversations, sections, { locale: 'tr' }).channels).toEqual([
      'ılık',
      'ırmak',
      'iğne',
      'izmir',
    ]);
  });

  it('BuildSections_WithAPersonalSection_MovesItsConversationsOutOfTheBuiltInOnes', () => {
    const sections = [...defaultSections(), custom('atlas')];

    const rows = build(
      [channel('a', {}, { sectionId: 'atlas' }), dm('b', { sectionId: 'atlas' }), channel('c'), dm('d')],
      sections,
    );

    expect(rows).toEqual({ channels: ['c'], dms: ['d'], atlas: ['a', 'b'] });
  });

  it('BuildSections_WithAnUnknownSectionId_FallsBackToTheBuiltInSection', () => {
    const rows = build([channel('a', {}, { sectionId: 'gone' })]);

    expect(rows.channels).toEqual(['a']);
  });
});

describe('timed mutes', () => {
  const NOW = Date.parse('2026-12-05T10:00:00Z');

  it('IsMuted_ATimedMuteInThePast_IsNotAMute', () => {
    expect(isMuted({ ...DEFAULT_PREFS, muted: true, mutedUntil: '2026-12-05T09:59:00Z' }, NOW)).toBe(false);
    expect(isMuted({ ...DEFAULT_PREFS, muted: true, mutedUntil: '2026-12-05T10:01:00Z' }, NOW)).toBe(true);
    expect(isMuted({ ...DEFAULT_PREFS, muted: true, mutedUntil: 'forever' }, NOW)).toBe(true);
    expect(isMuted(undefined, NOW)).toBe(false);
  });

  it('NextMuteEnd_WithSeveralMutes_IsTheEarliestFutureOne', () => {
    const conversations = [
      channel('a', {}, { muted: true, mutedUntil: '2026-12-05T12:00:00Z' }),
      channel('b', {}, { muted: true, mutedUntil: '2026-12-05T11:00:00Z' }),
      channel('c', {}, { muted: true, mutedUntil: '2026-12-05T09:00:00Z' }),
      channel('d', {}, { muted: true, mutedUntil: 'forever' }),
    ];

    expect(nextMuteEnd(conversations, NOW)).toBe(Date.parse('2026-12-05T11:00:00Z'));
    expect(nextMuteEnd([channel('x')], NOW)).toBeUndefined();
  });

  it('BuildSections_WithAnEndedMute_SortsItLikeAnyOtherConversation', () => {
    const views = buildSections({
      sections: defaultSections(),
      conversations: [channel('a', {}, { muted: true, mutedUntil: '2026-12-05T09:00:00Z' }), channel('b')],
      selectedId: undefined,
      isUnread: () => false,
      titleOf: ({ name }) => name,
      collator: new Intl.Collator('en'),
      now: NOW,
    });

    expect(views[0]?.rows.map((row) => row.channel.id)).toEqual(['a', 'b']);
  });

  it('BuildSections_WithACache_ForgetsSectionsThatAreGone', () => {
    const cache: SectionCache = new Map();
    const options = {
      selectedId: undefined,
      isUnread: () => false,
      titleOf: ({ name }: Channel) => name,
      collator: new Intl.Collator('en'),
      cache,
      now: 0,
      conversations: [],
    };
    buildSections({ ...options, sections: [...defaultSections(), custom('pending-1')] });

    buildSections({ ...options, sections: defaultSections() });

    expect([...cache.keys()]).toEqual(['channels', 'dms']);
  });
});
