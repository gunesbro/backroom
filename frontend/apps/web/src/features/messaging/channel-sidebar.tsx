import { lazy, memo, Suspense, useId, useMemo, useState, type MouseEvent } from 'react';
import type { ConnectionStatus } from '@backroom/realtime';
import {
  Alert,
  Avatar,
  Button,
  Icon,
  LinkButton,
  SoonButton,
  Spinner,
  Status,
  type IconName,
} from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import type { Channel } from './api';
import { ChannelMark } from './channel-mark';
import { ConnectionNotice } from './connection-notice';
import { messages } from './messages';
import type { BuiltinExtras } from './sidebar/personal-sidebar';
import type { SidebarActions } from './sidebar/sidebar-actions';
import type { SidebarSection } from './sidebar/types';
import { scheduledMessages } from './scheduled/scheduled-messages';
import { readStateOf } from './sidebar/read-state-of';
import { UnreadMarks } from './sidebar/unread-marks';

// The personal sidebar is its own chunk: it is loaded only with the feature on.
const PersonalSections = lazy(() =>
  import('./sidebar/personal-sidebar').then((module) => ({ default: module.PersonalSections })),
);

/** The direct messages section (Phase 2 step 8); absent while DMs are off: it stays a placeholder. */
export type DirectMessagesSection = {
  conversations: readonly Channel[];
  /** What a row is called, and how many people a group has (undefined for a DM). */
  describe: (conversation: Channel) => { title: string; people: number | undefined };
  onNew: () => void;
  /** The "Tüm DM'ler" entry (Phase 2 step 17); absent while sidebar prefs are off. */
  allDms?: { current: boolean; onOpen: () => void } | undefined;
};

/** The personal sidebar (Phase 2 step 17): sections and prefs on the conversations; absent with the feature off. */
export type PersonalSidebar = {
  sections: readonly SidebarSection[];
  /** Every conversation of the list (channels and direct messages), prefs included. */
  conversations: readonly Channel[];
  describe: (conversation: Channel) => { title: string; people: number | undefined };
  actions: SidebarActions;
  error: unknown;
  onDismissError: () => void;
};

export type ChannelsState = {
  channels: readonly Channel[];
  loading: boolean;
  failed: boolean;
  /** The organization's server cannot be used with this sign-in (its scope is missing). */
  unavailable: boolean;
  /** Desktop: the server waits for a browser confirmation, which the main area offers. */
  signInPending: boolean;
  hasMore: boolean;
  loadingMore: boolean;
  reload: () => void;
  loadMore: () => void;
};

/** The sidebar's shortcuts (docs/design: Main); all of them come in later phases. */
const SHORTCUTS: readonly { key: 'rooms' | 'calendar' | 'threads' | 'saved'; icon: IconName }[] = [
  { key: 'rooms', icon: 'rooms' },
  { key: 'calendar', icon: 'calendar' },
  { key: 'threads', icon: 'threads' },
  { key: 'saved', icon: 'bookmark' },
];

/**
 * docs/design: Main and Sections, the sidebar: shortcuts, the channels section and the direct messages section.
 * Only the channels work in Phase 1; the rest is shown, disabled and marked as coming soon.
 */
