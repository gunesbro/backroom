import { memo } from 'react';
import { formatDateTime, type Locale } from '@backroom/i18n';
import { Icon } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import type { Message } from './api';
import { messages } from './messages';

/** What the list can do with pins (Phase 2 step 10); absent: no pin button (the mark is still drawn). */
export type MessagePinning = {
  /** Pins the message, or takes its pin away. */
  toggle: (message: Message) => void;
};

/**
 * "Pinned" under the author line of a pinned message; hovering it (or reading it with a screen reader) says who
 * pinned the message and when (members see this, docs/contracts/phase-2.md; nothing is posted in the channel). Nothing
 * is drawn when the server sent no `pinned` (its flag is off) or the message is not pinned.
 */
export const PinMark = memo(function PinMark({
  message,
  nameOf,
  locale,
}: {
  message: Message;
  /** The name of the pinner if the client knows it. */
  nameOf: (accountId: string) => string;
  locale: Locale;
}) {
  const t = useTranslate(messages);
  const pinned = message.pinned;
  if (!pinned) return null;
  const detail = t('pinnedByAt', {
    name: nameOf(pinned.by),
    date: formatDateTime(new Date(pinned.at), locale),
  });
  return (
    <p className="bm-pinmark" title={detail}>
      <Icon name="pin" size={12} />
      <span>{t('pinned')}</span>
      <span className="bm-sr-only"> · {detail}</span>
    </p>
  );
});
