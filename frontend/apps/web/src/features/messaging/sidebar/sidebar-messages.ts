import type { Messages } from '@backroom/i18n';

// Turkish texts are taken verbatim from docs/design: Sections where it shows them; every other text is a proposal the
// owner approves in review (listed in the pull request).
type Key =
  | 'show'
  | 'showAll'
  | 'showUnread'
  | 'sortBy'
  | 'sortRecent'
  | 'sortName'
  | 'maxItems'
  | 'maxAll'
  | 'maxNote'
  | 'newSection'
  | 'collapseAll'
  | 'sectionOptions'
  | 'sectionOptionsOf'
  | 'conversationOptions'
  | 'star'
  | 'unstar'
  | 'starred'
  | 'muted'
  | 'mute'
  | 'mute1h'
  | 'mute8h'
  | 'muteTomorrow'
  | 'muteForever'
  | 'unmute'
  | 'hide'
  | 'moveToSection'
  | 'removeFromSection'
  | 'renameSection'
  | 'deleteSection'
  | 'moveSectionUp'
  | 'moveSectionDown'
  | 'newSectionTitle'
  | 'renameSectionTitle'
  | 'sectionName'
  | 'save'
  | 'sectionNameInvalid'
  | 'sectionLimit'
  | 'sectionGone'
  | 'prefsInvalid'
  | 'unavailable';

export const sidebarMessages: Messages<Key> = {
  en: {
    show: 'Show',
    showAll: 'All conversations',
    showUnread: 'Unread only',
    sortBy: 'Sort',
    sortRecent: 'By recent activity',
    sortName: 'By name (A–Z)',
    maxItems: 'Most in the sidebar',
    maxAll: 'All',
    maxNote: 'Unread and starred conversations are always shown, whatever the limit.',
    newSection: 'Create new section…',
    collapseAll: 'Collapse all sections',
    sectionOptions: 'Section options',
    sectionOptionsOf: '{name} options',
    conversationOptions: 'Options for {name}',
    star: 'Star',
    unstar: 'Remove star',
    starred: 'Starred',
    muted: 'Muted',
    mute: 'Mute',
    mute1h: '1 hour',
    mute8h: '8 hours',
    muteTomorrow: 'Until tomorrow 09:00',
    muteForever: 'Until I unmute',
    unmute: 'Unmute',
    hide: 'Hide from sidebar',
    moveToSection: 'Move to section',
    removeFromSection: 'Remove from section',
    renameSection: 'Rename section…',
    deleteSection: 'Delete section',
    moveSectionUp: 'Move up',
    moveSectionDown: 'Move down',
    newSectionTitle: 'New section',
    renameSectionTitle: 'Rename section',
    sectionName: 'Section name',
    save: 'Save',
    sectionNameInvalid: 'The name must be 1 to 80 characters long.',
    sectionLimit: 'You can have at most 50 sections.',
    sectionGone: 'This section no longer exists.',
    prefsInvalid: 'This change could not be saved.',
    unavailable: 'Sidebar settings are not available right now.',
  },
  tr: {
    show: 'Göster',
    showAll: 'Tüm konuşmalar',
    showUnread: 'Yalnızca okunmamışlar',
    sortBy: 'Sırala',
    sortRecent: 'Son etkinliğe göre',
    sortName: 'Ada göre (A–Z)',
    maxItems: 'Kenar çubuğunda en fazla',
    maxAll: 'Tümü',
    maxNote: 'Okunmamış ve yıldızlı konuşmalar sınırdan bağımsız her zaman görünür.',
    newSection: 'Yeni bölüm oluştur…',
    collapseAll: 'Tüm bölümleri daralt',
    sectionOptions: 'Bölüm seçenekleri',
    sectionOptionsOf: '{name} seçenekleri',
    conversationOptions: '{name} için seçenekler',
    star: 'Yıldızla',
    unstar: 'Yıldızı kaldır',
    starred: 'Yıldızlı',
    muted: 'Sessize alındı',
    mute: 'Sessize al',
    mute1h: '1 saat',
    mute8h: '8 saat',
    muteTomorrow: "Yarın 09:00'a kadar",
    muteForever: 'Ben açana kadar',
    unmute: 'Sessizden çıkar',
    hide: 'Kenar çubuğundan gizle',
    moveToSection: 'Bölüme taşı',
    removeFromSection: 'Bölümden çıkar',
    renameSection: 'Bölümü yeniden adlandır…',
    deleteSection: 'Bölümü sil',
    moveSectionUp: 'Yukarı taşı',
    moveSectionDown: 'Aşağı taşı',
    newSectionTitle: 'Yeni bölüm',
    renameSectionTitle: 'Bölümü yeniden adlandır',
    sectionName: 'Bölüm adı',
    save: 'Kaydet',
    sectionNameInvalid: 'Ad 1 ile 80 karakter arasında olmalı.',
    sectionLimit: 'En fazla 50 bölümün olabilir.',
    sectionGone: 'Bu bölüm artık yok.',
    prefsInvalid: 'Bu değişiklik kaydedilemedi.',
    unavailable: 'Kenar çubuğu ayarları şu an kullanılamıyor.',
  },
};

export type SidebarMessageKey = Key;