export function ChannelSidebar({
  organizationName,
  state,
  selectedId,
  onSelect,
  onAdd,
  onBrowse,
  activity,
  connection,
  threads,
  saved,
  scheduled,
  directMessages,
  personal,
}: {
  organizationName: string;
  state: ChannelsState;
  selectedId: string | undefined;
  onSelect: (channel: Channel) => void;
  onAdd: () => void;
  onBrowse: () => void;
  /** Channels with new messages since they were last open. */
  activity: ReadonlySet<string>;
  connection: ConnectionStatus;
  /** The "Thread'ler" entry (Phase 2 step 12); absent while the server has threads off: it stays a placeholder. */
  threads?: { unread: boolean; current: boolean; onOpen: () => void } | undefined;
  /** The "Kaydedilenler" entry (Phase 2 step 18); absent with saved messages off: it stays a placeholder. */
  saved?: { current: boolean; onOpen: () => void } | undefined;
  /** The "Zamanlanmış mesajlar" entry (Phase 2 step 18); absent with the feature off. */
  scheduled?: { current: boolean; onOpen: () => void } | undefined;
  directMessages?: DirectMessagesSection | undefined;
  personal?: PersonalSidebar | undefined;
}) {
  const t = useTranslate(messages);
  const ts = useTranslate(scheduledMessages);
  const channelsHeading = useId();
  const channelsList = useId();
  const dmsHeading = useId();
  const [collapsed, setCollapsed] = useState(false);
  // A collapsed section still shows the open channel and those with new messages (docs/design: Sections).
  const shown = collapsed
    ? state.channels.filter(
        (channel) =>
          channel.id === selectedId ||
          (readStateOf(channel) ? (readStateOf(channel)?.unreadCount ?? 0) > 0 : activity.has(channel.id)),
      )
    : state.channels;

  const noChannels = !state.loading && !state.failed && state.channels.length === 0;
  const { hasMore, loadingMore, loadMore } = state;
  // Stable while nothing they show changes, so the sections (memoized) are not drawn again by every event.
  const channelExtras = useMemo<BuiltinExtras>(
    () => ({
      actions: (
        <button
          type="button"
          className="bm-section__action"
          aria-label={t('sectionAdd', { name: t('channels') })}
          title={t('sectionAdd', { name: t('channels') })}
          onClick={onAdd}
        >
          <Icon name="plus" size={14} />
        </button>
      ),
      empty: noChannels ? <p className="ph-muted bm-section__empty">{t('noChannels')}</p> : undefined,
      footer: (
        <>
          {hasMore && (
            <LinkButton disabled={loadingMore} onClick={loadMore}>
              {t('showMoreChannels')}
            </LinkButton>
          )}
          <button type="button" className="bm-item bm-item--muted" onClick={onBrowse}>
            <span className="bm-item__icon">
              <Icon name="more" size={16} />
            </span>
            <span className="bm-item__text">{t('browseChannels')}</span>
          </button>
          <button type="button" className="bm-item bm-item--muted" onClick={onAdd}>
            <span className="bm-item__icon">
              <Icon name="plus" size={16} />
            </span>
            <span className="bm-item__text">{t('addChannel')}</span>
          </button>
        </>
      ),
    }),
    [t, onAdd, onBrowse, noChannels, hasMore, loadingMore, loadMore],
  );
  const onNewDm = directMessages?.onNew;
  const allDms = directMessages?.allDms;
  const dmExtras = useMemo<BuiltinExtras | undefined>(
    () =>
      onNewDm && {
        actions: (
          <button
            type="button"
            className="bm-section__action"
            aria-label={t('sectionAdd', { name: t('directMessages') })}
            title={t('newMessage')}
            onClick={onNewDm}
          >
            <Icon name="plus" size={14} />
          </button>
        ),
        footer: (
          <>
            {allDms && (
              <button
                type="button"
                className="bm-item bm-item--muted"
                aria-current={allDms.current ? 'true' : undefined}
                onClick={allDms.onOpen}
              >
                <span className="bm-item__icon">
                  <Icon name="more" size={16} />
                </span>
                <span className="bm-item__text">{t('allDms')}</span>
              </button>
            )}
            <button type="button" className="bm-item bm-item--muted" onClick={onNewDm}>
              <span className="bm-item__icon">
                <Icon name="plus" size={16} />
              </span>
              <span className="bm-item__text">{t('newMessage')}</span>
            </button>
          </>
        ),
      },
    [t, onNewDm, allDms],
  );

  return (
    <nav className="bm-nav" aria-label={organizationName}>
      <ul className="bm-shortcuts">
        {SHORTCUTS.map((shortcut) => (
          <li key={shortcut.key}>
            {shortcut.key === 'threads' && threads ? (
              <button
                type="button"
                className={threads.unread ? 'bm-item bm-item--unread' : 'bm-item'}
                aria-current={threads.current ? 'true' : undefined}
                onClick={threads.onOpen}
              >
                <span className="bm-item__icon">
                  <Icon name={shortcut.icon} size={16} />
                </span>
                <span className="bm-item__text">{t('threads')}</span>
                {threads.unread && (
                  <span className="bm-dot">
                    <span className="bm-sr-only">{t('threadsUnread')}</span>
                  </span>
                )}
              </button>
            ) : shortcut.key === 'saved' && saved ? (
              <button
                type="button"
                className="bm-item"
                aria-current={saved.current ? 'true' : undefined}
                onClick={saved.onOpen}
              >
                <span className="bm-item__icon">
                  <Icon name={shortcut.icon} size={16} />
                </span>
                <span className="bm-item__text">{t('saved')}</span>
              </button>
            ) : (
              <SoonItem label={t(shortcut.key)} soon={t('soon')} icon={shortcut.icon} />
            )}
          </li>
        ))}
        {scheduled && (
          <li>
            <button
              type="button"
              className="bm-item"
              aria-current={scheduled.current ? 'true' : undefined}
              onClick={scheduled.onOpen}
            >
              <span className="bm-item__icon">
                <Icon name="send" size={16} />
              </span>
              <span className="bm-item__text">{ts('viewTitle')}</span>
            </button>
          </li>
        )}
      </ul>
      <div className="bm-scroll">
        {personal ? (
          <>
            {state.loading && (
              <Status>
                <Spinner />
                {t('loading')}
              </Status>
            )}
            {state.failed && !state.signInPending && (
              <div className="bm-stack">
                <Alert>{t(state.unavailable ? 'serverUnavailable' : 'generic')}</Alert>
                <Button onClick={state.reload}>{t('tryAgain')}</Button>
              </div>
            )}
            <Suspense
              fallback={
                <Status>
                  <Spinner />
                  {t('loading')}
                </Status>
              }
            >
              <PersonalSections
                sections={personal.sections}
                conversations={personal.conversations}
                selectedId={selectedId}
                activity={activity}
                describe={personal.describe}
                onSelect={onSelect}
                actions={personal.actions}
                error={personal.error}
                onDismissError={personal.onDismissError}
                channels={channelExtras}
                directMessages={dmExtras}
              />
            </Suspense>
            {!directMessages && <DmsPlaceholder />}
          </>
        ) : (
          <>
            <section aria-labelledby={channelsHeading}>
              <div className="bm-section">
                <h2 id={channelsHeading} className="bm-section__title">
                  <button
                    type="button"
                    className="bm-section__toggle"
                    aria-expanded={!collapsed}
                    aria-controls={channelsList}
                    onClick={() => {
                      setCollapsed((value) => !value);
                    }}
                  >
                    <Icon name={collapsed ? 'chevronRight' : 'chevronDown'} size={12} />
                    {t('channels')}
                  </button>
                </h2>
                <SoonButton
                  className="bm-section__action"
                  label={t('sectionOptions', { name: t('channels') })}
                  soon={t('soon')}
                >
                  <Icon name="more" size={14} />
                </SoonButton>
                <button
                  type="button"
                  className="bm-section__action"
                  aria-label={t('sectionAdd', { name: t('channels') })}
                  title={t('sectionAdd', { name: t('channels') })}
                  onClick={onAdd}
                >
                  <Icon name="plus" size={14} />
                </button>
              </div>
              {state.loading && (
                <Status>
                  <Spinner />
                  {t('loading')}
                </Status>
              )}
              {state.failed && !state.signInPending && (
                <div className="bm-stack">
                  <Alert>{t(state.unavailable ? 'serverUnavailable' : 'generic')}</Alert>
                  <Button onClick={state.reload}>{t('tryAgain')}</Button>
                </div>
              )}
              {!collapsed && !state.loading && !state.failed && state.channels.length === 0 && (
                <p className="ph-muted bm-section__empty">{t('noChannels')}</p>
              )}
              <ul id={channelsList} className="bm-list">
                {shown.map((channel) => (
                  <ChannelRow
                    key={channel.id}
                    channel={channel}
                    current={channel.id === selectedId}
                    newActivity={activity.has(channel.id)}
                    onSelect={onSelect}
                  />
                ))}
              </ul>
              {!collapsed && state.hasMore && (
                <LinkButton disabled={state.loadingMore} onClick={state.loadMore}>
                  {t('showMoreChannels')}
                </LinkButton>
              )}
              {!collapsed && (
                <button type="button" className="bm-item bm-item--muted" onClick={onBrowse}>
                  <span className="bm-item__icon">
                    <Icon name="more" size={16} />
                  </span>
                  <span className="bm-item__text">{t('browseChannels')}</span>
                </button>
              )}
              {!collapsed && (
                <button type="button" className="bm-item bm-item--muted" onClick={onAdd}>
                  <span className="bm-item__icon">
                    <Icon name="plus" size={16} />
                  </span>
                  <span className="bm-item__text">{t('addChannel')}</span>
                </button>
              )}
            </section>
            {directMessages ? (
              <section aria-labelledby={dmsHeading}>
                <div className="bm-section">
                  <h2 id={dmsHeading} className="bm-section__title">
                    <span className="bm-section__label">
                      <Icon name="chevronDown" size={12} />
                      {t('directMessages')}
                    </span>
                  </h2>
                  <button
                    type="button"
                    className="bm-section__action"
                    aria-label={t('sectionAdd', { name: t('directMessages') })}
                    title={t('newMessage')}
                    onClick={directMessages.onNew}
                  >
                    <Icon name="plus" size={14} />
                  </button>
                </div>
                <ul className="bm-list">
                  {directMessages.conversations.map((conversation) => {
                    const { title, people } = directMessages.describe(conversation);
                    return (
                      <DirectRow
                        key={conversation.id}
                        conversation={conversation}
                        title={title}
                        people={people}
                        current={conversation.id === selectedId}
                        newActivity={activity.has(conversation.id)}
                        onSelect={onSelect}
                      />
                    );
                  })}
                </ul>
                {directMessages.allDms && (
                  <button
                    type="button"
                    className="bm-item bm-item--muted"
                    aria-current={directMessages.allDms.current ? 'true' : undefined}
                    onClick={directMessages.allDms.onOpen}
                  >
                    <span className="bm-item__icon">
                      <Icon name="more" size={16} />
                    </span>
                    <span className="bm-item__text">{t('allDms')}</span>
                  </button>
                )}
                <button type="button" className="bm-item bm-item--muted" onClick={directMessages.onNew}>
                  <span className="bm-item__icon">
                    <Icon name="plus" size={16} />
                  </span>
                  <span className="bm-item__text">{t('newMessage')}</span>
                </button>
              </section>
            ) : (
              <DmsPlaceholder />
            )}
          </>
        )}
      </div>
      <ConnectionNotice status={connection} />
    </nav>
  );
}

