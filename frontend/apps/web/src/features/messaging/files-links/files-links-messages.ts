import type { Messages } from '@backroom/i18n';

// Turkish texts taken verbatim from docs/design/source/SearchFiles.dc.html (screen 2, "Kanalın dosyaları"): the tabs
// "Dosyalar" and "Bağlantılar", the filters "Tümü", "Belgeler", "Görseller", "Tablolar" and "Paylaşan", the "Bağlantı"
// label of a link row, and the " · " between the parts of a row's second line. Every other text is a proposal the owner
// approves in review (listed in the pull request), marked below.
export type FilesLinksKey =
  // From the design:
  | 'files'
  | 'messages'
  | 'links'
  | 'filterAll'
  | 'filterDocuments'
  | 'filterImages'
  | 'filterSpreadsheets'
  | 'sharedBy'
  | 'linkLabel'
  // Proposals (not in the design):
  | 'tabsLabel'
  | 'filtersLabel'
  | 'filesEmpty'
  | 'filesEmptyFiltered'
  | 'linksEmpty'
  | 'filesLoading'
  | 'linksLoading'
  | 'filesLoadFailed'
  | 'linksLoadFailed'
  | 'filesUnavailable'
  | 'linksUnavailable'
  | 'loadMore'
  | 'newestOnly'
  | 'sharedByPeople'
  | 'sharedByAnyone'
  | 'goToMessageOfFile'
  | 'goToMessageOfLink'
  | 'fileMeta'
  | 'linkMeta';

export const filesLinksMessages: Messages<FilesLinksKey> = {
  en: {
    files: 'Files',
    messages: 'Messages',
    links: 'Links',
    filterAll: 'All',
    filterDocuments: 'Documents',
    filterImages: 'Images',
    filterSpreadsheets: 'Spreadsheets',
    sharedBy: 'Shared by',
    linkLabel: 'Link',
    tabsLabel: 'Files and links of this conversation',
    filtersLabel: 'Filter files',
    filesEmpty: 'No files have been shared in this conversation yet.',
    filesEmptyFiltered: 'No files match this filter.',
    linksEmpty: 'No links have been shared in this conversation yet.',
    filesLoading: 'Loading files…',
    linksLoading: 'Loading links…',
    filesLoadFailed: 'The files could not be loaded.',
    linksLoadFailed: 'The links could not be loaded.',
    filesUnavailable: 'The file list is not available yet.',
    linksUnavailable: 'The link list is not available yet.',
    loadMore: 'Load more',
    newestOnly: 'Showing the newest {count}. Use the filters to narrow the list.',
    sharedByPeople: 'People who can share in this conversation',
    sharedByAnyone: 'Anyone',
    goToMessageOfFile: 'Go to the message with {name}',
    goToMessageOfLink: 'Go to the message with the link to {host}',
    fileMeta: '{name} · {date} · {size}',
    linkMeta: '{label} · {host} · {name} · {date}',
  },
  tr: {
    files: 'Dosyalar',
    messages: 'Mesajlar',
    links: 'Bağlantılar',
    filterAll: 'Tümü',
    filterDocuments: 'Belgeler',
    filterImages: 'Görseller',
    filterSpreadsheets: 'Tablolar',
    sharedBy: 'Paylaşan',
    linkLabel: 'Bağlantı',
    tabsLabel: 'Bu konuşmanın dosyaları ve bağlantıları',
    filtersLabel: 'Dosyaları süz',
    filesEmpty: 'Bu konuşmada henüz dosya paylaşılmadı.',
    filesEmptyFiltered: 'Bu süzgece uyan dosya yok.',
    linksEmpty: 'Bu konuşmada henüz bağlantı paylaşılmadı.',
    filesLoading: 'Dosyalar yükleniyor…',
    linksLoading: 'Bağlantılar yükleniyor…',
    filesLoadFailed: 'Dosyalar yüklenemedi.',
    linksLoadFailed: 'Bağlantılar yüklenemedi.',
    filesUnavailable: 'Dosya listesi henüz kullanılamıyor.',
    linksUnavailable: 'Bağlantı listesi henüz kullanılamıyor.',
    loadMore: 'Daha fazla yükle',
    newestOnly: 'En yeni {count} gösteriliyor. Listeyi daraltmak için süzgeçleri kullan.',
    sharedByPeople: 'Bu konuşmada paylaşabilenler',
    sharedByAnyone: 'Herkes',
    goToMessageOfFile: '{name} dosyasının mesajına git',
    goToMessageOfLink: '{host} bağlantısının mesajına git',
    fileMeta: '{name} · {date} · {size}',
    linkMeta: '{label} · {host} · {name} · {date}',
  },
};
