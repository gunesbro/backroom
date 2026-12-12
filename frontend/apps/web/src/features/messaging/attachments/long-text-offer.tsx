import { useId, useState, type MouseEvent } from 'react';
import { useTranslate } from '@/shared/locale';
import { attachmentMessages } from './attachments-messages';
import './attachments.css';

/**
 * The two buttons swap places: after "Attach as .txt file" is pressed, "Put the text back" appears at the same spot,
 * and the second click of a double click would press it. A pointer click (a keyboard or assistive technology click has
 * `detail` 0) right after the button appeared is not meant for it and is ignored.
 */
const SETTLE_MS = 600;

/** Returns the click handler of a button that ignores pointer clicks while it is new. */
function useSettledClick(action: () => void) {
  // The time the button appeared (the lazy initial value is computed once, when the button is first drawn).
  const [shownAt] = useState(() => performance.now());
  const settling = () => performance.now() - shownAt < SETTLE_MS;
  return {
    onClick: (event: MouseEvent) => {
      if (event.detail > 0 && settling()) return;
      action();
    },
    // The press of the second click must not move the focus from the field to the button either (the next typed space
    // would press it).
    onMouseDown: (event: MouseEvent) => {
      if (settling()) event.preventDefault();
    },
  };
}

/**
 * The offer above the composer's toolbar when the text is over the limit: attach it as a `.txt` file instead. The
 * person decides; nothing happens until the button is pressed.
 */
export function LongTextOffer({ lostStyles, onAccept }: { lostStyles: boolean; onAccept: () => void }) {
  const t = useTranslate(attachmentMessages);
  const textId = useId();
  const settled = useSettledClick(onAccept);
  return (
    <div className="bm-longtext" role="group" aria-labelledby={textId}>
      <p id={textId} className="bm-longtext__text">
        {t('longTextOffer')}
        {lostStyles ? ` ${t('longTextPlain')}` : ''}
      </p>
      <button type="button" className="bm-file__button" {...settled}>
        {t('longTextButton')}
      </button>
    </div>
  );
}

/** After the text was set aside as a file: says so and offers to take it back (the file is removed then). */
export function LongTextNote({ name, onUndo }: { name: string; onUndo: () => void }) {
  const t = useTranslate(attachmentMessages);
  const settled = useSettledClick(onUndo);
  return (
    <div className="bm-longtext">
      <p className="bm-longtext__text">{t('longTextConverted', { name })}</p>
      <button type="button" className="bm-file__button" {...settled}>
        {t('longTextUndo')}
      </button>
    </div>
  );
}
