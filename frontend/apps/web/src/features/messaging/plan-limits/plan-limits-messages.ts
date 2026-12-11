import type { Messages } from '@backroom/i18n';

// Turkish texts: the contract's "Ücretsiz planda son 14 günün mesajları görünür" (flow 12, "Admin view and
// transparency"), "Görünür mesaj yok" and "Bu mesaj mevcut planda görünmüyor" (flow 12, hidden originals) are taken
// as written there; there is no design for them yet. The notice's variant without a number and the English texts are
// proposals the owner approves in review.
type Key = 'boundaryNotice' | 'boundaryNoticeUnknown' | 'noVisibleMessages' | 'hiddenByPlan';

export const planLimitsMessages: Messages<Key> = {
  en: {
    boundaryNotice: 'On the free plan, messages from the last {days} days are visible',
    boundaryNoticeUnknown: 'On the free plan, older messages are not visible',
    noVisibleMessages: 'No visible messages',
    hiddenByPlan: 'This message is not visible on the current plan',
  },
  tr: {
    boundaryNotice: 'Ücretsiz planda son {days} günün mesajları görünür',
    boundaryNoticeUnknown: 'Ücretsiz planda eski mesajlar görünmez',
    noVisibleMessages: 'Görünür mesaj yok',
    hiddenByPlan: 'Bu mesaj mevcut planda görünmüyor',
  },
};
