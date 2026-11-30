import { useState } from 'react';
import type { RealtimeClient } from '@backroom/realtime';
import { useTranslate } from '@/shared/locale';
import { messages } from './messages';
import { useTyping } from './use-typing';

/**
 * The line above the composer that says who is typing: one name, two names, or "several people" from three on.
 * It follows the typing events itself (the owner mounts it only while the flag is on). Its row is always there (no jump when it fills). The visible line is hidden from screen readers; a separate polite
 * region says it once when somebody starts typing and stays quiet until nobody types any more, so a changing list of
 * names does not read out again and again.
 */
export function TypingIndicator({
  client,
  orgId,
  conversationId,
  ownAccountId,
  nameOf,
}: {
  client: RealtimeClient | null;
  orgId: string;
  conversationId: string;
  ownAccountId: string | undefined;
  nameOf: (accountId: string) => string;
}) {
  const t = useTranslate(messages);
  // The subscription is here, so a start or stop of typing re-renders this line only, not the conversation.
  const typing = useTyping({ client, orgId, conversationId, ownAccountId, enabled: true });
  const [first, second] = typing;
  const text =
    first === undefined
      ? ''
      : typing.length === 1
        ? t('typingOne', { name: nameOf(first) })
        : second !== undefined && typing.length === 2
          ? t('typingTwo', { first: nameOf(first), second: nameOf(second) })
          : t('typingSeveral');

  // Adjusting state while rendering (not in an effect): the region is filled when a burst starts and emptied when it ends.
  const [announced, setAnnounced] = useState('');
  if (text === '' && announced !== '') setAnnounced('');
  else if (text !== '' && announced === '') setAnnounced(text);

  return (
    <div className="bm-typing">
      <p className="bm-typing__text" aria-hidden="true">
        {text}
      </p>
      <div className="bm-sr-only" role="status" aria-live="polite">
        {announced}
      </div>
    </div>
  );
}