/** The direct messages section while they are off: a placeholder, marked as coming soon. */
function DmsPlaceholder() {
  const t = useTranslate(messages);
  const dmsHeading = useId();
  return (
    <section aria-labelledby={dmsHeading}>
      <div className="bm-section">
        <h2 id={dmsHeading} className="bm-section__title">
          <span className="bm-section__label">
            <Icon name="chevronDown" size={12} />
            {t('directMessages')}
          </span>
        </h2>
        <SoonButton
          className="bm-section__action"
          label={t('sectionOptions', { name: t('directMessages') })}
          soon={t('soon')}
        >
          <Icon name="more" size={14} />
        </SoonButton>
        <SoonButton
          className="bm-section__action"
          label={t('sectionAdd', { name: t('directMessages') })}
          soon={t('soon')}
        >
          <Icon name="plus" size={14} />
        </SoonButton>
      </div>
      <SoonItem label={t('allDms')} soon={t('soon')} icon="more" muted />
    </section>
  );
}

/** A sidebar row for a later phase: visible and focusable, disabled, with "coming soon" where a count would be. */
function SoonItem({
  label,
  soon,
  icon,
  muted = false,
}: {
  label: string;
  soon: string;
  icon: IconName;
  muted?: boolean;
}) {
  const soonId = useId();
  const inert = (event: MouseEvent) => {
    event.preventDefault();
  };
  return (
    <button
      type="button"
      className={muted ? 'bm-item bm-item--muted bm-item--soon' : 'bm-item bm-item--soon'}
      aria-label={label}
      aria-disabled="true"
      aria-describedby={soonId}
      onClick={inert}
    >
      <span className="bm-item__icon">
        <Icon name={icon} size={16} />
      </span>
      <span className="bm-item__text">{label}</span>
      <span id={soonId} className="bm-item__meta">
        {soon}
      </span>
    </button>
  );
}

