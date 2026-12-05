import type { Messages } from '@backroom/i18n';

// Turkish texts are taken verbatim from docs/design: MsgExtras (section 2, "Zamanla (mesai dışı uyarısıyla)", and the
// scheduled list of section 3) where it shows them; the design's time zone name ("Berlin") and the recipient's clock
// in the menu and list are dropped, because the server never tells a time zone. Every other text is a proposal the
// owner approves in review (listed in the pull request), marked below.
type Key =
  // From the design:
  | 'schedule'
  | 'presetTomorrow'
  | 'presetMonday'
  | 'presetCustom'
  | 'presetYourTime'
  | 'bannerOne'
  | 'bannerTail'
  | 'viewTitle'
  | 'edit'
  | 'sendNow'
  | 'delete'
  | 'note'
  // Proposals (not in the design):
  | 'presetOffHoursOne'
  | 'presetOffHoursMany'
  | 'bannerMany'
  | 'bannerOneNoTime'
  | 'bannerTailMany'
  | 'customTitle'
  | 'customLabel'
  | 'customHint'
  | 'customSoon'
  | 'customFar'
  | 'customInvalid'
  | 'submitSchedule'
  | 'scheduledAt'
  | 'whenToday'
  | 'whenTomorrow'
  | 'whenWeekday'
  | 'whenDate'
  | 'empty'
  | 'loadFailed'
  | 'changeTime'
  | 'changeTimeTitle'
  | 'saveTime'
  | 'threadReplyIn'
  | 'replyIn'
  | 'unknownConversation'
  | 'failedLabel'
  | 'failedArchived'
  | 'failedAccess'
  | 'failedDelivery'
  | 'failedContent'
  | 'failedOther'
  | 'errorLimit'
  | 'errorInvalid'
  | 'errorGone'
  | 'errorUnavailable'
  | 'errorSendNow'
  | 'sentNow'
  | 'messageOf'
  | 'editLabel';

export type ScheduledMessageKey = Key;

