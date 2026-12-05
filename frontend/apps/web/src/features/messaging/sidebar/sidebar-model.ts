import type { Channel } from '../api';
import { isDirectKind } from '../direct-messages';
import type { SidebarPrefs, SidebarSection } from './types';

/** One row of a section as the sidebar draws it. */
export type SectionRow = {
  channel: Channel;
  unread: boolean;
  starred: boolean;
  muted: boolean;
};

export type SectionView = {
  section: SidebarSection;
  /** The rows to draw: all of them, or (collapsed) only those that always show. */
  rows: readonly SectionRow[];
  /** How many conversations the section holds before the "Göster" filter and the limit. */
  total: number;
};

/**
 * A mute is in force until its time: "forever" never ends, a timed one only while it is in the future (the server's
 * `muted` is as of the request, so a mute that runs out while the page is open is ended here).
 */
export function isMuted(prefs: SidebarPrefs | undefined, now: number): boolean {
  if (prefs?.muted !== true) return false;
  if (prefs.mutedUntil === null || prefs.mutedUntil === 'forever') return true;
  const until = Date.parse(prefs.mutedUntil);
  return Number.isNaN(until) || until > now;
}

/** The next time (ms) a timed mute among these ends, if any: when the sidebar has to look again. */
export function nextMuteEnd(conversations: readonly Channel[], now: number): number | undefined {
  let next: number | undefined;
  for (const { prefs } of conversations) {
    if (prefs?.muted !== true || prefs.mutedUntil === null || prefs.mutedUntil === 'forever') continue;
    const until = Date.parse(prefs.mutedUntil);
    if (!Number.isNaN(until) && until > now && (next === undefined || until < next)) next = until;
  }

  return next;
}

/** A hidden conversation stays out of the sidebar until a message newer than the one it was hidden at arrives. */
export function isHidden(channel: Channel): boolean {
  return channel.prefs?.hidden === true;
}

/** The section a conversation is drawn in: its personal section if that exists, else the built-in one for its kind. */
export function sectionIdOf(channel: Channel, customIds: ReadonlySet<string>): string {
  const personal = channel.prefs?.sectionId;
  if (personal && customIds.has(personal)) return personal;
  return isDirectKind(channel.kind) ? 'dms' : 'channels';
}

/** What a section was built from and what came out, so a section whose inputs did not change is not built again. */
export type SectionCache = Map<
  string,
  {
    section: SidebarSection;
    inputs: readonly SectionRow[];
    selectedId: string | undefined;
    collator: Intl.Collator;
    titleOf: (channel: Channel) => string;
    view: SectionView;
  }
>;

const sameRows = (a: readonly SectionRow[], b: readonly SectionRow[]) =>
  a.length === b.length &&
  a.every(
    (row, index) =>
      row.channel === b[index]?.channel &&
      row.unread === b[index].unread &&
      row.starred === b[index].starred &&
      row.muted === b[index].muted,
  );

/** Newer live activity first (by the message's time), then the list's own order (the server sorts it by the newest message). */
const byActivity = (a: SectionRow, b: SectionRow) => {
  const x = a.channel.lastActivityAt;
  const y = b.channel.lastActivityAt;
  if (x === undefined) return y === undefined ? 0 : 1;
  return y === undefined ? -1 : y - x;
};

/**
 * The sidebar's sections (docs/contracts/phase-2.md, "Sidebar (personal)"): conversations are split by their section,
 * filtered by "Göster", ordered by "Sırala" (recent activity: conversations with a live message of this session first,
 * newest first, then the order of the list; names are compared with the person's locale), muted ones last, then cut to
 * "Kenar çubuğunda en fazla". Unread, starred and the open conversation always show, past the limit, in a collapsed
 * section and under "unread only". With a `cache`, a section whose rows did not change is returned as it was: one
 * message draws and sorts its own section only.
 */
export function buildSections({
  sections,
  conversations,
  selectedId,
  isUnread,
  titleOf,
  collator,
  cache,
  now,
}: {
  sections: readonly SidebarSection[];
  conversations: readonly Channel[];
  selectedId: string | undefined;
  isUnread: (channel: Channel) => boolean;
  titleOf: (channel: Channel) => string;
  collator: Intl.Collator;
  cache?: SectionCache | undefined;
  /** The time (ms) mutes are judged at. */
  now: number;
}): SectionView[] {
  const customIds = new Set(sections.filter(({ kind }) => kind === 'custom').map(({ id }) => id));
  const bySection = new Map<string, SectionRow[]>();
  for (const channel of conversations) {
    if (isHidden(channel)) continue;
    const id = sectionIdOf(channel, customIds);
    const row: SectionRow = {
      channel,
      unread: isUnread(channel),
      starred: channel.prefs?.starred === true,
      muted: isMuted(channel.prefs, now),
    };
    const list = bySection.get(id);
    if (list) list.push(row);
    else bySection.set(id, [row]);
  }

  // A section that is gone (a deleted one, a temporary one replaced by its answer) is forgotten.
  if (cache) {
    const ids = new Set(sections.map(({ id }) => id));
    for (const id of cache.keys()) if (!ids.has(id)) cache.delete(id);
  }

  return sections.map((section) => {
    const all = bySection.get(section.id) ?? [];
    const before = cache?.get(section.id);
    if (
      before &&
      before.section === section &&
      before.selectedId === selectedId &&
      before.collator === collator &&
      (section.sort !== 'name' || before.titleOf === titleOf) &&
      sameRows(before.inputs, all)
    ) {
      return before.view;
    }

    const always = (row: SectionRow) => row.unread || row.starred || isOpen(row, selectedId);
    const filtered = section.show === 'unread' ? all.filter(always) : all;
    const sorted =
      section.sort === 'name'
        ? filtered.toSorted((a, b) => collator.compare(titleOf(a.channel), titleOf(b.channel)))
        : filtered.toSorted(byActivity);
    // Muted last, each group keeping its order (toSorted is stable).
    const ordered = sorted.toSorted((a, b) => Number(a.muted) - Number(b.muted));
    let rows: readonly SectionRow[];
    if (section.collapsed) rows = ordered.filter(always);
    else if (section.maxItems === null) rows = ordered;
    else {
      const limit = section.maxItems;
      let taken = 0;
      rows = ordered.filter((row) => {
        if (taken < limit) {
          taken += 1;
          return true;
        }

        return always(row);
      });
    }

    const view: SectionView = { section, rows, total: all.length };
    cache?.set(section.id, { section, inputs: all, selectedId, collator, titleOf, view });
    return view;
  });
}

const isOpen = (row: SectionRow, selectedId: string | undefined) => row.channel.id === selectedId;
