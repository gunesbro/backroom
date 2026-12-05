import type { Messages } from '@backroom/i18n';

// Turkish texts are taken verbatim from docs/design: MsgExtras ("Mesajı hatırlat" and its choices, the note under
// them) and Main ("Kaydedilenler"); every other text is a proposal the owner approves in review (listed in the pull
// request).
type Key =
  | 'saveMessage'
  | 'unsaveMessage'
  | 'savedMenu'
  | 'remindMe'
  | 'remind20Minutes'
  | 'remind1Hour'
  | 'remindTomorrow'
  | 'remindNextWeek'
  | 'remindCustom'
  | 'remindNote'
  | 'clearReminder'
  | 'changeReminder'
  | 'setReminder'
  | 'reminderDate'
  | 'reminderTime'
  | 'reminderMissing'
  | 'reminderTooSoon'
  | 'reminderTooFar'
  | 'savedMark'
  | 'savedMarkReminder'
  | 'savedTitle'
  | 'tabSaved'
  | 'tabReminders'
  | 'savedTabs'
  | 'savedEmpty'
  | 'remindersEmpty'
  | 'savedLoadFailed'
  | 'savedUnavailable'
  | 'savedItemOptions'
  | 'savedRemindAt'
  | 'savedLimit'
  | 'savedInvalid'
  | 'savedRateLimited'
  | 'savedGone'
  | 'savedFailed'
  | 'savedIn';

export const savedMessages: Messages<Key> = {
  en: {
    saveMessage: 'Save message',
    unsaveMessage: 'Remove from saved',
    savedMenu: 'Save and remind',
    remindMe: 'Remind me about this message',
    remind20Minutes: 'In 20 minutes',
    remind1Hour: 'In 1 hour',
    remindTomorrow: 'Tomorrow 09:00',
    remindNextWeek: 'Next week',
    remindCustom: 'Custom time…',
    remindNote:
      'You get a notification when the reminder is due, and the message stays in the Reminders tab of "Saved".',
    clearReminder: 'Clear reminder',
    changeReminder: 'Change reminder',
    setReminder: 'Set reminder',
    reminderDate: 'Date',
    reminderTime: 'Time',
    reminderMissing: 'Choose a date and a time.',
    reminderTooSoon: 'Choose a time at least 1 minute from now.',
    reminderTooFar: 'Choose a time within the next year.',
    savedMark: 'Saved',
    savedMarkReminder: 'Saved · reminder {time}',
    savedTitle: 'Saved',
    tabSaved: 'Saved',
    tabReminders: 'Reminders',
    savedTabs: 'Saved messages',
    savedEmpty: 'You have not saved any messages yet.',
    remindersEmpty: 'You have no reminders.',
    savedLoadFailed: 'Saved messages could not be loaded.',
    savedUnavailable: 'Saved messages are not available right now.',
    savedItemOptions: 'Options for the saved message from {name}',
    savedRemindAt: 'Reminder {time}',
    savedLimit: 'You can save at most 5,000 messages.',
    savedInvalid: 'This reminder time cannot be used.',
    savedRateLimited: 'Too many changes. Try again in a minute.',
    savedGone: 'This message is no longer available.',
    savedFailed: 'This change could not be saved.',
    savedIn: 'in {conversation}',
  },
  tr: {
    saveMessage: 'Mesajı kaydet',
    unsaveMessage: 'Kaydedilenlerden kaldır',
    savedMenu: 'Kaydet ve hatırlat',
    remindMe: 'Mesajı hatırlat',
    remind20Minutes: '20 dakika sonra',
    remind1Hour: '1 saat sonra',
    remindTomorrow: 'Yarın 09:00',
    remindNextWeek: 'Gelecek hafta',
    remindCustom: 'Özel zaman…',
    remindNote:
      'Hatırlatma zamanı gelince bildirim gelir ve mesaj "Kaydedilenler"in Hatırlatıcılar sekmesinde durur.',
    clearReminder: 'Hatırlatıcıyı kaldır',
    changeReminder: 'Hatırlatıcıyı değiştir',
    setReminder: 'Hatırlatıcıyı kur',
    reminderDate: 'Tarih',
    reminderTime: 'Saat',
    reminderMissing: 'Bir tarih ve saat seçin.',
    reminderTooSoon: 'Şu andan en az 1 dakika sonrası için bir zaman seçin.',
    reminderTooFar: 'Önümüzdeki bir yıl içinde bir zaman seçin.',
    savedMark: 'Kaydedildi',
    savedMarkReminder: 'Kaydedildi · hatırlatıcı {time}',
    savedTitle: 'Kaydedilenler',
    tabSaved: 'Kaydedilenler',
    tabReminders: 'Hatırlatıcılar',
    savedTabs: 'Kaydedilen mesajlar',
    savedEmpty: 'Henüz kaydettiğin bir mesaj yok.',
    remindersEmpty: 'Hatırlatıcın yok.',
    savedLoadFailed: 'Kaydedilen mesajlar yüklenemedi.',
    savedUnavailable: 'Kaydedilen mesajlar şu anda kullanılamıyor.',
    savedItemOptions: '{name} kişisinin kaydedilen mesajı için seçenekler',
    savedRemindAt: 'Hatırlatıcı {time}',
    savedLimit: 'En fazla 5.000 mesaj kaydedebilirsin.',
    savedInvalid: 'Bu hatırlatma zamanı kullanılamaz.',
    savedRateLimited: 'Çok fazla değişiklik yapıldı. Bir dakika sonra tekrar dene.',
    savedGone: 'Bu mesaj artık kullanılamıyor.',
    savedFailed: 'Bu değişiklik kaydedilemedi.',
    savedIn: '{conversation} içinde',
  },
};

export type SavedMessageKey = Key;