export const scheduledMessages: Messages<Key> = {
  en: {
    schedule: 'Schedule send',
    presetTomorrow: 'Tomorrow 09:00',
    presetMonday: 'Monday 09:00',
    presetCustom: 'Custom time…',
    presetYourTime: 'your time {time}',
    bannerOne: '{name} is outside working hours ({time}).',
    bannerTail: 'You can send now or schedule it to go out when their day starts.',
    viewTitle: 'Scheduled messages',
    edit: 'Edit',
    sendNow: 'Send now',
    delete: 'Delete',
    note: 'A scheduled message can be edited until it is sent, sent right away or deleted. Once sent it looks like any other message.',
    presetOffHoursOne: 'Start of {name}’s working day',
    presetOffHoursMany: 'Start of everyone’s working day',
    bannerMany: '{names} are outside working hours.',
    bannerOneNoTime: '{name} is outside working hours.',
    bannerTailMany: 'You can send now or schedule it to go out when their day starts.',
    customTitle: 'Custom time',
    customLabel: 'Send at',
    customHint: 'From 1 minute to 120 days from now, in your time.',
    customSoon: 'Choose a time at least 1 minute from now.',
    customFar: 'Choose a time within the next 120 days.',
    customInvalid: 'Enter a date and time.',
    submitSchedule: 'Schedule',
    scheduledAt: 'Scheduled for {when}.',
    whenToday: 'Today {time}',
    whenTomorrow: 'Tomorrow {time}',
    whenWeekday: '{day} {time}',
    whenDate: '{day} {time}',
    empty: 'You have no scheduled messages.',
    loadFailed: "Couldn't load your scheduled messages.",
    changeTime: 'Change time',
    changeTimeTitle: 'Change send time',
    saveTime: 'Save',
    threadReplyIn: 'Thread reply · {where}',
    replyIn: 'Reply · {where}',
    unknownConversation: 'Conversation',
    failedLabel: 'Not sent',
    failedArchived: 'The conversation is archived.',
    failedAccess: 'You no longer have access to the conversation.',
    failedDelivery: 'It could not be delivered in time.',
    failedContent: 'The message was refused. Edit it and send it again.',
    failedOther: 'It could not be sent.',
    errorLimit: 'You have too many scheduled messages. Send or delete some first.',
    errorInvalid: 'This time cannot be scheduled. Choose a time from 1 minute to 120 days from now.',
    errorGone: 'This scheduled message no longer exists.',
    errorUnavailable: 'Scheduled messages are not available right now.',
    errorSendNow: 'The message could not be sent now.',
    sentNow: 'Sent.',
    messageOf: 'Scheduled message to {where}',
    editLabel: 'Edit scheduled message',
  },
  tr: {
    schedule: 'Gönderimi zamanla',
    presetTomorrow: 'Yarın 09:00',
    presetMonday: 'Pazartesi 09:00',
    presetCustom: 'Özel zaman…',
    presetYourTime: 'senin saatinle {time}',
    bannerOne: '{name} mesai dışında ({time}).',
    bannerTail: 'Şimdi gönderebilir ya da mesaisi başlayınca gidecek şekilde zamanlayabilirsin.',
    viewTitle: 'Zamanlanmış mesajlar',
    edit: 'Düzenle',
    sendNow: 'Şimdi gönder',
    delete: 'Sil',
    note: 'Zamanlanan mesaj gönderilene kadar düzenlenebilir, hemen gönderilebilir ya da silinebilir. Gönderildiğinde normal mesaj gibi görünür.',
    presetOffHoursOne: '{name} için mesai başlangıcı',
    presetOffHoursMany: 'Herkesin mesai başlangıcı',
    bannerMany: '{names} mesai dışında.',
    bannerOneNoTime: '{name} mesai dışında.',
    bannerTailMany: 'Şimdi gönderebilir ya da mesaileri başlayınca gidecek şekilde zamanlayabilirsin.',
    customTitle: 'Özel zaman',
    customLabel: 'Gönderim zamanı',
    customHint: 'Şu andan 1 dakika ile 120 gün arası, senin saatinle.',
    customSoon: 'Şu andan en az 1 dakika sonrasını seç.',
    customFar: 'Önümüzdeki 120 gün içinde bir zaman seç.',
    customInvalid: 'Bir tarih ve saat gir.',
    submitSchedule: 'Zamanla',
    scheduledAt: '{when} için zamanlandı.',
    whenToday: 'Bugün {time}',
    whenTomorrow: 'Yarın {time}',
    whenWeekday: '{day} {time}',
    whenDate: '{day} {time}',
    empty: 'Zamanlanmış mesajın yok.',
    loadFailed: 'Zamanlanmış mesajlar yüklenemedi.',
    changeTime: 'Zamanı değiştir',
    changeTimeTitle: 'Gönderim zamanını değiştir',
    saveTime: 'Kaydet',
    threadReplyIn: 'Thread yanıtı · {where}',
    replyIn: 'Yanıt · {where}',
    unknownConversation: 'Konuşma',
    failedLabel: 'Gönderilmedi',
    failedArchived: 'Konuşma arşivlendi.',
    failedAccess: 'Konuşmaya artık erişimin yok.',
    failedDelivery: 'Zamanında iletilemedi.',
    failedContent: 'Mesaj reddedildi. Düzenleyip yeniden gönder.',
    failedOther: 'Gönderilemedi.',
    errorLimit: 'Çok fazla zamanlanmış mesajın var. Önce bazılarını gönder ya da sil.',
    errorInvalid: 'Bu zamana zamanlanamaz. Şu andan 1 dakika ile 120 gün arasında bir zaman seç.',
    errorGone: 'Bu zamanlanmış mesaj artık yok.',
    errorUnavailable: 'Zamanlanmış mesajlar şu anda kullanılamıyor.',
    errorSendNow: 'Mesaj şimdi gönderilemedi.',
    sentNow: 'Gönderildi.',
    messageOf: '{where} için zamanlanmış mesaj',
    editLabel: 'Zamanlanmış mesajı düzenle',
  },
};
