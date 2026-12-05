import {
  memo,
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
  type DragEvent,
  type ReactNode,
} from 'react';
import { Alert, Avatar, Icon, LinkButton, MenuButton, type MenuEntry } from '@backroom/ui';
import { useLocale, useTranslate } from '@/shared/locale';
import type { Channel } from '../api';
import { ChannelMark } from '../channel-mark';
import { messages } from '../messages';
import { SectionNameDialog } from './section-name-dialog';
import type { SidebarActions } from './sidebar-actions';
import { sidebarErrorText } from './sidebar-errors';
import { sidebarMessages } from './sidebar-messages';
import { buildSections, nextMuteEnd, type SectionCache, type SectionView } from './sidebar-model';
import { MAX_ITEM_CHOICES, type SectionMax, type SidebarSection } from './types';
import { readStateOf } from './read-state-of';
import { UnreadMarks } from './unread-marks';
import './sidebar.css';

const DRAG_TYPE = 'application/x-backroom-conversation';

/** What the channels and direct messages sections get from the shell around the sidebar (their buttons and footers). */
export type BuiltinExtras = {
  /** Buttons next to the section's options button (add, new message). */
  actions: ReactNode;
  /** Below the section's rows (browse, "show more", add). */
  footer: ReactNode;
  /** Shown while the section has no rows and is not collapsed. */
  empty?: ReactNode;
};

type Dialog = { kind: 'create'; thenMove?: string } | { kind: 'rename'; section: SidebarSection };

/**
 * The sidebar's sections (docs/design: Sections; docs/contracts/phase-2.md, "Sidebar (personal)"): the two built-in
 * ones and the person's own, each with its own collapse, filter, order and limit. Conversations move between sections
 * by dragging or by the row's menu.
 */
