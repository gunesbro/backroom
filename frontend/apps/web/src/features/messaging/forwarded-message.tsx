import { useId } from 'react';
import { formatMessageTime, type Locale } from '@backroom/i18n';
import { Avatar, Icon } from '@backroom/ui';
import { config } from '@/config';
import { useTranslate } from '@/shared/locale';
import type { Forward, Message } from './api';
import { planLimitsMessages } from './plan-limits/plan-limits-messages';
import { messages, type MessageKey } from './messages';
import { MessageBody } from './rich-text/message-blocks';

/** What the copy can do with its original: go to it. Absent: no link is drawn, whatever the server sent. */
export type MessageForwarding = {
  /** Opens the forward dialog for a message (a copy is forwarded as its original, by the server). */
  open?: ((message: Message) => void) | undefined;
  /** Goes to the original of a copy the reader can read: its conversation, its thread through the root. */
  goToOriginal?: ((forward: Forward, copyId: string) => void) | undefined;
};

type Translate = (key: MessageKey, values?: Readonly<Record<string, string | number>>) => string;

/** The source of a copy as the label says it: "# genel", "Özel kanal" or "Doğrudan mesaj". */
function sourceLabel(forward: Forward, t: Translate): string {
  switch (forward.source.kind) {
    case 'public_channel':
      return forward.source.name ? `# ${forward.source.name}` : t('forwardChannel');
    case 'private_channel':
      return t('privateChannel');
    case 'dm':
      return t('forwardDirectMessage');
  }
}

/**
 * A forwarded copy (docs/design: Forward, "2 · Veli Yılmaz ile DM'de görünümü"): the forwarder's note, then a box with
 * the original's author, where and when it was posted, its content as it is now, and a link to it when the reader may
 * read it. A deleted original is a dashed line of text and nothing of its author. The source of a private channel or
 * a direct message is never named.
 */
export function ForwardedContent({
  message,
  forward,
  nameOf,
  mentionName,
  locale,
  onGoToOriginal,
}: {
  message: Message;
  forward: Forward;
  nameOf: (accountId: string) => string;
  mentionName?: ((accountId: string) => string | undefined) | undefined;
  locale: Locale;
  onGoToOriginal: (() => void) | undefined;
}) {
  const t = useTranslate(messages);
  const tp = useTranslate(planLimitsMessages);
  const labelId = useId();
  const kindId = useId();
  const note = message.text;
  const noteBody =
    note === '' ? null : config.richTextEnabled ? (
      <MessageBody
        blocks={message.noteBlocks}
        text={note}
        sending={false}
        {...(mentionName ? { mentionName } : {})}
      />
    ) : (
      <p className="bm-text">{note}</p>
    );

  // Plan limits (step 20): the original is outside the visible history. Nothing of it is drawn (the server sent none).
  if (forward.hidden === true && config.planLimitsEnabled) {
    return (
      <>
        {noteBody}
        <p className="bm-forward bm-forward--deleted">{tp('hiddenByPlan')}</p>
      </>
    );
  }

  if (forward.deleted) {
    return (
      <>
        {noteBody}
        <p className="bm-forward bm-forward--deleted">{t('forwardedDeleted')}</p>
      </>
    );
  }

  const authorId = forward.authorAccountId ?? '';
  const author = authorId === '' ? t('member') : nameOf(authorId);
  const source = sourceLabel(forward, t);
  const time = forward.createdAt ? formatMessageTime(new Date(forward.createdAt), locale, new Date()) : '';
  const text = forward.text ?? '';
  return (
    <>
      {noteBody}
      <div className="bm-forward" role="group" aria-labelledby={`${kindId} ${labelId}`}>
        <p className="bm-forward__label" id={kindId}>
          <Icon name="forward" size={14} /> {t('forwarded')}
        </p>
        <p className="bm-forward__head" id={labelId}>
          <Avatar name={author} toneKey={authorId} size="sm" />
          <b>{author}</b>
          <span className="ph-muted bm-forward__source">
            {forward.source.kind === 'private_channel' && <Icon name="lock" size={11} />}
            {source}
            {time !== '' && <> · {time}</>}
          </span>
        </p>
        {config.richTextEnabled ? (
          <MessageBody
            blocks={forward.blocks}
            text={text}
            sending={false}
            {...(mentionName ? { mentionName } : {})}
          />
        ) : (
          <p className="bm-text">{text}</p>
        )}
        {onGoToOriginal && forward.originalMessageId && (
          <button type="button" className="bm-forward__link" onClick={onGoToOriginal}>
            {t('goToOriginal')}
          </button>
        )}
      </div>
    </>
  );
}
