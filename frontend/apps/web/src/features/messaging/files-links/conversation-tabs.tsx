import { useEffect, type KeyboardEvent } from 'react';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { filesLinksMessages } from './files-links-messages';
import { panelId, tabId, type MainTab } from './tab-ids';
import './files-links.css';

/**
 * The row of tabs under the conversation's title (docs/design: SearchFiles, screen 2): Mesajlar, Dosyalar,
 * Bağlantılar, Sabitlenenler. The tabs are one stop of the Tab key and the arrow keys, Home and End move between them
 * (roving tabindex, the tab opens as it gets the focus). No counts: the cell has none.
 */
export function ConversationTabs({
  base,
  tabs,
  selected,
  onSelect,
  buttons,
}: {
  base: string;
  tabs: readonly MainTab[];
  selected: MainTab;
  onSelect: (tab: MainTab) => void;
  /** The buttons by tab, so the caller can put the focus on one. */
  buttons: { current: Map<MainTab, HTMLButtonElement> };
}) {
  const t = useTranslate(filesLinksMessages);
  const tm = useTranslate(messages);
  const label: Record<MainTab, string> = {
    messages: t('messages'),
    pins: tm('pins'),
    files: t('files'),
    links: t('links'),
  };

  // In a narrow window the row scrolls sideways; the chosen tab is brought into view.
  useEffect(() => {
    const button = buttons.current.get(selected);
    if (button && typeof button.scrollIntoView === 'function') {
      button.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    }
  }, [selected, buttons]);

  const move = (event: KeyboardEvent, from: MainTab) => {
    const at = tabs.indexOf(from);
    const next =
      event.key === 'ArrowRight'
        ? tabs[(at + 1) % tabs.length]
        : event.key === 'ArrowLeft'
          ? tabs[(at - 1 + tabs.length) % tabs.length]
          : event.key === 'Home'
            ? tabs[0]
            : event.key === 'End'
              ? tabs[tabs.length - 1]
              : undefined;
    if (!next) return;
    event.preventDefault();
    onSelect(next);
    buttons.current.get(next)?.focus();
  };

  return (
    <div role="tablist" aria-label={t('tabsLabel')} className="bm-tabrow">
      {tabs.map((name) => (
        <button
          key={name}
          ref={(button) => {
            if (button) buttons.current.set(name, button);
            else buttons.current.delete(name);
          }}
          type="button"
          role="tab"
          id={tabId(base, name)}
          aria-selected={selected === name}
          aria-controls={panelId(base, name)}
          tabIndex={selected === name ? 0 : -1}
          className="bm-tabrow__tab"
          onClick={() => {
            onSelect(name);
          }}
          onKeyDown={(event) => {
            move(event, name);
          }}
        >
          {label[name]}
        </button>
      ))}
    </div>
  );
}
