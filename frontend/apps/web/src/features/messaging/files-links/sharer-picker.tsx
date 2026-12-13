import {
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type CSSProperties,
  type KeyboardEvent,
} from 'react';
import { Avatar, Icon, Spinner, Status } from '@backroom/ui';
import { useLocale, useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { filesLinksMessages } from './files-links-messages';

export type Sharer = { accountId: string; name: string };

/** Rows drawn at most; a longer match is narrowed by typing more of the name. */
const MAX_SHOWN = 50;

/**
 * The "Paylaşan" chip of the Files tab: a button that opens a small search list of the conversation's people (not the
 * whole organization's). Picking one filters the files to those the person shared; "Anyone" clears it. The list
 * is searched by name here; nobody's address is shown or searched.
 */
export function SharerPicker({
  people,
  loading,
  selected,
  selectedName,
  onOpenChange,
  onSelect,
}: {
  people: readonly Sharer[];
  /** More of the conversation's members are still being read. */
  loading: boolean;
  selected: string | undefined;
  selectedName: string;
  /** Told when the list opens and closes: the members are read only while it is open. */
  onOpenChange: (open: boolean) => void;
  onSelect: (accountId: string | undefined) => void;
}) {
  const t = useTranslate(filesLinksMessages);
  const tm = useTranslate(messages);
  const locale = useLocale();
  const popoverId = useId();
  const [open, setOpen] = useState(false);
  const [search, setSearch] = useState('');
  const button = useRef<HTMLButtonElement>(null);
  const field = useRef<HTMLInputElement>(null);
  useEffect(() => {
    onOpenChange(open);
  }, [open, onOpenChange]);
  const root = useRef<HTMLDivElement>(null);
  // The list is fixed to the window (no ancestor can cut it) and kept inside it: under the chip, moved in from the
  // edges, and no taller than the room below.
  const [place, setPlace] = useState<CSSProperties | undefined>();
  useLayoutEffect(() => {
    if (!open) return;
    const fit = () => {
      const chip = button.current?.getBoundingClientRect();
      if (!chip) return;
      const margin = 8;
      const width = Math.min(260, window.innerWidth - 2 * margin);
      const left = Math.max(margin, Math.min(chip.left, window.innerWidth - width - margin));
      const top = Math.min(chip.bottom + 4, window.innerHeight - 96);
      setPlace({
        insetBlockStart: top,
        insetInlineStart: left,
        width,
        maxHeight: `min(24rem, ${String(Math.max(96, window.innerHeight - top - margin))}px)`,
      });
    };
    fit();
    window.addEventListener('resize', fit);
    return () => {
      window.removeEventListener('resize', fit);
    };
  }, [open]);
  useEffect(() => {
    if (open) field.current?.focus({ preventScroll: true });
  }, [open]);
  // A click or focus outside closes it.
  useEffect(() => {
    if (!open) return;
    const away = (event: Event) => {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false);
    };
    document.addEventListener('pointerdown', away);
    return () => {
      document.removeEventListener('pointerdown', away);
    };
  }, [open]);

  const matches = useMemo(() => {
    const needle = search.trim().toLocaleLowerCase(locale);
    return needle === ''
      ? people
      : people.filter((person) => person.name.toLocaleLowerCase(locale).includes(needle));
  }, [people, search, locale]);
  const shown = matches.slice(0, MAX_SHOWN);

  const close = (returnFocus: boolean) => {
    setOpen(false);
    setSearch('');
    if (returnFocus) button.current?.focus();
  };
  const choose = (accountId: string | undefined) => {
    onSelect(accountId);
    close(true);
  };

  return (
    <div
      ref={root}
      className="bm-tabs__sharer"
      onBlur={(event) => {
        // Tabbing (or clicking) out of the chip and its list closes the list.
        if (open && !(event.relatedTarget instanceof Node && root.current?.contains(event.relatedTarget))) {
          close(false);
        }
      }}
      onKeyDown={(event: KeyboardEvent) => {
        if (event.key !== 'Escape' || !open) return;
        event.stopPropagation();
        close(true);
      }}
    >
      <button
        ref={button}
        type="button"
        className="bm-tabs__chip"
        aria-expanded={open}
        aria-controls={open ? popoverId : undefined}
        aria-pressed={selected !== undefined}
        onClick={() => {
          setOpen((now) => !now);
        }}
      >
        {selected === undefined ? t('sharedBy') : `${t('sharedBy')}: ${selectedName}`}{' '}
        <Icon name="chevronDown" size={12} />
      </button>
      {open && (
        <div
          id={popoverId}
          role="group"
          aria-label={t('sharedByPeople')}
          className="bm-tabs__popover"
          style={place}
        >
          <input
            ref={field}
            type="search"
            className="ph-input"
            value={search}
            maxLength={200}
            autoComplete="off"
            placeholder={tm('searchPeople')}
            aria-label={tm('searchPeople')}
            onChange={(event) => {
              setSearch(event.target.value);
            }}
          />
          <ul className="bm-tabs__people">
            <li>
              <button
                type="button"
                className="bm-tabs__person"
                aria-pressed={selected === undefined}
                onClick={() => {
                  choose(undefined);
                }}
              >
                {t('sharedByAnyone')}
              </button>
            </li>
            {shown.map((person) => (
              <li key={person.accountId}>
                <button
                  type="button"
                  className="bm-tabs__person"
                  aria-pressed={selected === person.accountId}
                  onClick={() => {
                    choose(person.accountId);
                  }}
                >
                  <Avatar name={person.name} toneKey={person.accountId} size="sm" />
                  <span>{person.name}</span>
                </button>
              </li>
            ))}
          </ul>
          {loading && (
            <Status>
              <Spinner />
              {tm('loading')}
            </Status>
          )}
          {!loading && shown.length === 0 && <p className="ph-muted">{tm('noPeopleFound')}</p>}
          {matches.length > MAX_SHOWN && (
            <p className="ph-muted bm-tabs__hint">{tm('morePeopleMatch', { count: MAX_SHOWN })}</p>
          )}
        </div>
      )}
    </div>
  );
}
