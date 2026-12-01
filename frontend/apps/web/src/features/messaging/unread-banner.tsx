import { useTranslate } from '@/shared/locale';
import { messages } from './messages';
import { MAX_UNREAD } from './read-state';

/**
 * docs/design: Unread, the bar over the log: how many messages came since when, "mark read" and "go to the first unread
 * one". It is drawn from the read position as it was when the conversation was opened, and stays while it is open.
 */
export function UnreadBanner({
  count,
  since,
  onMarkRead,
  onGoToFirst,
}: {
  count: number;
  /** "10:12'den beri" / "since 10:12": when the first unread message came, if it is known. */
  since: string | undefined;
  onMarkRead: () => void;
  onGoToFirst: (() => void) | undefined;
}) {
  const t = useTranslate(messages);
  const label =
    count === 1 ? t('unreadBannerOne') : t('unreadBanner', { count: count >= MAX_UNREAD ? '99+' : count });
  return (
    <div className="bm-unread-bar">
      <p className="bm-unread-bar__text">{since ? `${label} · ${since}` : label}</p>
      <button type="button" onClick={onMarkRead}>
        {t('markRead')}
      </button>
      {onGoToFirst && (
        <button type="button" onClick={onGoToFirst}>
          {t('goToFirstUnread')}
        </button>
      )}
    </div>
  );
}