export function PersonalSections({
  sections,
  conversations,
  selectedId,
  activity,
  describe,
  onSelect,
  actions,
  error,
  onDismissError,
  channels,
  directMessages,
}: {
  sections: readonly SidebarSection[];
  conversations: readonly Channel[];
  selectedId: string | undefined;
  activity: ReadonlySet<string>;
  /** What a row is called, and how many people a group has (undefined for a DM and for a channel). */
  describe: (conversation: Channel) => { title: string; people: number | undefined };
  onSelect: (channel: Channel) => void;
  actions: SidebarActions;
  error: unknown;
  onDismissError: () => void;
  channels: BuiltinExtras;
  /** Absent while direct messages are off: their section is not drawn. */
  directMessages: BuiltinExtras | undefined;
}) {
  const t = useTranslate(sidebarMessages);
  const tMain = useTranslate(messages);
  const locale = useLocale();
  const collator = useMemo(() => new Intl.Collator(locale), [locale]);
  const [dialog, setDialog] = useState<Dialog | undefined>();
  const [cache] = useState<SectionCache>(() => new Map());
  // Timed mutes end while the page is open: one timer looks again at the next end (and again after that).
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const end = nextMuteEnd(conversations, Date.now());
    if (end === undefined) return;
    const timer = setTimeout(
      () => {
        setNow(Date.now());
      },
      Math.min(end - Date.now() + 50, MAX_TIMER_MS),
    );
    return () => {
      clearTimeout(timer);
    };
  }, [conversations, now]);
  const titleOf = useCallback((channel: Channel) => describe(channel).title, [describe]);
  const unread = useCallback(
    (channel: Channel) => {
      if (channel.id === selectedId) return false;
      const readState = readStateOf(channel);
      return readState ? readState.unreadCount > 0 : activity.has(channel.id);
    },
    [selectedId, activity],
  );
  const views = useMemo(
    () =>
      buildSections({
        sections,
        conversations,
        selectedId,
        isUnread: unread,
        titleOf,
        collator,
        cache,
        now,
      }),
    [sections, conversations, selectedId, unread, titleOf, collator, cache, now],
  );
  // Sections that are not drawn (direct messages while they are off) do not count as neighbors.
  const hiddenSections = useMemo(() => (directMessages ? NONE : ['dms']), [directMessages]);
  const shown = useMemo(
    () => views.filter(({ section }) => !hiddenSections.includes(section.id)),
    [views, hiddenSections],
  );
  const customIds = useMemo(
    () => new Set(sections.filter(({ kind }) => kind === 'custom').map(({ id }) => id)),
    [sections],
  );
  // What the handlers below need to know about the conversations, without changing with every event.
  const known = useRef<ReadonlyMap<string, Channel>>(new Map());
  const customRef = useRef(customIds);
  useEffect(() => {
    known.current = new Map(conversations.map((item) => [item.id, item]));
    customRef.current = customIds;
  });
  const personalSectionOf = useCallback((id: string): string | null | undefined => {
    const item = known.current.get(id);
    if (!item) return undefined;
    const sectionId = item.prefs?.sectionId;
    return sectionId && customRef.current.has(sectionId) ? sectionId : null;
  }, []);
  const root = useRef<HTMLDivElement>(null);
  const rowOf = (id: string) =>
    Array.from(root.current?.querySelectorAll<HTMLElement>('[data-conversation-id]') ?? []).find(
      (element) => element.dataset.conversationId === id,
    );
  const sectionOf = (id: string) =>
    Array.from(root.current?.querySelectorAll<HTMLElement>('[data-section-id]') ?? []).find(
      (element) => element.dataset.sectionId === id,
    );
  const focusAfterMove = useRef<{ id: string; sectionId: string } | undefined>(undefined);
  // After a move the row is drawn in its new section: focus follows it (or the section's heading when it is not drawn).
  useEffect(() => {
    const target = focusAfterMove.current;
    if (!target) return;
    focusAfterMove.current = undefined;
    (
      rowOf(target.id)?.querySelector<HTMLElement>('.bm-item') ??
      sectionOf(target.sectionId)?.querySelector<HTMLElement>('.bm-section__toggle')
    )?.focus();
  }, [views]);
  const moveConversation = useCallback(
    (id: string, sectionId: string | null) => {
      const current = personalSectionOf(id);
      if (current === undefined || current === sectionId) return;
      const item = known.current.get(id);
      focusAfterMove.current = {
        id,
        sectionId: sectionId ?? (item?.kind === 'dm' || item?.kind === 'group_dm' ? 'dms' : 'channels'),
      };
      actions.moveToSection(id, sectionId);
    },
    [actions, personalSectionOf],
  );
  const hideConversation = useCallback(
    (id: string) => {
      // The row goes away: focus moves to the next row, else the previous one, else the section's heading.
      const row = rowOf(id);
      const neighbor = row?.nextElementSibling ?? row?.previousElementSibling;
      (
        neighbor?.querySelector<HTMLElement>('.bm-item') ??
        row?.closest('section')?.querySelector<HTMLElement>('.bm-section__toggle')
      )?.focus();
      actions.hide(id);
    },
    [actions],
  );
  /** The personal sections a conversation can be moved to (not one that is still being created). */
  const targets = useMemo(
    () =>
      sections
        .filter(({ kind, id }) => kind === 'custom' && !id.startsWith('pending-'))
        .map(({ id, name }) => ({ id, name: name ?? '' })),
    [sections],
  );
  const newSectionFor = useCallback((conversationId: string) => {
    setDialog({ kind: 'create', thenMove: conversationId });
  }, []);
  const openCreate = useCallback(() => {
    setDialog({ kind: 'create' });
  }, []);
  const openRename = useCallback((section: SidebarSection) => {
    setDialog({ kind: 'rename', section });
  }, []);

  return (
    <div ref={root} className="bm-psections">
      {error !== undefined && (
        <div className="bm-stack bm-sidebar-error">
          <Alert>{sidebarErrorText(error, t, tMain, locale)}</Alert>
          <LinkButton onClick={onDismissError}>{tMain('close')}</LinkButton>
        </div>
      )}
      {shown.map((view) => {
        const extras =
          view.section.kind === 'channels'
            ? channels
            : view.section.kind === 'dms'
              ? directMessages
              : undefined;
        return (
          <SectionBlock
            key={view.section.id}
            view={view}
            first={shown[0]?.section.id === view.section.id}
            last={shown.at(-1)?.section.id === view.section.id}
            hiddenSections={hiddenSections}
            personalSectionOf={personalSectionOf}
            onMove={moveConversation}
            onHide={hideConversation}
            extras={extras}
            selectedId={selectedId}
            activity={activity}
            describe={describe}
            targets={targets}
            actions={actions}
            onSelect={onSelect}
            onNewSection={newSectionFor}
            onCreate={openCreate}
            onRename={openRename}
          />
        );
      })}
      {dialog && (
        <SectionNameDialog
          mode={dialog.kind}
          initialName={dialog.kind === 'rename' ? (dialog.section.name ?? '') : ''}
          onSubmit={(name) => {
            if (dialog.kind === 'rename') void actions.renameSection(dialog.section.id, name);
            else void actions.createSection(name, dialog.thenMove);
          }}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      )}
    </div>
  );
}

