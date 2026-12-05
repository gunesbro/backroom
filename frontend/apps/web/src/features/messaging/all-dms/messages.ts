import type { Messages } from '@backroom/i18n';

// Turkish texts from docs/design (AllDM: the filters, "Yıldızlı", "Sessize alındı"); the rest are proposals, marked below.
type Key =
  | 'filterAll'
  | 'filterUnread'
  | 'filterGroups'
  | 'filterPeople'
  | 'filterStarred'
  | 'filterMuted'
  | 'starred'
  | 'muted'
  // Proposals (not in the design):
  | 'filterLabel'
  | 'searchLabel'
  | 'loadFailed'
  | 'empty'
  | 'emptyMatch'
  | 'loadMore';

export type AllDmsMessageKey = Key;

export const allDmsMessages: Messages<Key> = {
  en: {
    filterAll: 'All',
    filterUnread: 'Unread',
    filterGroups: 'Groups',
    filterPeople: 'People',
    filterStarred: 'Starred',
    filterMuted: 'Muted',
    starred: 'Starred',
    muted: 'Muted',
    filterLabel: 'Filter',
    searchLabel: 'Search people or groups',
    loadFailed: "Couldn't load your conversations.",
    empty: "You don't have any direct messages yet.",
    emptyMatch: 'No conversations match.',
    loadMore: 'Load more',
  },
  tr: {
    filterAll: 'Tümü',
    filterUnread: 'Okunmamış',
    filterGroups: 'Gruplar',
    filterPeople: 'Kişiler',
    filterStarred: 'Yıldızlı',
    filterMuted: 'Sessizde',
    starred: 'Yıldızlı',
    muted: 'Sessize alındı',
    filterLabel: 'Filtre',
    searchLabel: 'Kişi ya da grup ara',
    loadFailed: 'Konuşmalar yüklenemedi.',
    empty: 'Henüz doğrudan mesajın yok.',
    emptyMatch: 'Eşleşen konuşma yok.',
    loadMore: 'Daha fazla yükle',
  },
};
