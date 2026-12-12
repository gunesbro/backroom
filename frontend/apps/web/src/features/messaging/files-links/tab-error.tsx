import { useEffect, useRef } from 'react';
import { Alert, Button } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';

/**
 * A change that failed while another tab than the messages is open (an unpin in the Pinned tab): the message view,
 * where such errors are drawn, is not reachable then, so the error is drawn over the tab. The focus goes to its button
 * (the button that was pressed is gone with its row), and closing it hands the focus back to the tab row.
 */
export function TabError({ text, onClose }: { text: string; onClose: () => void }) {
  const t = useTranslate(messages);
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => {
    box.current?.querySelector('button')?.focus();
  }, [text]);
  return (
    <div ref={box} className="bm-stack bm-tabs__error">
      <Alert>{text}</Alert>
      <Button onClick={onClose}>{t('close')}</Button>
    </div>
  );
}