const NONE: readonly string[] = [];
/** The longest delay a timer takes (a signed 32-bit number of milliseconds). */
const MAX_TIMER_MS = 2 ** 31 - 1;
const MAX_LABELS: readonly SectionMax[] = [...MAX_ITEM_CHOICES, null];

const SectionBlock = memo(function SectionBlock({
  view,
  first,
  last,
  hiddenSections,
  personalSectionOf,
  onMove,
  onHide,
  extras,
  selectedId,
  activity,
  describe,
  targets,
  actions,
  onSelect,
  onNewSection,
  onCreate,
  onRename,
}: {
  view: SectionView;
  first: boolean;
  last: boolean;
  hiddenSections: readonly string[];
  /** The personal section a known conversation is in (null: none); undefined for an id that is not in the list. */
  personalSectionOf: (conversationId: string) => string | null | undefined;
  onMove: (conversationId: string, sectionId: string | null) => void;
  onHide: (conversationId: string) => void;
  extras: BuiltinExtras | undefined;
  selectedId: string | undefined;
  activity: ReadonlySet<string>;
  describe: (conversation: Channel) => { title: string; people: number | undefined };
  targets: readonly { id: string; name: string }[];
  actions: SidebarActions;
  onSelect: (channel: Channel) => void;
  onNewSection: (conversationId: string) => void;
  onCreate: () => void;
  onRename: (section: SidebarSection) => void;
}) {
  const t = useTranslate(sidebarMessages);
  const tMain = useTranslate(messages);
  const headingId = useId();
  const listId = useId();
  const { section, rows } = view;
  const custom = section.kind === 'custom';
  const pending = section.id.startsWith('pending-');
  const name = custom
    ? (section.name ?? '')
    : tMain(section.kind === 'channels' ? 'channels' : 'directMessages');
  const [over, setOver] = useState(false);

  const entries = useMemo<MenuEntry[]>(() => {
    const choice = (id: string, label: string, checked: boolean, onSelectItem: () => void): MenuEntry => ({
      kind: 'item',
      id,
      label,
      checked,
      onSelect: onSelectItem,
    });
    const list: MenuEntry[] = [
      {
        kind: 'group',
        id: 'show',
        label: t('show'),
        entries: [
          choice('show-all', t('showAll'), section.show === 'all', () => {
            actions.changeSection(section.id, { show: 'all' });
          }),
          choice('show-unread', t('showUnread'), section.show === 'unread', () => {
            actions.changeSection(section.id, { show: 'unread' });
          }),
        ],
      },
      {
        kind: 'group',
        id: 'sort',
        label: t('sortBy'),
        entries: [
          choice('sort-recent', t('sortRecent'), section.sort === 'recent', () => {
            actions.changeSection(section.id, { sort: 'recent' });
          }),
          choice('sort-name', t('sortName'), section.sort === 'name', () => {
            actions.changeSection(section.id, { sort: 'name' });
          }),
        ],
      },
      {
        kind: 'group',
        id: 'max',
        label: t('maxItems'),
        entries: [
          ...MAX_LABELS.map((max) =>
            choice(
              `max-${String(max)}`,
              max === null ? t('maxAll') : String(max),
              section.maxItems === max,
              () => {
                actions.changeSection(section.id, { maxItems: max });
              },
            ),
          ),
          { kind: 'item', id: 'max-note', label: t('maxNote'), disabled: true },
        ],
      },
      { kind: 'separator', id: 'sep-new' },
      { kind: 'item', id: 'new', label: t('newSection'), onSelect: onCreate },
      { kind: 'item', id: 'collapse-all', label: t('collapseAll'), onSelect: actions.collapseAll },
    ];
    if (!first) {
      list.push({
        kind: 'item',
        id: 'up',
        label: t('moveSectionUp'),
        onSelect: () => {
          actions.moveSection(section.id, -1, hiddenSections);
        },
      });
    }

    if (!last) {
      list.push({
        kind: 'item',
        id: 'down',
        label: t('moveSectionDown'),
        onSelect: () => {
          actions.moveSection(section.id, 1, hiddenSections);
        },
      });
    }

    if (custom) {
      list.push(
        { kind: 'separator', id: 'sep-edit' },
        {
          kind: 'item',
          id: 'rename',
          label: t('renameSection'),
          onSelect: () => {
            onRename(section);
          },
        },
        {
          kind: 'item',
          id: 'delete',
          label: t('deleteSection'),
          danger: true,
          onSelect: () => {
            actions.deleteSection(section.id);
          },
        },
      );
    }

    return list;
  }, [section, custom, first, last, hiddenSections, actions, onCreate, onRename, t]);

  // Dropping a conversation on a section: a personal one takes it, a built-in one gives it back to its own kind's place.
  const accepts = (event: DragEvent) => event.dataTransfer.types.includes(DRAG_TYPE);
  const onDragOver = (event: DragEvent) => {
    if (pending || !accepts(event)) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = 'move';
    setOver(true);
  };
  const onDrop = (event: DragEvent) => {
    setOver(false);
    if (pending || !accepts(event)) return;
    event.preventDefault();
    const id = event.dataTransfer.getData(DRAG_TYPE);
    // Something that is not one of the person's conversations, or one that is already there, changes nothing.
    if (id && personalSectionOf(id) !== undefined) onMove(id, custom ? section.id : null);
  };

  return (
    <section
      aria-labelledby={headingId}
      data-section-id={section.id}
      className={over ? 'bm-psection bm-psection--over' : 'bm-psection'}
      onDragOver={onDragOver}
      onDragLeave={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setOver(false);
      }}
      onDrop={onDrop}
    >
      <div className="bm-section">
        <h2 id={headingId} className="bm-section__title">
          <button
            type="button"
            className="bm-section__toggle"
            disabled={pending}
            aria-expanded={!section.collapsed}
            aria-controls={listId}
            onClick={() => {
              actions.changeSection(section.id, { collapsed: !section.collapsed });
            }}
          >
            <Icon name={section.collapsed ? 'chevronRight' : 'chevronDown'} size={12} />
            {name}
          </button>
        </h2>
        {!pending && (
          <MenuButton
            label={t('sectionOptionsOf', { name })}
            button={<Icon name="more" size={14} />}
            buttonClassName="bm-section__action"
            menuClassName="bm-menu"
            placement="auto"
            entries={entries}
          />
        )}
        {extras?.actions}
      </div>
      {!section.collapsed && rows.length === 0 && extras?.empty}
      <ul id={listId} className="bm-list">
        {rows.map(({ channel, unread, starred, muted }) => {
          const { title, people } = describe(channel);
          return (
            <PersonalRow
              key={channel.id}
              channel={channel}
              title={title}
              people={people}
              current={channel.id === selectedId}
              unread={unread}
              newActivity={activity.has(channel.id)}
              starred={starred}
              muted={muted}
              inPersonalSection={custom ? section.id : undefined}
              targets={targets}
              actions={actions}
              onMove={onMove}
              onHide={onHide}
              onSelect={onSelect}
              onNewSection={onNewSection}
            />
          );
        })}
      </ul>
      {!section.collapsed && extras?.footer}
    </section>
  );
});