/**
 * One channel of the list. Memoized: a change of one channel's unread count (or one new message elsewhere) draws this
 * row only. With read state, unread channels are bold and carry a count (docs/design: Unread; the count stops at "99+");
 * without it (the server has it off) a dot says there is activity.
 */
const ChannelRow = memo(function ChannelRow({
  channel,
  current,
  newActivity,
  onSelect,
}: {
  channel: Channel;
  current: boolean;
  newActivity: boolean;
  onSelect: (channel: Channel) => void;
}) {
  const t = useTranslate(messages);
  const readState = readStateOf(channel);
  const count = readState && !current ? readState.unreadCount : 0;
  const unread = readState ? count > 0 : newActivity && !current;
  return (
    <li>
      <button
        type="button"
        className={unread ? 'bm-item bm-item--unread' : 'bm-item'}
        aria-current={current ? 'true' : undefined}
        onClick={() => {
          onSelect(channel);
        }}
      >
        <span className="bm-item__icon bm-item__hash">
          <ChannelMark isPrivate={channel.kind === 'private_channel'} size={15} />
        </span>
        <span className="bm-item__text">
          {channel.kind === 'private_channel' && (
            <>
              <span className="bm-sr-only">{t('privateChannel')}</span>{' '}
            </>
          )}
          {channel.name}
        </span>
        <UnreadMarks count={count} dot={!readState && unread} />
      </button>
    </li>
  );
});

