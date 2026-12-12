import { useId } from 'react';
import { useTranslate } from '@/shared/locale';
import { attachmentMessages } from './attachments-messages';
import './attachments.css';

/**
 * The offer above the composer's toolbar when the text is over the limit: send it as a `.txt` file instead. Loaded only
 * then. The person decides; nothing happens until the button is pressed.
 */
export function LongTextOffer({ formatted, onAccept }: { formatted: boolean; onAccept: () => void }) {
  const t = useTranslate(attachmentMessages);
  const textId = useId();
  return (
    <div className="bm-longtext" role="group" aria-labelledby={textId}>
      <p id={textId} className="bm-longtext__text">
        {t('longTextOffer')}
        {formatted ? ` ${t('longTextPlain')}` : ''}
      </p>
      <button type="button" className="bm-file__button" onClick={onAccept}>
        {t('longTextButton')}
      </button>
    </div>
  );
}

/** After the text was set aside as a file: says so and offers to take it back (the file is removed then). */
export function LongTextNote({ name, onUndo }: { name: string; onUndo: () => void }) {
  const t = useTranslate(attachmentMessages);
  return (
    <div className="bm-longtext">
      <p className="bm-longtext__text">{t('longTextConverted', { name })}</p>
      <button type="button" className="bm-file__button" onClick={onUndo}>
        {t('longTextUndo')}
      </button>
    </div>
  );
}