/**
 * One conversation of a section. Memoized: a change of one row's unread count, star or mute draws this row only. Its
 * menu (the keyboard and touch way to move, star, mute and hide) is mounted when the pointer or focus first reaches the
 * row, so a long list does not carry one menu per row.
 */
const PersonalRow = memo(function PersonalRow({
  channel,
  title,
  people,
  current,
  unread,
  newActivity,
  starred,
  muted,
  inPersonalSection,
  targets,
  actions,
  onMove,
  onHide,
  onSelect,
  onNewSection,
}: {
  channel: Channel;
  title: string;
  people: number | undefined;
  current: boolean;
  unread: boolean;
  newActivity: boolean;
  starred: boolean;
  muted: boolean;
  /** The id of the personal section the conversation is in, if any. */
  inPersonalSection: string | undefined;
  targets: readonly { id: string; name: string }[];
  actions: SidebarActions;
  onMove: (conversationId: string, sectionId: string | null) => void;
  onHide: (conversationId: string) => void;
  onSelect: (channel: Channel) => void;
  onNewSection: (conversationId: string) => void;
}) {
  const t = useTranslate(sidebarMessages);
  const tMain = useTranslate(messages);
  const [armed, setArmed] = useState(false);
  const [menuOpen, setMenuOpen] = useState(false);
  const readState = readStateOf(channel);
  const count = readState && !current ? readState.unreadCount : 0;
  const marked = readState ? count > 0 : newActivity && !current;
  const isDirect = channel.kind === 'dm' || channel.kind === 'group_dm';
  const classes = ['bm-item'];
  if (unread || marked) classes.push('bm-item--unread');
  if (muted) classes.push('bm-item--faded');

  const entries = (): MenuEntry[] => {
    const id = channel.id;
    const move: MenuEntry[] = [
      {
        kind: 'item',
        id: 'move-starred',
        label: t('starred'),
        checked: starred,
        onSelect: () => {
          actions.star(id, !starred);
        },
      },
      ...targets.map((target): MenuEntry => ({
        kind: 'item',
        id: `move-${target.id}`,
        label: target.name,
        checked: inPersonalSection === target.id,
        onSelect: () => {
          onMove(id, target.id);
        },
      })),
    ];
    if (inPersonalSection) {
      move.push({
        kind: 'item',
        id: 'move-none',
        label: t('removeFromSection'),
        onSelect: () => {
          onMove(id, null);
        },
      });
    }

    move.push(
      { kind: 'separator', id: 'move-sep' },
      {
        kind: 'item',
        id: 'move-new',
        label: t('newSection'),
        onSelect: () => {
          onNewSection(id);
        },
      },
    );
    const list: MenuEntry[] = [
      {
        kind: 'item',
        id: 'star',
        label: starred ? t('unstar') : t('star'),
        onSelect: () => {
          actions.star(id, !starred);
        },
      },
    ];
    if (muted) {
      list.push({
        kind: 'item',
        id: 'unmute',
        label: t('unmute'),
        onSelect: () => {
          actions.unmute(id);
        },
      });
    } else {
      list.push({
        kind: 'group',
        id: 'mute',
        label: t('mute'),
        entries: (
          [
            ['hour', 'mute1h'],
            ['eightHours', 'mute8h'],
            ['tomorrow', 'muteTomorrow'],
            ['forever', 'muteForever'],
          ] as const
        ).map(([choice, key]): MenuEntry => ({
          kind: 'item',
          id: `mute-${choice}`,
          label: t(key),
          onSelect: () => {
            actions.mute(id, choice);
          },
        })),
      });
    }

    list.push(
      {
        kind: 'item',
        id: 'hide',
        label: t('hide'),
        onSelect: () => {
          onHide(id);
        },
      },
      { kind: 'separator', id: 'sep' },
      { kind: 'group', id: 'move', label: t('moveToSection'), entries: move },
    );
    return list;
  };

  return (
    <li
      className="bm-row"
      data-conversation-id={channel.id}
      draggable
      onDragStart={(event) => {
        event.dataTransfer.setData(DRAG_TYPE, channel.id);
        event.dataTransfer.effectAllowed = 'move';
      }}
      onPointerEnter={() => {
        setArmed(true);
      }}
      onFocus={() => {
        setArmed(true);
      }}
      onContextMenu={(event) => {
        // The same menu as the options button, where the pointer is a right click (the browser's own menu is for the rest of the page).
        event.preventDefault();
        setArmed(true);
        setMenuOpen(true);
      }}
    >
      <button
        type="button"
        className={classes.join(' ')}
        aria-current={current ? 'true' : undefined}
        onClick={() => {
          onSelect(channel);
        }}
      >
        <span className={isDirect ? 'bm-item__icon' : 'bm-item__icon bm-item__hash'}>
          {isDirect ? (
            people === undefined ? (
              <Avatar name={title} toneKey={channel.participantAccountIds?.[0]} size="sm" />
            ) : (
              <span className="bm-group-mark" aria-hidden="true">
                {people}
              </span>
            )
          ) : (
            <ChannelMark isPrivate={channel.kind === 'private_channel'} size={15} />
          )}
        </span>
        <span className="bm-item__text">
          {channel.kind === 'private_channel' && (
            <>
              <span className="bm-sr-only">{tMain('privateChannel')}</span>{' '}
            </>
          )}
          {isDirect && people !== undefined && (
            <>
              <span className="bm-sr-only">{tMain('groupMessageLabel', { count: people })}</span>{' '}
            </>
          )}
          {title}
        </span>
        {starred && (
          <span className="bm-item__mark">
            <Icon name="star" size={12} />
            <span className="bm-sr-only">{t('starred')}</span>
          </span>
        )}
        {muted && (
          <span className="bm-item__mark">
            <Icon name="bellOff" size={14} />
            <span className="bm-sr-only">{t('muted')}</span>
          </span>
        )}
        <UnreadMarks count={count} dot={!readState && marked} />
      </button>
      {armed && (
        <MenuButton
          label={t('conversationOptions', { name: title })}
          button={<Icon name="more" size={14} />}
          buttonClassName="bm-row__more"
          menuClassName="bm-menu"
          placement="auto"
          open={menuOpen}
          onOpenChange={setMenuOpen}
          entries={entries()}
        />
      )}
    </li>
  );
});