/**
 * One direct message of the list (docs/design: Main): a person, or a group with the number of its people in a small
 * square. Memoized like the channels: a change of one row's unread count draws this row only.
 */
const DirectRow = memo(function DirectRow({
  conversation,
  title,
  people,
  current,
  newActivity,
  onSelect,
}: {
  conversation: Channel;
  title: string;
  people: number | undefined;
  current: boolean;
  newActivity: boolean;
  onSelect: (channel: Channel) => void;
}) {
  const t = useTranslate(messages);
  const readState = readStateOf(conversation);
  const count = readState && !current ? readState.unreadCount : 0;
  const unread = readState ? count > 0 : newActivity && !current;
  return (
    <li>
      <button
        type="button"
        className={unread ? 'bm-item bm-item--unread' : 'bm-item'}
        aria-current={current ? 'true' : undefined}
        onClick={() => {
          onSelect(conversation);
        }}
      >
        <span className="bm-item__icon">
          {people === undefined ? (
            <Avatar name={title} toneKey={conversation.participantAccountIds?.[0]} size="sm" />
          ) : (
            <span className="bm-group-mark" aria-hidden="true">
              {people}
            </span>
          )}
        </span>
        <span className="bm-item__text">
          {people !== undefined && (
            <>
              <span className="bm-sr-only">{t('groupMessageLabel', { count: people })}</span>{' '}
            </>
          )}
          {title}
        </span>
        <UnreadMarks count={count} dot={!readState && unread} />
      </button>
    </li>
  );
});
