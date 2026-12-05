import type { SidebarPrefs } from '@backroom/realtime';

// The wire shapes and decisions of the personal sidebar (docs/contracts/phase-2.md, "Sidebar (personal)" and "Server
// details (step 17)"). Types only, so the API module can use them without loading the sidebar code.

export type { SidebarPrefs };

export type SectionKind = 'custom' | 'channels' | 'dms';
export type SectionShow = 'all' | 'unread';
export type SectionSort = 'recent' | 'name';
/** `null` shows every conversation. */
export type SectionMax = 5 | 10 | 15 | 20 | null;
export const MAX_ITEM_CHOICES: readonly (5 | 10 | 15 | 20)[] = [5, 10, 15, 20];

export type SidebarSection = {
  /** A custom section's id, or the kind itself for a built-in one. */
  id: string;
  kind: SectionKind;
  /** Null on a built-in section: its name is a text of ours. */
  name: string | null;
  position: number;
  collapsed: boolean;
  show: SectionShow;
  sort: SectionSort;
  maxItems: SectionMax;
};

/** A partial update of a section (`maxItems: null` means all). */
export type SectionPatch = {
  name?: string;
  position?: number;
  collapsed?: boolean;
  show?: SectionShow;
  sort?: SectionSort;
  maxItems?: SectionMax;
};

/** A partial update of the person's prefs of one conversation: an absent field stays, `null` clears. */
export type PrefsPatch = {
  starred?: boolean;
  hidden?: boolean;
  /** An ISO 8601 time with a zone, `"forever"`, or null. */
  mutedUntil?: string | null;
  sectionId?: string | null;
};

/** The sections and prefs endpoints of a cell. */
export interface SidebarApi {
  listSections: (orgId: string, signal?: AbortSignal) => Promise<SidebarSection[]>;
  createSection: (orgId: string, section: { name: string; position?: number }) => Promise<SidebarSection>;
  updateSection: (orgId: string, sectionId: string, patch: SectionPatch) => Promise<SidebarSection>;
  deleteSection: (orgId: string, sectionId: string) => Promise<void>;
  putPrefs: (orgId: string, conversationId: string, patch: PrefsPatch) => Promise<SidebarPrefs>;
}

/** The most custom sections a person has, and the most the list holds (the two built-in ones come on top). */
export const MAX_CUSTOM_SECTIONS = 50;
export const MAX_SECTION_NAME = 80;
/** Two neighbors closer than this are renumbered (one PATCH each). */
export const MIN_POSITION_GAP = 0.000001;

/** What a conversation has without a prefs row. */
export const DEFAULT_PREFS: SidebarPrefs = {
  starred: false,
  muted: false,
  mutedUntil: null,
  hidden: false,
  sectionId: null,
};

/** The built-in sections as the server has them without a row (they come from `GET`, which always lists both). */
export function defaultSections(): SidebarSection[] {
  return [
    {
      id: 'channels',
      kind: 'channels',
      name: null,
      position: 0,
      collapsed: false,
      show: 'all',
      sort: 'recent',
      maxItems: null,
    },
    {
      id: 'dms',
      kind: 'dms',
      name: null,
      position: 1,
      collapsed: false,
      show: 'all',
      sort: 'recent',
      maxItems: 5,
    },
  ];
}
