import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { MAX_UNREAD } from '../read-state';

/** The unread count of a row (stops at "99+"), or the dot that says there is activity where read state is off. */
export function UnreadMarks({ count, dot }: { count: number; dot: boolean }) {
  const t = useTranslate(messages);
  return (
    <>
      {count > 0 && (
        <span className="bm-badge">
          <span aria-hidden="true">{count >= MAX_UNREAD ? '99+' : count}</span>
          <span className="bm-sr-only">
            {count >= MAX_UNREAD
              ? t('unreadMessagesMore')
              : count === 1
                ? t('unreadMessagesOne')
                : t('unreadMessagesMany', { count })}
          </span>
        </span>
      )}
      {dot && (
        <span className="bm-dot">
          <span className="bm-sr-only">{t('newActivity')}</span>
        </span>
      )}
    </>
  );
}
