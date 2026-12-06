import { memo } from 'react';
import { formatDateTime, type Locale } from '@backroom/i18n';
import { Icon } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import type { Message } from '../api';
import { savedMessages } from './saved-messages';

/**
 * "Kaydedildi" under the author line of a message the person saved, with the time of its pending reminder. It is the
 * person's own state: nobody else sees it. Nothing is drawn for a message that is not saved.
 */
export const SavedMark = memo(function SavedMark({ message, locale }: { message: Message; locale: Locale }) {
  const t = useTranslate(savedMessages);
  const saved = message.saved;
  if (!saved) return null;
  return (
    <p className="bm-savedmark">
      <Icon name="bookmark" size={12} />
      <span>
        {saved.remindAt === undefined
          ? t('savedMark')
          : t('savedMarkReminder', { time: formatDateTime(new Date(saved.remindAt), locale) })}
      </span>
    </p>
  );
});
