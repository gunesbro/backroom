import type { Channel } from '../api';
import { isDirectKind } from '../direct-messages';
import type { SidebarSection } from './types';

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

/**
 * The sidebar's sections (docs/contracts/phase-2.md, "Sidebar (personal)"): conversations are split by their section,
 * filtered by "Göster", ordered by "Sırala" (recent activity is the order of the list, which the server sorts by the
 * newest message; names are compared with the person's locale), muted ones last, then cut to "Kenar çubuğunda en
 * fazla". Unread, starred and the open conversation always show, past the limit and in a collapsed section.
 */
export function buildSections({
  sections,
  conversations,
  selectedId,
  isUnread,
  titleOf,
  collator,
}: {
  sections: readonly SidebarSection[];
  conversations: readonly Channel[];
  selectedId: string | undefined;
  isUnread: (channel: Channel) => boolean;
  titleOf: (channel: Channel) => string;
  collator: Intl.Collator;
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
      muted: channel.prefs?.muted === true,
    };
    const list = bySection.get(id);
    if (list) list.push(row);
    else bySection.set(id, [row]);
  }

  return sections.map((section) => {
    const all = bySection.get(section.id) ?? [];
    const filtered =
      section.show === 'unread' ? all.filter((row) => row.unread || isOpen(row, selectedId)) : all;
    const sorted =
      section.sort === 'name'
        ? filtered.toSorted((a, b) => collator.compare(titleOf(a.channel), titleOf(b.channel)))
        : filtered;
    // Muted last, each group keeping its order (toSorted is stable).
    const ordered = sorted.toSorted((a, b) => Number(a.muted) - Number(b.muted));
    const always = (row: SectionRow) => row.unread || row.starred || isOpen(row, selectedId);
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

    return { section, rows, total: all.length };
  });
}

const isOpen = (row: SectionRow, selectedId: string | undefined) => row.channel.id === selectedId;
