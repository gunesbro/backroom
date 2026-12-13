import {
  lazy,
  Suspense,
  useId,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from 'react';
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import type { RealtimeClient } from '@backroom/realtime';
import { formatMessageTime } from '@backroom/i18n';
import { Alert, Button, Icon, MenuButton, SoonButton, Spinner, Status, type MenuEntry } from '@backroom/ui';
import { CellSignInPendingError, CellSignInPrompt, CellUnavailableError, useAuth } from '@/features/auth';
import { config } from '@/config';
import { ApiError } from '@/shared/http';
import { useLocale, useTranslate } from '@/shared/locale';
import {
  MAX_DM_PEOPLE,
  useMessagingApiFactory,
  type Cell,
  type Channel,
  type FollowedThread,
  type Forward,
  type Message,
  type MessagingApi,
  type ReadState,
} from './api';
import { ChannelMark } from './channel-mark';
import {
  ChannelSidebar,
  type ChannelsState,
  type DirectMessagesSection,
  type PersonalSidebar,
} from './channel-sidebar';
import { useSidebarActions } from './sidebar/sidebar-actions';
import { useSidebarSections } from './sidebar/use-sidebar-sections';
import { Composer, type ComposerHandle } from './composer';
import { isConversationGone } from './conversation-errors';
import { CreateChannelDialog } from './create-channel-dialog';
import { directTitle, isDirectKind, participantNames, SIDEBAR_NAMES } from './direct-messages';
import { DeleteMessageDialog } from './delete-message-dialog';
import {
  applyEditThroughRow,
  applyMessageChange,
  setThreadFollowing,
  deleteMessageOptimistically,
  dropPinOptimistically,
  pinOptimistically,
  undoPin,
  reactOptimistically,
  reactionStateOf,
  forgetConversation,
  restoreMessage,
} from './live-cache';
import { isMessageDeleted, messageChangeErrorText } from './message-errors';
import {
  MessageList,
  type MessageEditing,
  type MessageListHandle,
  type MessageThreading,
  type Row,
} from './message-list';
import type { MessagePinning } from './message-pins';
import type { Forwarded } from './forward-dialog';
import type { MessageForwarding } from './forwarded-message';
import type { MessageReacting } from './message-reactions';
import { editableBlocks, type Block } from './rich-text/blocks';
import { rowKey } from './row-key';
import type { ReplyTarget } from './reply-target';
import { truncateQuote } from './text';
import { messages } from './messages';
import { PreviewBar } from './preview-bar';
import { NewMessageAnnouncer } from './new-message-announcer';
import { usePendingMessages } from './pending-messages';
import { BrowseChannelsDialog } from './browse-channels-dialog';
import {
  conversationKey,
  conversationsKey,
  isResyncRequired,
  MAX_MEMBER_PAGES,
  messagesKey,
  oldestFirst,
  pinsKey,
  useChannelMessages,
  useConversation,
  useMyPermissions,
  useOrganizationMembers,
  useSeen,
} from './queries';
import { cancelListRefresh } from './read-state';
import { cancelAllDmsRefresh } from './all-dms/list';
import { useMessageSaving } from './saved/use-message-saving';
import type { SavedItem } from './saved/types';
import { floorOf } from './plan-limits/floors';
import { HistoryBoundaryNotice } from './plan-limits/history-boundary-notice';
import { useVisibleHistoryDays } from './plan-limits/use-plan-limits';
import { PollsContext, PollsOnContext, type PollsContextValue } from './polls/polls-context';
import { AttachmentsContext } from './attachments/attachments-context';
import { attachmentMessages } from './attachments/attachments-messages';
import { textOrFiles } from './attachments/file-summary';
import { useAttachmentsContextValue, useComposerAttachments } from './attachments/use-attachments-wiring';
import { useComposerPolls } from './polls/use-composer-polls';
import { useComposerSchedule } from './scheduled/use-composer-schedule';
import { cancelThreadsRefresh, knownThreadPosition, useIsRootHidden, useThreadsMarker } from './threads-list';
import { turkishSince } from './text';
import { UnreadBanner } from './unread-banner';
import { useFirstUnread } from './use-first-unread';
import { useReadActions } from './use-read-actions';
import { useReadReporting } from './use-read-reporting';
import { useReadShortcuts } from './use-read-shortcuts';
import { TypingIndicator } from './typing-indicator';
import { useLiveUpdates } from './use-live-updates';
import { useMessageSync } from './sync/use-sync';
import { useNotifyTyping } from './use-typing';
import { ConversationTabs } from './files-links/conversation-tabs';
import { TabError } from './files-links/tab-error';
import { dropTabLists } from './files-links/tab-lists';
import { panelId, tabId, type MainTab } from './files-links/tab-ids';
import type { GoToTarget } from './files-links/files-links-content';
import './messaging.css';
import './channels.css';

/** The content of the Files and Links tabs: loaded when one of them is first opened. */
const FilesLinksContent = lazy(() =>
  import('./files-links/files-links-content').then(({ FilesLinksContent: content }) => ({
    default: content,
  })),
);

/** The pinned messages panel: loaded when it is first opened. */
const PinsPanel = lazy(() => import('./pins-panel').then(({ PinsPanel: panel }) => ({ default: panel })));

/**
 * The row of a loaded message, the same object while the message and its key are the same: a row is drawn again only
 * when its own props change, so a change to one message does not draw every row of the list.
 */
const rowObjects = new WeakMap<Message, Row>();
function stableRow(message: Message, key: string): Row {
  const known = rowObjects.get(message);
  if (known?.key === key) return known;
  const row = { key, message };
  rowObjects.set(message, row);
  return row;
}

/** Follow choices remembered at once, for threads whose root does not say whether the person follows. */
const MAX_FOLLOW_CHOICES = 20;

/** The followed threads view: loaded when it is first opened. */
const ThreadsView = lazy(() => import('./threads-view').then(({ ThreadsView: view }) => ({ default: view })));
/** The saved messages and reminders view: loaded when it is first opened. */
const SavedView = lazy(() => import('./saved/saved-view').then(({ SavedView: view }) => ({ default: view })));
/** The "Zamanlanmış mesajlar" screen (Phase 2 step 18): loaded when it is first opened, and only with its flag. */
const ScheduledView = lazy(() =>
  import('./scheduled/scheduled-view').then(({ ScheduledView: view }) => ({ default: view })),
);
/** The "Tüm DM'ler" screen (Phase 2 step 17): loaded when it is first opened, and only with the sidebar prefs flag. */
const AllDmsView = lazy(() =>
  import('./all-dms/all-dms-view').then(({ AllDmsView: view }) => ({ default: view })),
);

/** A message to go to in its conversation (the original of a forwarded copy): handled once by the channel view. */
type JumpRequest = { conversationId: string; messageId: string; threadId?: string; rootMessageId?: string };

/** What the person is told once a message is forwarded; with one place, a way to open it. */
type ForwardedNotice = { text: string; conversationId?: string };

/** A thread to open in its conversation's view (from the followed threads): handled once by the channel view. */
type ThreadRequest = { conversationId: string; threadId: string; rootMessageId: string };

/** The thread side panel: loaded when a thread is first opened. */
const ThreadPanel = lazy(() =>
  import('./thread-panel').then(({ ThreadPanel: panel }) => ({ default: panel })),
);

/** The permission to pin and unpin messages (docs/contracts/phase-2.md, "Pins"); the server checks it again. */
const PIN_PERMISSION = 'messages.pin';

/** The dialogs of direct messages (new message, add people, convert, leave): loaded when the first one is opened. */
const NewMessageDialog = lazy(() =>
  import('./dm-dialogs').then(({ NewMessageDialog: dialog }) => ({ default: dialog })),
);
const ConvertToChannelDialog = lazy(() =>
  import('./dm-dialogs').then(({ ConvertToChannelDialog: dialog }) => ({ default: dialog })),
);
const LeaveGroupDialog = lazy(() =>
  import('./dm-dialogs').then(({ LeaveGroupDialog: dialog }) => ({ default: dialog })),
);

/** The forward dialog: loaded when the first message is forwarded. */
const ForwardDialog = lazy(() =>
  import('./forward-dialog').then(({ ForwardDialog: dialog }) => ({ default: dialog })),
);

/** The permission to create private channels, which converting a group message into one needs. */
const CREATE_PRIVATE_PERMISSION = 'channels.create-private';

/** The channel's details and what can be done with it: loaded when it is first opened. */
const ChannelInfoDialog = lazy(() =>
  import('./channel-info-dialog').then(({ ChannelInfoDialog: dialog }) => ({ default: dialog })),
);

export type WorkspaceOrganization = { id: string; name: string; cell: Cell };

type WorkspaceProps = {
  organization: WorkspaceOrganization;
  /** The organization switcher at the start of the top bar; the organization's name when omitted. */
  switcher?: ReactNode;
  /** The signed-in account at the foot of the sidebar (its menu signs out). */
  account?: ReactNode;
};

/**
 * The signed-in organization (docs/design: Main): the top bar, the sidebar with the channels and the account, and
 * the selected channel's messages. Keyed by the organization, so nothing of one (chosen channel, unsent messages,
 * running requests) carries over to another.
 */
export function Workspace(props: WorkspaceProps) {
  return <OrganizationWorkspace key={props.organization.id} {...props} />;
}

function OrganizationWorkspace({ organization, switcher, account }: WorkspaceProps) {
  const t = useTranslate(messages);
  const factory = useMessagingApiFactory();
  const api = useMemo(
    () => factory(organization.cell),
    // The cell's id and address identify it; the object itself may be new on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [factory, organization.cell.id, organization.cell.url],
  );
  const queryClient = useQueryClient();
  const locale = useLocale();
  const orgId = organization.id;
  const channels = useChannels(api, orgId);
  const [chosen, setChosen] = useState<Channel | undefined>();
  const [creating, setCreating] = useState(false);
  const [browsing, setBrowsing] = useState(false);
  /** The new message dialog: for a new conversation, or adding people to a group (a new group with them). */
  const [messageDialog, setMessageDialog] = useState<{ addTo: Channel | undefined } | undefined>();
  /** The channel whose info is open. */
  const [infoFor, setInfoFor] = useState<string | undefined>();
  /** Said once, politely, when the open channel was taken away. */
  const [notice, setNotice] = useState('');
  /** The conversation the person last lost: not opened by default while the list still has it. */
  const [dropped, setDropped] = useState<string | undefined>();
  /** The thread open in the side panel (its conversation id), told by the channel view: it is caught up with the channel. */
  const [openThreadId, setOpenThreadId] = useState<string | undefined>();
  const first = channels.channels.find((channel) => channel.id !== dropped);
  // The open channel is chosen once, not derived from the list: it stays open when it leaves the list (an archived
  // channel does), so its banner and its info can still be reached.
  if (!chosen && first) setChosen(first);
  // The list's copy is the newer one (a group message converted into a private channel changes its kind there).
  // Its object changes only with what the view shows of it (id, kind, name, people), not with every read state.
  const listed = chosen && channels.channels.find((channel) => channel.id === chosen.id);
  const listedPeople = listed?.participantAccountIds?.join(',');
  const selected = useMemo(
    () => listed ?? chosen ?? first,
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [listed?.id, listed?.kind, listed?.name, listedPeople, chosen, first],
  );
  const selectedId = selected?.id;
  // The open channel's read state comes from the list (it changes with every read), not from the chosen object.
  const selectedReadState = useMemo(
    () => channels.channels.find((channel) => channel.id === selectedId)?.readState,
    [channels.channels, selectedId],
  );
  // A read refresh scheduled for this organization must not outlive its workspace.
  useEffect(
    () => () => {
      cancelListRefresh(organization.id);
      cancelThreadsRefresh(organization.id);
      cancelAllDmsRefresh(organization.id);
    },
    [organization.id],
  );
  const pending = usePendingMessages(api, orgId);
  // The message each conversation's next one replies to; it stays while the person looks at another conversation.
  const [replyTargets, setReplyTargets] = useState<Readonly<Record<string, ReplyTarget>>>({});
  const setReplyTarget = useCallback((channelId: string, target: ReplyTarget | undefined) => {
    setReplyTargets((current) => {
      if (current[channelId] === target) return current;
      if (target) return { ...current, [channelId]: target };
      return Object.fromEntries(Object.entries(current).filter(([id]) => id !== channelId));
    });
  }, []);
  const { user } = useAuth();
  const selectedRef = useRef(selectedId);
  useLayoutEffect(() => {
    selectedRef.current = selectedId;
  });
  /** Conversations the person is leaving themself: losing them needs no notice. */
  const leaving = useRef(new Set<string>());
  const lostAccess = t('lostAccess');
  // Set once the sync hook below exists: every removal deletes the conversation's cached content from the device.
  const purgeStoredRef = useRef<(conversationId: string) => void>(() => undefined);
  const drop = useCallback(
    (conversationId: string) => {
      purgeStoredRef.current(conversationId);
      const own = leaving.current.delete(conversationId);
      if (!own && selectedRef.current === conversationId) setNotice(lostAccess);
      setDropped(conversationId);
      setChosen((current) => (current?.id === conversationId ? undefined : current));
      setInfoFor((current) => (current === conversationId ? undefined : current));
      // What was being written in it is gone with it.
      setReplyTargets((current) => {
        if (!(conversationId in current)) return current;
        return Object.fromEntries(Object.entries(current).filter(([id]) => id !== conversationId));
      });
    },
    [lostAccess],
  );
  // The local cache and sync (Phase 2 step 15); inert with its flag off.
  const sync = useMessageSync({
    api,
    cell: organization.cell,
    orgId,
    accountId: user.accountId,
    signedInAt: user.signedInAt,
    selectedId,
    onRemoved: drop,
  });
  const { purgeStored } = sync;
  useLayoutEffect(() => {
    purgeStoredRef.current = purgeStored;
  });
  /** The server says the conversation cannot be read (any more): forget it and leave it. */
  const gone = useCallback(
    (conversationId: string) => {
      drop(conversationId);
      forgetConversation(queryClient, orgId, conversationId);
      purgeStored(conversationId);
    },
    [drop, queryClient, orgId, purgeStored],
  );
  const noteLeaving = useCallback((conversationId: string, started: boolean) => {
    if (started) leaving.current.add(conversationId);
    else leaving.current.delete(conversationId);
  }, []);
  // Only the ids and names matter here: a change of a read state (every read) must not make new lists of them.
  const idsKey = channels.channels.map((channel) => channel.id).join('\u0000');
  const channelIds = useMemo(() => (idsKey === '' ? [] : idsKey.split('\u0000')), [idsKey]);
  // A deleted message is nobody's reply target any more, in any channel (ids are unique): its author must not stay in
  // a bar, also while a jump's window does not hold it. Unsent replies to it lose its author and text too.
  const { markOriginalDeleted } = pending;
  const originalDeleted = useCallback(
    (messageId: string) => {
      markOriginalDeleted(messageId);
      setReplyTargets((current) => {
        if (!Object.values(current).some((target) => target.messageId === messageId)) return current;
        return Object.fromEntries(
          Object.entries(current).filter(([, target]) => target.messageId !== messageId),
        );
      });
    },
    [markOriginalDeleted],
  );
  // The members are read once for both this and the channel view (one query).
  const organizationMembers = useOrganizationMembers(api, orgId);
  const liveOwnAccountId =
    user.accountId ??
    organizationMembers.data?.pages
      .flatMap((page) => page.members)
      .find((member) => member.email !== null && member.email.toLowerCase() === user.email.toLowerCase())
      ?.accountId;
  const live = useLiveUpdates({
    cell: organization.cell,
    api,
    sync,
    orgId,
    channelIds,
    selectedId,
    threadId: openThreadId,
    ownAccountId: liveOwnAccountId,
    detailedId: infoFor,
    onRemoved: drop,
    onMessageDeleted: originalDeleted,
  });
  const { clearActivity } = live;
  // The "Thread'ler" view takes the main area in place of the open channel (the entry is offered when the server has threads on).
  const [view, setView] = useState<'channel' | 'threads' | 'allDms' | 'saved' | 'scheduled'>('channel');
  const [threadRequest, setThreadRequest] = useState<ThreadRequest | undefined>();
  const [jumpRequest, setJumpRequest] = useState<JumpRequest | undefined>();
  const [forwardedNotice, setForwardedNotice] = useState<ForwardedNotice | undefined>();
  const threadsMarker = useThreadsMarker(api, orgId, config.threadsEnabled);
  const select = useCallback(
    (channel: Channel) => {
      clearActivity(channel.id);
      setChosen(channel);
      setView('channel');
      setNotice('');
    },
    [clearActivity],
  );
  const conversationsById = useMemo(
    () => new Map(channels.channels.map((channel) => [channel.id, channel])),
    [channels.channels],
  );
  const conversationOf = useCallback((id: string) => conversationsById.get(id), [conversationsById]);
  const memberNames = useMemo(
    () =>
      new Map(
        organizationMembers.data?.pages.flatMap((page) =>
          page.members.map((member) => [member.accountId, member.displayName]),
        ),
      ),
    [organizationMembers.data],
  );
  const channelList = useMemo(
    () => channels.channels.filter((channel) => !isDirectKind(channel.kind)),
    [channels.channels],
  );
  const directList = useMemo(
    () => channels.channels.filter((channel) => isDirectKind(channel.kind)),
    [channels.channels],
  );
  const channelsState = useMemo<ChannelsState>(
    () => ({ ...channels, channels: channelList }),
    [channels, channelList],
  );
  /** What a conversation is called where it is named alone (the followed threads): a DM by its person. */
  const conversationTitle = useCallback(
    (conversation: Channel) =>
      isDirectKind(conversation.kind)
        ? directTitle(
            participantNames(conversation.participantAccountIds, (id) => memberNames.get(id), t),
            t,
            SIDEBAR_NAMES,
            conversation.kind === 'dm' ? 'dm' : 'group_dm',
          )
        : conversation.name,
    [memberNames, t],
  );
  const nameOfMember = useCallback((accountId: string) => memberNames.get(accountId), [memberNames]);
  const scheduledEntry = useMemo(
    () =>
      config.scheduledEnabled && api.scheduled !== undefined
        ? {
            current: view === 'scheduled',
            onOpen: () => {
              setView('scheduled');
              setNotice('');
            },
          }
        : undefined,
    [api.scheduled, view],
  );
  const allDmsEnabled = config.sidebarPrefsEnabled && config.dmsEnabled;
  const allDmsEntry = useMemo(
    () =>
      allDmsEnabled
        ? {
            current: view === 'allDms',
            onOpen: () => {
              setView('allDms');
              setNotice('');
            },
          }
        : undefined,
    [allDmsEnabled, view],
  );
  const directMessages = useMemo<DirectMessagesSection | undefined>(
    () =>
      config.dmsEnabled
        ? {
            conversations: directList,
            describe: (conversation) => {
              const names = participantNames(conversation.participantAccountIds, nameOfMember, t);
              return conversation.kind === 'group_dm'
                ? { title: directTitle(names, t, SIDEBAR_NAMES), people: names.length + 1 }
                : { title: directTitle(names, t, undefined, 'dm'), people: undefined };
            },
            onNew: () => {
              setMessageDialog({ addTo: undefined });
            },
            allDms: allDmsEntry,
          }
        : undefined,
    [directList, nameOfMember, t, allDmsEntry],
  );
  // The personal sidebar (Phase 2 step 17): sections and prefs; off (or refused by the cell) it is the plain lists.
  const sidebarSections = useSidebarSections(api, orgId, config.sidebarPrefsEnabled);
  const sidebarActions = useSidebarActions(api, orgId);
  const { clearError: dismissSidebarError } = sidebarActions;
  const describeConversation = useCallback(
    (conversation: Channel) =>
      directMessages && isDirectKind(conversation.kind)
        ? directMessages.describe(conversation)
        : { title: conversation.name, people: undefined },
    [directMessages],
  );
  const personal = useMemo<PersonalSidebar | undefined>(
    () =>
      config.sidebarPrefsEnabled && !sidebarSections.unavailable
        ? {
            sections: sidebarSections.sections,
            conversations: channels.channels,
            describe: describeConversation,
            actions: sidebarActions.actions,
            error: sidebarActions.error,
            onDismissError: dismissSidebarError,
          }
        : undefined,
    [
      sidebarSections.sections,
      sidebarSections.unavailable,
      channels.channels,
      describeConversation,
      sidebarActions.actions,
      sidebarActions.error,
      dismissSidebarError,
    ],
  );
  // Names of the people in the listed DMs that are not known yet: the next page of members, a few pages at most.
  const {
    hasNextPage: moreMembers,
    isFetchingNextPage: loadingMembers,
    fetchNextPage: fetchMembers,
  } = organizationMembers;
  const unknownParticipant =
    config.dmsEnabled &&
    directList.some((conversation) =>
      (conversation.participantAccountIds ?? []).some((accountId) => !memberNames.has(accountId)),
    );
  const memberPages = organizationMembers.data?.pages.length ?? 0;
  useEffect(() => {
    if (
      unknownParticipant &&
      moreMembers &&
      !loadingMembers &&
      memberPages > 0 &&
      memberPages < MAX_MEMBER_PAGES
    ) {
      void fetchMembers();
    }
  }, [unknownParticipant, moreMembers, loadingMembers, memberPages, fetchMembers]);
  // The All DMs screen lists people the sidebar may not: it asks for more member names (the same page limit applies).
  const needMoreNames = useCallback(() => {
    if (moreMembers && !loadingMembers && memberPages > 0 && memberPages < MAX_MEMBER_PAGES) {
      void fetchMembers();
    }
  }, [moreMembers, loadingMembers, memberPages, fetchMembers]);
  const isNameKnown = useCallback((accountId: string) => memberNames.has(accountId), [memberNames]);
  const openNewMessage = useCallback(() => {
    setMessageDialog({ addTo: undefined });
  }, []);
  const threadAuthorName = useCallback(
    (accountId: string) =>
      accountId === liveOwnAccountId ? user.name : (memberNames.get(accountId) ?? t('member')),
    [liveOwnAccountId, user.name, memberNames, t],
  );
  /** Opens the thread's conversation with its panel. */
  const openFollowedThread = useCallback(
    (thread: FollowedThread) => {
      const known = channels.channels.find((channel) => channel.id === thread.conversationId);
      // A conversation the sidebar does not list (a public channel not joined): the view reads its name itself.
      const channel = known ?? { id: thread.conversationId, name: '', createdAt: thread.lastReplyAt };
      clearActivity(channel.id);
      setChosen(channel);
      setThreadRequest({
        conversationId: thread.conversationId,
        threadId: thread.threadId,
        rootMessageId: thread.rootMessageId,
      });
      setView('channel');
      setNotice('');
    },
    [channels.channels, clearActivity],
  );
  const clearThreadRequest = useCallback(() => {
    setThreadRequest(undefined);
  }, []);
  const clearJumpRequest = useCallback(() => {
    setJumpRequest(undefined);
  }, []);
  // Read through refs, so these callbacks (and the `forwarding` of every row) stay the same while the list and the view
  // change with every incoming message.
  const channelsRef = useRef(channels.channels);
  const viewRef = useRef(view);
  useLayoutEffect(() => {
    channelsRef.current = channels.channels;
    viewRef.current = view;
  });
  /** Opens a conversation by id: from the list if it is there, else by the id alone (a public channel not joined, a new DM). */
  const openConversation = useCallback(
    (conversationId: string) => {
      const known = channelsRef.current.find((channel) => channel.id === conversationId);
      const channel = known ?? { id: conversationId, name: '', createdAt: new Date().toISOString() };
      clearActivity(channel.id);
      setChosen(channel);
      setDropped(undefined);
      setView('channel');
      setNotice('');
    },
    [clearActivity],
  );
  /** The original of a forwarded copy: its conversation opens, and the message (or its thread) is shown there. */
  const goToMessage = useCallback(
    (request: JumpRequest) => {
      setJumpRequest(request);
      if (request.conversationId !== selectedRef.current || viewRef.current !== 'channel') {
        openConversation(request.conversationId);
      }
    },
    [openConversation],
  );
  /** A saved message: its conversation opens at the message (a thread reply: the thread, with the reply marked). */
  const openSavedItem = useCallback(
    (item: SavedItem) => {
      goToMessage({
        conversationId: item.conversationId,
        messageId: item.message.id,
        ...(item.threadId === undefined ? {} : { threadId: item.threadId }),
      });
    },
    [goToMessage],
  );
  const forwarded = useCallback(
    (result: Forwarded) => {
      void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
      for (const copy of result.copies) {
        void queryClient.invalidateQueries({ queryKey: messagesKey(orgId, copy.conversationId) });
      }
      const [only] = result.copies;
      setForwardedNotice(
        result.copies.length === 1 && only
          ? { text: t('forwardDoneOne', { name: only.label }), conversationId: only.conversationId }
          : { text: t('forwardDoneMany', { count: result.copies.length }) },
      );
    },
    [queryClient, orgId, t],
  );
  // "Kaydedilenler" (Phase 2 step 18): offered with its flag; a cell that has it off says so when the view is opened.
  const savedAvailable = config.savedEnabled && api.saved !== undefined;
  const savedEntry = useMemo(
    () =>
      savedAvailable
        ? {
            current: view === 'saved',
            onOpen: () => {
              setView('saved');
              setNotice('');
            },
          }
        : undefined,
    [savedAvailable, view],
  );
  const threadsEntry = useMemo(
    () =>
      threadsMarker.available
        ? {
            unread: threadsMarker.unread,
            current: view === 'threads',
            onOpen: () => {
              setView('threads');
              setNotice('');
            },
          }
        : undefined,
    [threadsMarker.available, threadsMarker.unread, view],
  );
  // Only the names of channels: a direct message has none.
  const namesKey = channelList.map((channel) => channel.name).join('\u0000');
  const channelNames = useMemo(() => (namesKey === '' ? [] : namesKey.split('\u0000')), [namesKey]);
  const otherNames = useMemo(
    () => channelList.filter((channel) => channel.id !== selectedId).map((channel) => channel.name),
    [channelList, selectedId],
  );

  return (
    <div className="bm-app">
      <header className="bm-top">
        {/* The page's title for screen readers; the switcher shows the name. */}
        <h1 className="bm-sr-only">{organization.name}</h1>
        <div className="bm-top__org">
          {switcher ?? (
            <span className="bm-top__name" aria-hidden="true">
              {organization.name}
            </span>
          )}
        </div>
        <SoonButton className="bm-search" label={t('search')} soon={t('soon')} placement="bottom" showLabel>
          <span className="bm-search__text">{t('search')}</span>
        </SoonButton>
        <SoonButton className="bm-bell" label={t('notifications')} soon={t('soon')} placement="bottom-end">
          <Icon name="bell" />
        </SoonButton>
      </header>
      <div className="bm-body">
        <div className="bm-side">
          <ChannelSidebar
            organizationName={organization.name}
            state={channelsState}
            selectedId={view === 'channel' ? selectedId : undefined}
            threads={threadsEntry}
            saved={savedEntry}
            scheduled={scheduledEntry}
            directMessages={directMessages}
            personal={personal}
            onSelect={select}
            onAdd={() => {
              setCreating(true);
            }}
            onBrowse={() => {
              setBrowsing(true);
            }}
            activity={live.activity}
            connection={live.status}
          />
          {account}
        </div>
        <main className="bm-main">
          <div className="bm-notice" role="status">
            {notice}
          </div>
          <div className="bm-notice" role="status">
            {forwardedNotice && (
              <>
                {forwardedNotice.text}{' '}
                {forwardedNotice.conversationId !== undefined && (
                  <button
                    type="button"
                    className="ph-link"
                    onClick={() => {
                      if (forwardedNotice.conversationId !== undefined)
                        openConversation(forwardedNotice.conversationId);
                      setForwardedNotice(undefined);
                    }}
                  >
                    {t('forwardShow')}
                  </button>
                )}{' '}
                <button
                  type="button"
                  className="ph-link"
                  onClick={() => {
                    setForwardedNotice(undefined);
                  }}
                >
                  {t('close')}
                </button>
              </>
            )}
          </div>
          {channels.signInPending ? (
            <CellSignInPrompt onDismiss={channels.reload} />
          ) : view === 'threads' && threadsEntry ? (
            <Suspense fallback={null}>
              <ThreadsView
                api={api}
                orgId={orgId}
                conversation={conversationOf}
                titleOf={conversationTitle}
                authorName={threadAuthorName}
                locale={locale}
                onOpen={openFollowedThread}
              />
            </Suspense>
          ) : view === 'saved' && savedEntry ? (
            <Suspense fallback={null}>
              <SavedView
                api={api}
                orgId={orgId}
                conversation={conversationOf}
                titleOf={conversationTitle}
                authorName={threadAuthorName}
                locale={locale}
                onOpen={openSavedItem}
              />
            </Suspense>
          ) : view === 'scheduled' && scheduledEntry ? (
            <Suspense fallback={null}>
              <ScheduledView
                api={api}
                orgId={orgId}
                locale={locale}
                conversation={conversationOf}
                titleOf={conversationTitle}
              />
            </Suspense>
          ) : view === 'allDms' && allDmsEntry ? (
            <Suspense fallback={null}>
              <AllDmsView
                api={api}
                orgId={orgId}
                locale={locale}
                titleOf={conversationTitle}
                ownAccountId={liveOwnAccountId}
                authorName={nameOfMember}
                isNameKnown={isNameKnown}
                onNeedNames={needMoreNames}
                onOpen={select}
                onNew={openNewMessage}
              />
            </Suspense>
          ) : selected ? (
            <ChannelView
              key={selected.id}
              api={api}
              orgId={orgId}
              channel={selected}
              readState={selectedReadState}
              joined={channelIds.includes(selected.id)}
              pending={pending}
              client={live.client}
              onOriginalDeleted={originalDeleted}
              replyTarget={replyTargets[selected.id]}
              onReplyTargetChange={setReplyTarget}
              otherNames={otherNames}
              infoOpen={infoFor === selected.id}
              onInfoOpenChange={(open) => {
                setInfoFor(open ? selected.id : undefined);
              }}
              onGone={gone}
              onLeaving={noteLeaving}
              onThreadChange={setOpenThreadId}
              threadRequest={threadRequest}
              onThreadRequestHandled={clearThreadRequest}
              jumpRequest={jumpRequest}
              onJumpRequestHandled={clearJumpRequest}
              onGoToMessage={goToMessage}
              forwardTargets={channels.channels}
              onForwarded={forwarded}
              onAddPeople={(conversation) => {
                setMessageDialog({ addTo: conversation });
              }}
            />
          ) : (
            !channels.loading && !channels.failed && <p className="ph-muted bm-empty">{t('selectChannel')}</p>
          )}
        </main>
      </div>
      {browsing && (
        <BrowseChannelsDialog
          api={api}
          orgId={orgId}
          joinedIds={channelIds}
          onClose={() => {
            setBrowsing(false);
          }}
          onJoined={(channel) => {
            void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
            void queryClient.invalidateQueries({ queryKey: conversationKey(orgId, channel.id) });
            clearActivity(channel.id);
            setChosen(channel);
            setBrowsing(false);
          }}
          onOpen={(channel) => {
            select(channel);
            setBrowsing(false);
          }}
        />
      )}
      {messageDialog && config.dmsEnabled && (
        <Suspense fallback={null}>
          <NewMessageDialog
            api={api}
            orgId={orgId}
            ownAccountId={liveOwnAccountId}
            keep={
              messageDialog.addTo
                ? {
                    accountIds: messageDialog.addTo.participantAccountIds ?? [],
                    names: participantNames(messageDialog.addTo.participantAccountIds, nameOfMember, t),
                  }
                : undefined
            }
            onClose={() => {
              setMessageDialog(undefined);
            }}
            onOpened={(conversation) => {
              void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
              clearActivity(conversation.id);
              setChosen(conversation);
              setDropped(undefined);
              setView('channel');
              setNotice('');
              setMessageDialog(undefined);
            }}
          />
        </Suspense>
      )}
      {creating && (
        <CreateChannelDialog
          api={api}
          orgId={orgId}
          existingNames={channelNames}
          onClose={() => {
            setCreating(false);
          }}
          onCreated={(channel) => {
            void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
            setChosen(channel);
            setNotice('');
            setCreating(false);
          }}
        />
      )}
    </div>
  );
}

/** The person's own conversations, oldest first, paged by the server's `next`. */
function useChannels(api: MessagingApi, orgId: string): ChannelsState {
  const query = useInfiniteQuery({
    queryKey: conversationsKey(orgId),
    queryFn: ({ pageParam, signal }) => api.listConversations(orgId, pageParam, signal),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
  });
  // Direct messages the server lists are left out while their flag is off here.
  const channels = useMemo(
    () =>
      (query.data?.pages.flatMap((page) => page.conversations) ?? []).filter(
        (conversation) => config.dmsEnabled || !isDirectKind(conversation.kind),
      ),
    [query.data],
  );
  const { refetch, fetchNextPage } = query;
  return {
    channels,
    loading: query.isPending,
    failed: query.isError && !query.data,
    unavailable: query.error instanceof CellUnavailableError,
    signInPending: query.error instanceof CellSignInPendingError,
    hasMore: query.hasNextPage,
    loadingMore: query.isFetchingNextPage,
    reload: useCallback(() => {
      void refetch();
    }, [refetch]),
    loadMore: useCallback(() => {
      void fetchNextPage();
    }, [fetchNextPage]),
  };
}

function ChannelView({
  api,
  orgId,
  channel,
  readState,
  joined,
  pending,
  client,
  onOriginalDeleted,
  replyTarget,
  onReplyTargetChange,
  otherNames,
  infoOpen,
  onInfoOpenChange,
  onGone,
  onLeaving,
  onThreadChange,
  threadRequest,
  onThreadRequestHandled,
  jumpRequest,
  onJumpRequestHandled,
  onGoToMessage,
  forwardTargets,
  onForwarded,
  onAddPeople,
}: {
  api: MessagingApi;
  orgId: string;
  channel: Channel;
  /** The person's read state of the channel as the list has it now; missing when the server has read state off. */
  readState: ReadState | undefined;
  /** The channel is in the person's own list (the sidebar). */
  joined: boolean;
  pending: ReturnType<typeof usePendingMessages>;
  /** The cell's live connection (null while live updates are off): typing goes through it. */
  client: RealtimeClient | null;
  /** A message was deleted: replies being written to it, and reply targets naming it, forget it. */
  onOriginalDeleted: (messageId: string) => void;
  /** The message the next one replies to, if the person chose one. */
  replyTarget: ReplyTarget | undefined;
  onReplyTargetChange: (channelId: string, target: ReplyTarget | undefined) => void;
  /** Names of the other channels the person can see. */
  otherNames: readonly string[];
  infoOpen: boolean;
  onInfoOpenChange: (open: boolean) => void;
  /** The channel cannot be read any more, or the person left it. */
  onGone: (conversationId: string) => void;
  /** The person is about to leave the channel themself (`started`), or that leave failed. */
  onLeaving: (conversationId: string, started: boolean) => void;
  /** The thread open in the side panel changed (undefined: none, or its first reply is not sent yet). */
  onThreadChange: (threadId: string | undefined) => void;
  /** A thread chosen in the followed threads, to open in the panel (once the channel view is there). */
  threadRequest: ThreadRequest | undefined;
  onThreadRequestHandled: () => void;
  /** A message to show in this conversation (the original of a forwarded copy), once its messages are there. */
  jumpRequest: JumpRequest | undefined;
  onJumpRequestHandled: () => void;
  /** Goes to a message of any conversation. */
  onGoToMessage: (request: JumpRequest) => void;
  /** The person's own conversations: where a message can be forwarded to. */
  forwardTargets: readonly Channel[];
  /** A message was forwarded (the dialog is closed). */
  onForwarded: (result: Forwarded) => void;
  /** Add people to this group message: opens the new message dialog for a new group with them. */
  onAddPeople: (conversation: Channel) => void;
}) {
  const t = useTranslate(messages);
  const { user } = useAuth();
  const query = useChannelMessages(api, orgId, channel.id);
  // Plan limits (step 20): the oldest page ends at the boundary of the visible history, so say why nothing older shows.
  const atBoundary =
    config.planLimitsEnabled &&
    !query.hasNextPage &&
    query.data?.pages.at(-1)?.historyBoundaryReached === true;
  const visibleDays = useVisibleHistoryDays(api, orgId, atBoundary);
  // A window in the history (after a jump to a message, or reading far back): no live messages, no unsent rows.
  const { detached } = query;
  // Names of the organization's members, loaded page by page only while an author on screen is unknown.
  const members = useOrganizationMembers(api, orgId);
  // The channel's kind, archive state and member count; the messages do not wait for it.
  const detail = useConversation(api, orgId, channel.id);
  const info = detail.data;
  const kind = info?.kind ?? channel.kind;
  const isDirect = config.dmsEnabled && isDirectKind(kind);
  const isGroup = isDirect && kind === 'group_dm';
  const isPrivate = kind === 'private_channel';
  const archived = info ? info.archivedAt !== null : false;
  // A public channel read without having joined it: no composer, a bar to join instead.
  const previewing = !joined && info !== undefined && info.role === null && info.kind === 'public_channel';
  // A previewed channel gets no live events, so its Files and Links lists would be old when it is opened again
  // within the cache time: they are dropped when the person leaves it (joining keeps them, the events follow then).
  const previewingNow = useRef(false);
  useEffect(() => {
    previewingNow.current = previewing;
  }, [previewing]);
  const previewQueries = useQueryClient();
  useEffect(() => {
    const conversationId = channel.id;
    return () => {
      if (previewingNow.current) dropTabLists(previewQueries, orgId, conversationId);
    };
  }, [previewQueries, orgId, channel.id]);
  // Until the detail says whether the person has joined, a channel outside the list shows neither composer nor bar.
  const stateKnown = joined || info !== undefined;
  // Set when the person joins from the bar: the composer that replaces it takes the keyboard focus.
  const [joinedFromBar, setJoinedFromBar] = useState(false);

  const names = useMemo(
    () =>
      new Map(
        members.data?.pages.flatMap((page) =>
          page.members.map((member) => [member.accountId, member.displayName]),
        ),
      ),
    [members.data],
  );
  // From the sign-in's claims (the token's `sub`); the members' own entry (the only one with an email) is the
  // fallback for a sign-in client that does not know it.
  const ownAccountId = useMemo(
    () =>
      user.accountId ??
      members.data?.pages
        .flatMap((page) => page.members)
        .find((member) => member.email !== null && member.email.toLowerCase() === user.email.toLowerCase())
        ?.accountId,
    [members.data, user.accountId, user.email],
  );
  // A DM or group message is called by its people; the list's copy of them is the newer one.
  const participants = channel.participantAccountIds ?? info?.participantAccountIds;
  const name = isDirect
    ? directTitle(
        participantNames(participants, (accountId) => names.get(accountId), t),
        t,
        undefined,
        kind === 'dm' ? 'dm' : 'group_dm',
      )
    : (info?.name ?? channel.name);
  const mentionName = useCallback((accountId: string) => names.get(accountId), [names]);
  const authorName = useCallback((accountId: string) => names.get(accountId) ?? t('member'), [names, t]);
  /** Own messages carry the account's name, as everyone else sees them. */
  const nameOf = useCallback(
    (accountId: string) => (accountId === ownAccountId ? user.name : authorName(accountId)),
    [ownAccountId, user.name, authorName],
  );
  const notifyTyping = useNotifyTyping(client, orgId, channel.id, config.typingEnabled);

  const pendingHere = pending.forChannel(channel.id);

  // A conversation the person lost access to answers 404 everywhere: leave it instead of showing an error.
  const lost = isConversationGone(query.error) || isConversationGone(detail.error);
  useEffect(() => {
    if (lost) onGone(channel.id);
  }, [lost, onGone, channel.id]);
  // A send refused because the channel was archived or taken away meanwhile: read its state again, which shows the
  // archive banner or leaves the channel.
  const refused = pendingHere.some(
    (item) =>
      item.status === 'failed' &&
      (item.code === 'messaging.conversation_archived' || item.code === 'messaging.conversation_not_found'),
  );
  const { refetch: refetchDetail } = detail;
  useEffect(() => {
    if (refused) void refetchDetail();
  }, [refused, refetchDetail]);
  const confirmed = useMemo(() => oldestFirst(query.data), [query.data]);
  // The key each message had in the last committed list: its tombstone keeps it, so the row is not drawn anew (and
  // loses focus) when the message is deleted. Kept here, not in the cache, because a tombstone holds no author or
  // client id. It is state, written only from committed rows (a render that React discards changes nothing), and
  // render only reads it.
  const [rowKeys, setRowKeys] = useState<ReadonlyMap<string, string>>(() => new Map());
  const rows = useMemo<Row[]>(() => {
    const keys = rowKeys;
    const known = new Set(confirmed.map((message) => message.id));
    const knownClient = new Set(confirmed.map((message) => message.clientMessageId));
    // Confirmed messages not in a fetched page yet are shown from the pending list (only next to the newest page).
    const overlay = detached
      ? []
      : pendingHere.flatMap((item) =>
          item.message && !known.has(item.message.id)
            ? [{ key: rowKey(item.message), message: item.message, overlay: true }]
            : [],
        );
    // Unsent messages belong after the newest ones: a window in the history does not show them (they stay pending,
    // and come back with the newest messages).
    const unsent = (detached ? [] : pendingHere)
      .filter((item) => item.status !== 'confirmed' && !knownClient.has(item.clientMessageId))
      .map((item) => ({
        key: rowKey({ authorAccountId: ownAccountId ?? '', clientMessageId: item.clientMessageId, id: '' }),
        pending: item,
      }));
    const confirmedRows = confirmed.map((message) =>
      stableRow(message, message.deletedAt ? (keys.get(message.id) ?? message.id) : rowKey(message)),
    );
    return [...confirmedRows, ...overlay, ...unsent];
  }, [confirmed, pendingHere, detached, ownAccountId, rowKeys]);
  // Remember what was committed: only the messages in the list, and only when something changed.
  useLayoutEffect(() => {
    // Recording what React committed is the point of this effect; it sets state only when the keys changed.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    setRowKeys((current) => {
      const next = new Map<string, string>();
      for (const row of rows) if (row.message) next.set(row.message.id, row.key);
      const same = next.size === current.size && [...next].every(([id, key]) => current.get(id) === key);
      return same ? current : next;
    });
  }, [rows]);

  // Confirmed messages leave the pending list once a fetched page has them.
  const { prune } = pending;
  useEffect(() => {
    prune(channel.id, new Set(confirmed.map((message) => message.id)));
  }, [confirmed, channel.id, prune]);

  // Names of authors not known yet: the next page of members, a few pages at most.
  const {
    hasNextPage: moreMembers,
    isFetchingNextPage: loadingMembers,
    fetchNextPage: fetchMembers,
  } = members;
  const unknownAuthor = confirmed.some(
    (message) =>
      !message.deletedAt &&
      (!names.has(message.authorAccountId) ||
        (message.replyTo?.authorAccountId != null && !names.has(message.replyTo.authorAccountId)) ||
        (message.pinned != null && !names.has(message.pinned.by))),
  );
  useEffect(() => {
    if (
      unknownAuthor &&
      moreMembers &&
      !loadingMembers &&
      members.data &&
      members.data.pages.length < MAX_MEMBER_PAGES
    ) {
      void fetchMembers();
    }
  }, [unknownAuthor, moreMembers, loadingMembers, members.data, fetchMembers]);

  // The tabs' people are named like the authors: further pages of members are read while a name is unknown.
  const isNameKnown = useCallback(
    (accountId: string) => names.has(accountId) || accountId === ownAccountId,
    [names, ownAccountId],
  );
  const needNames = useCallback(() => {
    if (moreMembers && !loadingMembers && members.data && members.data.pages.length < MAX_MEMBER_PAGES) {
      // Several lists may ask at once: a second ask must not cancel and repeat the read that is on its way.
      void fetchMembers({ cancelRefetch: false });
    }
  }, [moreMembers, loadingMembers, members.data, fetchMembers]);

  const { fetchNextPage, fetchNewer } = query;
  const loadEarlier = useCallback(() => {
    void fetchNextPage();
  }, [fetchNextPage]);
  const loadNewer = useCallback(() => {
    void fetchNewer();
  }, [fetchNewer]);
  // Going to the original of a quote that is not loaded (with replying, Phase 2 step 9): the view becomes a window
  // around it. An original that cannot be read any more leaves the view as it is, with a short notice.
  const { jumpTo, returnToLatest, cancelJump } = query;
  const [jumpNotice, setJumpNotice] = useState<'gone' | 'failed'>();
  const jumpUnloaded = useCallback(
    async (messageId: string) => {
      setJumpNotice(undefined);
      const result = await jumpTo(messageId);
      // A jump overtaken by another, by a return to the newest messages or by a send has nothing to say.
      if (result === 'gone' || result === 'failed') setJumpNotice(result);
      return result === 'shown';
    },
    [jumpTo],
  );
  const jumpToLatest = useCallback(() => {
    setJumpNotice(undefined);
    void returnToLatest();
  }, [returnToLatest]);
  // A cursor of another epoch (a restored cell, ADR 0011): what is held cannot be continued, so the view starts over
  // from the newest messages, as when the channel is opened. Until step 15 the client keeps no epoch of its own: the
  // newest view's reads carry none, so only the cursors of a jump's window (which carry its answer's epoch) can be
  // told apart here; the contract's comparison of a cached epoch is not done yet.
  const resync = isResyncRequired(query.error);
  useEffect(() => {
    if (!resync) return;
    listRef.current?.followLatest();
    void returnToLatest();
  }, [resync, returnToLatest]);
  const { retry: retryMessage, discard: discardMessage } = pending;
  const markOriginalDeleted = onOriginalDeleted;
  const retry = useCallback(
    (clientMessageId: string) => {
      retryMessage(channel.id, clientMessageId);
    },
    [retryMessage, channel.id],
  );
  const discard = useCallback(
    (clientMessageId: string) => {
      discardMessage(channel.id, clientMessageId);
    },
    [discardMessage, channel.id],
  );
  // A send refused because the person has not joined the channel: join it, then send the same message again. A failed
  // join leaves the message as it is, so the action can be tried again.
  const queryClient = useQueryClient();
  const join = useCallback(
    (clientMessageId: string) => {
      api
        .joinConversation(orgId, channel.id)
        .then(() => {
          void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
          retryMessage(channel.id, clientMessageId);
        })
        .catch(() => undefined);
    },
    [api, orgId, channel.id, queryClient, retryMessage],
  );

  // Edit and delete one's own messages (Phase 2 step 9): off without its flag, and the editor is the rich text one.
  const editEnabled = config.messageEditEnabled && config.richTextEnabled;
  const [editingId, setEditingId] = useState<string | undefined>();
  /** The message the person asked to delete, until they answer the question. */
  const [deleting, setDeleting] = useState<string | undefined>();
  /** What went wrong with the last delete (an edit shows its error in its own editor). */
  const [changeError, setChangeError] = useState('');
  // Saved messages and reminders (Phase 2 step 18): the save button of the messages, here and in the thread panel.
  const { saving: messageSaving, dialog: savingDialog } = useMessageSaving({
    api,
    orgId,
    onError: setChangeError,
  });
  const locale = useLocale();
  // A message deleted while it is edited (by a live event) is not edited any more.
  const activeEditingId =
    editingId !== undefined && !confirmed.some((message) => message.id === editingId && message.deletedAt)
      ? editingId
      : undefined;
  /** The editor just started by the person takes the focus once; one drawn again later does not. */
  const focusEditorFor = useRef<string>(undefined);
  /** An edit is being saved: its editor stays (it shows the answer's error) until the answer comes. */
  const saving = useRef(false);
  const startEdit = useCallback((messageId: string) => {
    if (saving.current) return;
    focusEditorFor.current = messageId;
    setEditingId(messageId);
  }, []);
  const takeFocus = useCallback((messageId: string) => {
    const mine = focusEditorFor.current === messageId;
    if (mine) focusEditorFor.current = undefined;
    return mine;
  }, []);
  /** The message the delete dialog was opened for: its row takes the focus when the dialog closes. */
  const refocusId = useRef<string>(undefined);
  const listRef = useRef<MessageListHandle>(null);
  /** The conversation whose cache holds the message being deleted: the channel, or a thread. */
  const deleteIn = useRef<string>(channel.id);
  const askToDelete = useCallback(
    (messageId: string, cacheId: string = channel.id) => {
      refocusId.current = messageId;
      deleteIn.current = cacheId;
      setDeleting(messageId);
    },
    [channel.id],
  );
  useEffect(() => {
    if (deleting !== undefined) return;
    const id = refocusId.current;
    refocusId.current = undefined;
    // The dialog's own return of focus aims at the button that opened it, which is gone with the action bar: the
    // list puts the focus on the row (scrolling to it if needed), or on its own tab stop if the row is gone.
    if (id !== undefined) listRef.current?.focusRow(rowKeys.get(id) ?? id);
  }, [deleting, rowKeys]);
  // Forwarding (Phase 2 step 16): the dialog is for one message; its row takes the focus back when it closes.
  const [forwardOf, setForwardOf] = useState<Message | undefined>();
  const forwardRefocus = useRef<string>(undefined);
  const openForward = useCallback((message: Message) => {
    forwardRefocus.current = message.id;
    setForwardOf(message);
  }, []);
  useEffect(() => {
    if (forwardOf !== undefined) return;
    const id = forwardRefocus.current;
    forwardRefocus.current = undefined;
    if (id !== undefined) listRef.current?.focusRow(rowKeys.get(id) ?? id);
  }, [forwardOf, rowKeys]);
  const goToOriginal = useCallback(
    (forward: Forward) => {
      if (!forward.originalMessageId || !forward.originalConversationId) return;
      onGoToMessage({
        conversationId: forward.originalConversationId,
        messageId: forward.originalMessageId,
        ...(forward.threadId && forward.rootMessageId
          ? { threadId: forward.threadId, rootMessageId: forward.rootMessageId }
          : {}),
      });
    },
    [onGoToMessage],
  );
  const forwarding = useMemo<MessageForwarding>(
    () => ({ goToOriginal, ...(config.forwardingEnabled ? { open: openForward } : {}) }),
    [goToOriginal, openForward],
  );
  const cancelEdit = useCallback(() => {
    setEditingId(undefined);
  }, []);
  const saveEdit = useCallback(
    async (messageId: string, blocks: Block[], cacheId: string = channel.id): Promise<string | undefined> => {
      saving.current = true;
      try {
        const edited = await api.editMessage(orgId, messageId, blocks);
        // A fetch that started before the answer could return the old content and overwrite it.
        await queryClient.cancelQueries({ queryKey: messagesKey(orgId, cacheId) });
        // The answer to an edit of a reference row is the reply (another id): it goes to the row and to the thread.
        if (edited.id === messageId || !applyEditThroughRow(queryClient, orgId, cacheId, messageId, edited)) {
          applyMessageChange(queryClient, orgId, cacheId, edited);
        }
        // Only this message's editor closes: another may have been opened while the answer was on its way.
        setEditingId((current) => (current === messageId ? undefined : current));
        setChangeError('');
        return undefined;
      } catch (error) {
        if (isMessageDeleted(error)) {
          // Deleted meanwhile (a live event may not have come yet): there is nothing left to edit.
          deleteMessageOptimistically(queryClient, orgId, cacheId, messageId);
          setEditingId((current) => (current === messageId ? undefined : current));
          return undefined;
        }

        return messageChangeErrorText(error, t, locale);
      } finally {
        saving.current = false;
      }
    },
    [api, orgId, channel.id, queryClient, t, locale],
  );
  const confirmDelete = useCallback(
    async (messageId: string) => {
      setDeleting(undefined);
      const cacheId = deleteIn.current;
      setChangeError('');
      await queryClient.cancelQueries({ queryKey: messagesKey(orgId, cacheId) });
      // Shown as deleted at once; put back if the server refuses.
      const original = deleteMessageOptimistically(queryClient, orgId, cacheId, messageId);
      try {
        await api.deleteMessage(orgId, messageId);
        // A read that finished in between may have brought the message back: it is deleted.
        await queryClient.cancelQueries({ queryKey: messagesKey(orgId, cacheId) });
        deleteMessageOptimistically(queryClient, orgId, cacheId, messageId);
        // Unsent and just-sent replies to it must not keep its author and text either.
        markOriginalDeleted(messageId);
      } catch (error) {
        if (isMessageDeleted(error)) return;
        if (original) restoreMessage(queryClient, orgId, cacheId, original);
        // What was put back is the copy from before; read the channel again for the real one.
        void queryClient.invalidateQueries({ queryKey: messagesKey(orgId, cacheId) });
        setChangeError(messageChangeErrorText(error, t, locale));
      }
    },
    [api, orgId, queryClient, t, locale, markOriginalDeleted],
  );
  const editing = useMemo<MessageEditing | undefined>(
    () =>
      editEnabled
        ? {
            start: startEdit,
            cancel: cancelEdit,
            save: saveEdit,
            remove: (messageId) => {
              askToDelete(messageId);
            },
            takeFocus,
          }
        : undefined,
    [editEnabled, startEdit, cancelEdit, saveEdit, askToDelete, takeFocus],
  );
  // Reactions (Phase 2 step 10): off without their flag. A reaction is shown at once and taken back if refused. One
  // request at a time per message and emoji: a press meanwhile only records what the person wants now, and that is
  // sent when the first request is done, so add and undo in a quick row end undone.
  const reactionsBusy = useRef(new Map<string, { want: boolean }>());
  const toggleReaction = useCallback(
    async (target: Message, emoji: string, cacheId: string = channel.id) => {
      if (ownAccountId === undefined || target.deletedAt || !target.reactions) return;
      const key = `${target.id}/${emoji}`;
      const busy = reactionsBusy.current.get(key);
      // What the cache shows is what the person last asked for.
      const current =
        reactionStateOf(queryClient, orgId, cacheId, target.id, emoji) ??
        target.reactions.some((reaction) => reaction.emoji === emoji && reaction.reactedByMe);
      const on = !current;
      setChangeError('');
      reactOptimistically(queryClient, orgId, cacheId, target.id, emoji, on, ownAccountId);
      if (busy) {
        busy.want = on;
        return;
      }

      const entry = { want: on };
      reactionsBusy.current.set(key, entry);
      let sent = on;
      try {
        for (;;) {
          await (sent ? api.addReaction : api.removeReaction)(orgId, target.id, emoji);
          if (entry.want === sent) break;
          sent = entry.want;
        }
      } catch (error) {
        if (error instanceof ApiError) {
          // Put back by the opposite change, not by a copy: a live change may have come in meanwhile.
          reactOptimistically(queryClient, orgId, cacheId, target.id, emoji, !sent, ownAccountId);
          if (isMessageDeleted(error)) {
            deleteMessageOptimistically(queryClient, orgId, cacheId, target.id);
          } else {
            setChangeError(messageChangeErrorText(error, t, locale));
          }
        } else {
          // No answer (network, timeout): the request may or may not have been done, so read the truth again.
          void queryClient.invalidateQueries({ queryKey: messagesKey(orgId, cacheId) });
          setChangeError(messageChangeErrorText(error, t, locale));
        }
      } finally {
        reactionsBusy.current.delete(key);
      }
    },
    [api, orgId, channel.id, queryClient, ownAccountId, t, locale],
  );
  const reacting = useMemo<MessageReacting | undefined>(
    () =>
      config.messageReactionsEnabled
        ? { toggle: (target, emoji) => void toggleReaction(target, emoji) }
        : undefined,
    [toggleReaction],
  );
  // Read state (Phase 2 step 11): off without its flag or when the server sends none. The "Yeni" line and the banner
  // come from the position as it was when the channel was opened; they stay while it is open and are drawn again only
  // when an explicit change (a mark, on this device or another) bumps the version. Automatic reads never do.
  const readOn = config.readStateEnabled && readState !== undefined;
  const [baseline, setBaseline] = useState<ReadState | undefined>();
  if (config.readStateEnabled && readState && (!baseline || baseline.version !== readState.version)) {
    setBaseline(readState);
  }
  // The Pinned panel: offered once a message of the channel carries `pinned` (the server has pins on).
  const pinsAvailable =
    config.messagePinsEnabled && confirmed.some((message) => message.pinned !== undefined);
  const [pinsOpen, setPinsOpen] = useState(false);
  // The tab row under the title (Phase 2 step 25, docs/design: SearchFiles, screen 2): Messages, Files, Links and the
  // pinned messages. Files needs the attachments flag, Links the rich text one (the server writes link rows only for
  // rich text), and both need the cell's lists. With neither, there is no row and the header is as it was.
  const showFiles = config.attachmentsEnabled && api.tabs !== undefined;
  const showLinks = config.richTextEnabled && api.tabs !== undefined;
  const tabRow = showFiles || showLinks;
  const tabsBase = useId();
  const [mainTab, setMainTab] = useState<MainTab>('messages');
  const tabButtons = useRef(new Map<MainTab, HTMLButtonElement>());
  const tabList = useMemo<readonly MainTab[]>(
    () => [
      'messages',
      ...(showFiles ? (['files'] as const) : []),
      ...(showLinks ? (['links'] as const) : []),
      ...(pinsAvailable ? (['pins'] as const) : []),
    ],
    [showFiles, showLinks, pinsAvailable],
  );
  // A tab that is not offered any more (pins went away) shows the messages.
  const activeTab: MainTab = tabRow && tabList.includes(mainTab) ? mainTab : 'messages';
  const away = activeTab !== 'messages';
  // Where "go to message" of a tab is on its way: the messages come back first, then the jump or the thread opens.
  const [goToTick, setGoToTick] = useState(0);
  const goToTarget = useRef<GoToTarget | undefined>(undefined);
  const goToFromTab = useCallback((target: GoToTarget) => {
    goToTarget.current = target;
    setMainTab('messages');
    // The button that held the focus goes away: the focus moves to the Messages tab first. A jump that succeeds may move
    // it on to the message; one that fails leaves it there, with the notice in the messages view.
    tabButtons.current.get('messages')?.focus();
    setGoToTick((tick) => tick + 1);
  }, []);
  const { markRead, markUnread, markAllRead } = useReadActions({
    api,
    orgId,
    conversationId: channel.id,
    ownAccountId,
  });
  // Escape on another tab must not mark messages that are not on screen as read.
  useReadShortcuts({
    enabled: readOn && !away,
    markRead,
    markAllRead: () => {
      void markAllRead();
    },
  });
  const reportViewed = useReadReporting({
    api,
    orgId,
    conversationId: channel.id,
    enabled: readOn,
    ownAccountId,
  });
  const { first: firstUnread, loaded: firstUnreadLoaded } = useFirstUnread({
    api,
    orgId,
    conversationId: channel.id,
    baseline: readOn ? baseline : undefined,
    confirmed,
    loadedFromStart: !query.hasNextPage,
    ownAccountId,
  });
  const unreadSince = useMemo(() => {
    if (!firstUnread) return undefined;
    const time = formatMessageTime(new Date(firstUnread.createdAt), locale, new Date());
    return locale === 'tr' ? turkishSince(time) : t('unreadSince', { time });
  }, [firstUnread, locale, t]);
  const markReadFromBanner = useCallback(() => {
    markRead();
    // The banner goes away with the button that had the focus: the log takes it.
    listRef.current?.focusRow('');
  }, [markRead]);
  const goToFirstUnread = useCallback(() => {
    if (firstUnread) listRef.current?.jumpTo(firstUnread.id);
  }, [firstUnread]);
  // Who has seen the person's own newest message (DMs: the people; channels: how many); only the author may ask.
  const seenTarget =
    readOn && !detached
      ? confirmed.findLast((message) => message.authorAccountId === ownAccountId)
      : undefined;
  const conversationKind = info?.kind ?? channel.kind;
  // The count of a channel is read again only while the message is on screen (contract: "while the message is visible").
  const seenSeq = useRef<number>(undefined);
  seenSeq.current = seenTarget?.seq;
  const [seenOnScreen, setSeenOnScreen] = useState(false);
  const viewed = useCallback(
    (highest: number, lowest: number) => {
      reportViewed(highest);
      const target = seenSeq.current;
      setSeenOnScreen(target !== undefined && lowest > 0 && lowest <= target && target <= highest);
    },
    [reportViewed],
  );
  const seen = useSeen(
    api,
    orgId,
    channel.id,
    seenTarget && !seenTarget.deletedAt ? seenTarget.id : undefined,
    conversationKind !== 'dm' && conversationKind !== 'group_dm' && seenOnScreen,
  );
  const seenLine = useMemo(() => {
    const data = seen.data;
    if (!seenTarget || !data) return undefined;
    if (data.count !== undefined) {
      return data.count > 0
        ? { messageId: seenTarget.id, text: t('seenCount', { count: data.count }) }
        : undefined;
    }

    const accounts = data.accounts ?? [];
    if (accounts.length === 0) return undefined;
    const text =
      conversationKind === 'dm'
        ? t('seen')
        : t('seenBy', { names: accounts.map((id) => nameOf(id)).join(', ') });
    return { messageId: seenTarget.id, text };
  }, [seen.data, seenTarget, conversationKind, t, nameOf]);
  // Pins (Phase 2 step 10): off without their flag, and the button is offered only to people with `messages.pin` (the
  // server checks it again: a refusal puts the pin back and says so). The pin is shown at once and taken back if
  // refused. One request at a time per message: a press meanwhile does nothing.
  const permissions = useMyPermissions(api, orgId, config.messagePinsEnabled || isGroup);
  const canPin = permissions.data?.includes(PIN_PERMISSION) === true;
  const pinsBusy = useRef(new Set<string>());
  const togglePin = useCallback(
    async (target: Message, cacheId: string = channel.id) => {
      if (ownAccountId === undefined || target.deletedAt || target.pinned === undefined) return;
      if (pinsBusy.current.has(target.id)) return;
      const on = target.pinned === null;
      setChangeError('');
      const undo = pinOptimistically(
        queryClient,
        orgId,
        cacheId,
        target.id,
        on ? { by: ownAccountId, at: new Date().toISOString() } : null,
      );
      // Unpinned from the panel: the item leaves the list at once.
      if (!on) dropPinOptimistically(queryClient, orgId, cacheId, target.id);
      pinsBusy.current.add(target.id);
      try {
        await (on ? api.pinMessage : api.unpinMessage)(orgId, target.id);
        // The list shows the change from the live event; this covers an event that does not come.
        void queryClient.invalidateQueries({ queryKey: pinsKey(orgId, cacheId) });
      } catch (error) {
        if (error instanceof ApiError) {
          if (undo) undoPin(queryClient, orgId, cacheId, target.id, undo);
          void queryClient.invalidateQueries({ queryKey: pinsKey(orgId, cacheId) });
          setChangeError(messageChangeErrorText(error, t, locale));
        } else {
          // No answer (network, timeout): the request may or may not have been done, so read the truth again.
          void queryClient.invalidateQueries({ queryKey: messagesKey(orgId, cacheId) });
          void queryClient.invalidateQueries({ queryKey: pinsKey(orgId, cacheId) });
          setChangeError(messageChangeErrorText(error, t, locale));
        }
      } finally {
        pinsBusy.current.delete(target.id);
      }
    },
    [api, orgId, channel.id, queryClient, ownAccountId, t, locale],
  );
  const pinning = useMemo<MessagePinning | undefined>(
    () => (config.messagePinsEnabled && canPin ? { toggle: (target) => void togglePin(target) } : undefined),
    [canPin, togglePin],
  );
  const pinsButton = useRef<HTMLButtonElement>(null);
  const closePins = useCallback((returnFocus: boolean) => {
    setPinsOpen(false);
    if (returnFocus) pinsButton.current?.focus();
  }, []);
  const goToPinned = useCallback(
    (messageId: string) => {
      setPinsOpen(false);
      if (tabRow) goToFromTab({ messageId });
      else listRef.current?.jumpTo(messageId);
    },
    [tabRow, goToFromTab],
  );
  /** ArrowUp in the empty composer: the person's newest own message in the loaded list, if it can be edited. */
  const editNewest = useCallback(() => {
    if (detached || ownAccountId === undefined) return;
    const newest = confirmed.findLast(
      (message) => !message.deletedAt && message.authorAccountId === ownAccountId,
    );
    if (newest && newest.kind !== 'poll' && editableBlocks(newest.blocks, newest.text) !== null)
      startEdit(newest.id);
  }, [detached, ownAccountId, confirmed, startEdit]);

  // A delete can be learned without a live event (a read, a catch-up, a refused edit): unsent and just-sent replies
  // to a message that is a tombstone in the loaded list must forget its author and text all the same.
  const quotedIds = [
    replyTarget?.messageId,
    ...pendingHere.flatMap((item) => [item.replyTo?.messageId, item.message?.replyTo?.messageId]),
  ];
  const deletedQuotedIds = confirmed
    .filter((message) => message.deletedAt && quotedIds.includes(message.id))
    .map((message) => message.id)
    .join(',');
  useEffect(() => {
    for (const id of deletedQuotedIds === '' ? [] : deletedQuotedIds.split(',')) markOriginalDeleted(id);
  }, [deletedQuotedIds, markOriginalDeleted]);

  // Replying with a quote (Phase 2 step 9): off without its flag, and only where there is a composer to write in.
  const composerShown = !archived && !previewing && stateKnown;
  const replyEnabled = config.messageReplyEnabled && composerShown;
  const composerRef = useRef<ComposerHandle>(null);
  // The target holds the original's id and author: its text is read from the loaded list when the bar is drawn, so
  // an edit shows in the bar and a deleted original never stays in it. In a window in the history (a jump) that does
  // not hold it, the bar stays with the author's name and no excerpt.
  const original = useMemo<Pick<Message, 'id' | 'authorAccountId' | 'text' | 'deletedAt'> | undefined>(() => {
    if (!replyTarget) return undefined;
    const loaded = rows.find((row) => row.message?.id === replyTarget.messageId)?.message;
    if (loaded || !detached || replyTarget.authorAccountId === undefined) return loaded;
    return { id: replyTarget.messageId, authorAccountId: replyTarget.authorAccountId, text: '' };
  }, [replyTarget, rows, detached]);
  // An original that is not in the loaded list (or is a tombstone) ends the reply quietly, once the list is there.
  // Known limit: this also happens when the page that held the original is evicted (`maxPages`) or when a reset
  // reloads only the newest page; the person then picks the message again.
  // A window in the history (a jump) may not hold it: the target stays until the newest messages are back.
  const targetGone =
    replyTarget !== undefined &&
    query.data !== undefined &&
    (original ? Boolean(original.deletedAt) : !detached);
  // A send that the server refused because its original is gone ends the reply to that original too.
  const targetRefused =
    replyTarget !== undefined &&
    pendingHere.some(
      (item) =>
        item.status === 'failed' &&
        item.replyTo?.messageId === replyTarget.messageId &&
        (item.code === 'messaging.reply_invalid' || item.code === 'messaging.message_reply_unavailable'),
    );
  const dropTarget = targetGone || targetRefused;
  useEffect(() => {
    if (dropTarget) onReplyTargetChange(channel.id, undefined);
  }, [dropTarget, onReplyTargetChange, channel.id]);
  const activeReply = replyEnabled && !dropTarget && original ? original : undefined;
  // The composer takes the focus once the bar is drawn: each request (a number) asks for it once.
  const [focusRequest, setFocusRequest] = useState(0);
  useEffect(() => {
    if (focusRequest > 0) composerRef.current?.focus();
  }, [focusRequest]);
  const startReply = useCallback(
    (target: Message) => {
      onReplyTargetChange(channel.id, { messageId: target.id, authorAccountId: target.authorAccountId });
      setFocusRequest((count) => count + 1);
    },
    [onReplyTargetChange, channel.id],
  );
  const cancelReply = useCallback(() => {
    onReplyTargetChange(channel.id, undefined);
    setFocusRequest((count) => count + 1);
  }, [onReplyTargetChange, channel.id]);
  const ta = useTranslate(attachmentMessages);
  const replyBar = activeReply && {
    name: activeReply.authorAccountId === ownAccountId ? user.name : authorName(activeReply.authorAccountId),
    text: truncateQuote(textOrFiles(activeReply, activeReply.text, ta)),
  };
  // Scheduling what the composer holds (Phase 2 step 18), and the warning when a DM's people are outside working hours.
  const clearReplyTarget = useCallback(() => {
    onReplyTargetChange(channel.id, undefined);
  }, [onReplyTargetChange, channel.id]);
  // Polls (Phase 2 step 19): the composer's "+" menu entry, and what the poll rows of the list need.
  const composerPolls = useComposerPolls({ api, orgId, conversationId: channel.id });
  const pollsValue = useMemo<PollsContextValue | null>(
    () =>
      config.pollsEnabled && api.polls
        ? { api: api.polls, orgId, conversationId: channel.id, ownAccountId, nameOf }
        : null,
    [api.polls, orgId, channel.id, ownAccountId, nameOf],
  );
  // Attachments (Phase 2 step 22): the composer's attach button and the files of the messages in the list.
  const attachmentsValue = useAttachmentsContextValue(api, orgId, ownAccountId);
  const composerAttachments = useComposerAttachments(api, orgId, channel.id);
  const { schedule: composerSchedule, banner: offHoursBanner } = useComposerSchedule({
    api,
    orgId,
    conversationId: channel.id,
    isDirect,
    nameOf: authorName,
    target: { replyToMessageId: activeReply?.id },
    onScheduled: activeReply ? clearReplyTarget : undefined,
  });

  // Threads (Phase 2 step 12): offered once a message of the channel carries `kind` (the server has threads on). A thread
  // opens in a side panel, only when the person asks for it; its root stays as it was when opened if it is not loaded.
  const threadsAvailable = config.threadsEnabled && confirmed.some((message) => message.kind !== undefined);
  const [thread, setThread] = useState<{
    rootId?: string;
    threadId?: string;
    root?: Message;
    focusId?: string;
    /** Plan limits (step 20): the root is outside the visible history (a read of it answered 404). */
    rootHidden?: boolean;
  }>();
  /** The message whose summary (or row) takes the focus back when the panel closes. */
  const threadOpener = useRef<string>(undefined);
  const openThread = useCallback((message: Message) => {
    threadOpener.current = message.id;
    setPinsOpen(false);
    setMainTab('messages');
    setThread({
      rootId: message.id,
      ...(message.thread ? { threadId: message.thread.threadId } : {}),
      root: message,
    });
  }, []);
  // Read through a ref, so opening a thread by id does not make a new `threading` (and draw every row again) with
  // every change of the loaded messages.
  const confirmedRef = useRef(confirmed);
  useLayoutEffect(() => {
    confirmedRef.current = confirmed;
  });
  const openThreadById = useCallback(
    (openId: string, fromMessageId: string, rootMessageId?: string, focusId?: string) => {
      threadOpener.current = fromMessageId;
      setPinsOpen(false);
      setMainTab('messages');
      // The reference row names the thread and (on a server that sends it) its root; a root that is not loaded is read
      // below. Without the root's id it is known only if it is among the loaded messages.
      const root = confirmedRef.current.find((message) =>
        rootMessageId === undefined ? message.thread?.threadId === openId : message.id === rootMessageId,
      );
      setThread({
        threadId: openId,
        ...(root ? { rootId: root.id, root } : rootMessageId === undefined ? {} : { rootId: rootMessageId }),
        // The reply to show and mark in the panel (the original of a forwarded copy).
        ...(focusId === undefined ? {} : { focusId }),
      });
    },
    [],
  );
  const threading = useMemo<MessageThreading | undefined>(
    () => (threadsAvailable ? { open: openThread, openThread: openThreadById } : undefined),
    [threadsAvailable, openThread, openThreadById],
  );
  const rawThreadRoot =
    thread &&
    (confirmed.find((message) =>
      thread.rootId !== undefined
        ? message.id === thread.rootId
        : message.thread?.threadId === thread.threadId,
    ) ??
      thread.root);
  // The plan hides the root now (the boundary moved): neither the list nor the panel's own copy may show it.
  const rootFloor = config.planLimitsEnabled ? floorOf(orgId, channel.id) : 0;
  const rootNowHidden = rawThreadRoot !== undefined && rawThreadRoot.seq < rootFloor;
  const threadRoot = rootNowHidden ? undefined : rawThreadRoot;
  if (rootNowHidden && thread?.root) {
    // The panel's own copy of the root goes too (adjusted while rendering, as React allows for the component's own state).
    const next = { ...thread, rootHidden: true };
    delete next.root;
    setThread(next);
  }
  const threadId = threadRoot?.thread?.threadId ?? thread?.threadId;
  // A root that is not loaded (a reference row far from it) is read with the window around it, once.
  const missingRootId = thread && !threadRoot ? thread.rootId : undefined;
  useEffect(() => {
    if (missingRootId === undefined) return;
    const controller = new AbortController();
    api
      .listMessages(orgId, channel.id, { around: missingRootId }, controller.signal)
      .then((page) => {
        const found = page.messages.find((message) => message.id === missingRootId);
        if (found)
          setThread((current) => (current?.rootId === missingRootId ? { ...current, root: found } : current));
      })
      .catch((error: unknown) => {
        // The plan hides the root: the panel shows its placeholder instead of "not loaded".
        if (config.planLimitsEnabled && error instanceof ApiError && error.status === 404) {
          setThread((current) =>
            current?.rootId === missingRootId ? { ...current, rootHidden: true } : current,
          );
        }
      });
    return () => {
      controller.abort();
    };
  }, [missingRootId, api, orgId, channel.id]);
  const shownThread = threadsAvailable && thread !== undefined ? thread : undefined;
  // A followed thread whose root the plan hides says so in the list the person opened it from.
  const knownRootHidden = useIsRootHidden(orgId, threadId);
  // The workspace catches the open thread up with the channel after a reconnect.
  useEffect(() => {
    onThreadChange(shownThread ? threadId : undefined);
    return () => {
      onThreadChange(undefined);
    };
  }, [shownThread, threadId, onThreadChange]);
  // The person's position in the thread as the followed threads list it, to start the panel's reading from it.
  const initialThreadPosition = useMemo(
    () => (threadId === undefined ? undefined : knownThreadPosition(queryClient, orgId, threadId)),
    [queryClient, orgId, threadId],
  );
  // A thread chosen in the followed threads opens in the panel, once.
  useEffect(() => {
    if (!threadRequest || threadRequest.conversationId !== channel.id) return;
    // A request from outside is the one thing that opens the panel by itself; it is handled once and cleared.
    // eslint-disable-next-line react-hooks/set-state-in-effect
    openThreadById(threadRequest.threadId, threadRequest.rootMessageId, threadRequest.rootMessageId);
    onThreadRequestHandled();
  }, [threadRequest, channel.id, openThreadById, onThreadRequestHandled]);
  // The original of a forwarded copy, chosen from another (or this) conversation: shown once, when the messages are there.
  const messagesReady = query.data !== undefined;
  useEffect(() => {
    if (!jumpRequest || jumpRequest.conversationId !== channel.id || !messagesReady) return;
    onJumpRequestHandled();
    if (jumpRequest.threadId !== undefined) {
      // A saved reply does not know its thread's root: the thread opens by its id.
      // eslint-disable-next-line react-hooks/set-state-in-effect
      openThreadById(
        jumpRequest.threadId,
        jumpRequest.rootMessageId ?? jumpRequest.messageId,
        jumpRequest.rootMessageId,
        jumpRequest.messageId,
      );
    } else {
      listRef.current?.jumpTo(jumpRequest.messageId);
    }
  }, [jumpRequest, channel.id, messagesReady, onJumpRequestHandled, openThreadById]);
  // "Go to message" of a tab: the messages are back in the page now, so the message is scrolled to, or its thread opens.
  useEffect(() => {
    const target = goToTarget.current;
    if (target === undefined || activeTab !== 'messages') return;
    goToTarget.current = undefined;
    if (target.threadId !== undefined) {
      // A reply in a thread: the thread opens at that reply (its root is read if it is not loaded).
      openThreadById(
        target.threadId,
        target.rootMessageId ?? target.messageId,
        target.rootMessageId,
        target.messageId,
      );
    } else {
      listRef.current?.jumpTo(target.messageId);
    }
  }, [goToTick, activeTab, openThreadById]);
  const closeThread = useCallback((returnFocus: boolean) => {
    const opener = threadOpener.current;
    setThread(undefined);
    if (returnFocus && opener !== undefined) listRef.current?.focusThread(opener);
  }, []);
  const [followChoices, setFollowChoices] = useState<Readonly<Record<string, boolean>>>({});
  // A root read on its own (not in the channel's cache) is kept up to date by the summary events too.
  const snapshotId = thread?.root?.id;
  useEffect(() => {
    if (!client || snapshotId === undefined) return;
    return client.on('ThreadSummaryChanged', (event) => {
      if (event.orgId !== orgId || event.rootMessageId !== snapshotId) return;
      setThread((current) =>
        current?.root && event.versionSeq > (current.root.versionSeq ?? 0)
          ? {
              ...current,
              root: {
                ...current.root,
                versionSeq: event.versionSeq,
                thread: {
                  ...current.root.thread,
                  threadId: event.threadId,
                  replyCount: event.replyCount,
                  lastReplyAt: event.lastReplyAt,
                },
              },
            }
          : current,
      );
    });
  }, [client, orgId, snapshotId]);
  // Only a few choices are kept: they matter only while the server does not say (`thread.following`).
  const rememberChoice = useCallback((id: string, follow: boolean) => {
    setFollowChoices((current) => {
      // The newest choices stay (object keys keep the order they were added in).
      const entries = Object.entries({ ...current, [id]: follow });
      return Object.fromEntries(entries.slice(-MAX_FOLLOW_CHOICES));
    });
  }, []);
  const rootIdNow = threadRoot?.id;
  // The choice shows on the root at once (in the list's cache, and in the copy the panel holds of a root that is not
  // loaded); a refusal puts it back.
  const showFollowing = useCallback(
    (follow: boolean) => {
      if (rootIdNow !== undefined) setThreadFollowing(queryClient, orgId, channel.id, rootIdNow, follow);
      setThread((current) =>
        current?.root?.thread
          ? { ...current, root: { ...current.root, thread: { ...current.root.thread, following: follow } } }
          : current,
      );
    },
    [queryClient, orgId, channel.id, rootIdNow],
  );
  const changeFollowing = useCallback(
    async (follow: boolean): Promise<boolean> => {
      if (threadId === undefined) return false;
      const id = threadId;
      rememberChoice(id, follow);
      showFollowing(follow);
      try {
        await (follow ? api.followThread : api.unfollowThread)(orgId, id);
        return true;
      } catch {
        rememberChoice(id, !follow);
        showFollowing(!follow);
        return false;
      }
    },
    [api, orgId, threadId, showFollowing, rememberChoice],
  );
  // The replies get the same actions as the channel's messages (edit, delete, react, pin): the same requests, with the
  // changes shown in the thread's cache.
  const threadEditing = useMemo<MessageEditing | undefined>(
    () =>
      editEnabled && threadId !== undefined
        ? {
            start: startEdit,
            cancel: cancelEdit,
            save: (messageId, blocks) => saveEdit(messageId, blocks, threadId),
            remove: (messageId) => {
              askToDelete(messageId, threadId);
            },
            takeFocus,
          }
        : undefined,
    [editEnabled, threadId, startEdit, cancelEdit, saveEdit, askToDelete, takeFocus],
  );
  const threadReacting = useMemo<MessageReacting | undefined>(
    () =>
      config.messageReactionsEnabled && threadId !== undefined
        ? { toggle: (target, emoji) => void toggleReaction(target, emoji, threadId) }
        : undefined,
    [threadId, toggleReaction],
  );
  const threadPinning = useMemo<MessagePinning | undefined>(
    () =>
      config.messagePinsEnabled && canPin && threadId !== undefined
        ? { toggle: (target) => void togglePin(target, threadId) }
        : undefined,
    [canPin, threadId, togglePin],
  );

  // The group message's menu. Adding people makes a new group, so it is offered while the group has room (a group
  // has 8 other people at most); converting needs "channels.create-private", offered unless the list of the
  // person's permissions says they lack it (the server checks it again).
  const [groupDialog, setGroupDialog] = useState<'convert' | 'leave'>();
  const canConvert = permissions.data ? permissions.data.includes(CREATE_PRIVATE_PERMISSION) : true;
  const room = (participants?.length ?? 0) < MAX_DM_PEOPLE;
  const groupMenu = useMemo<MenuEntry[]>(
    () => [
      ...(room
        ? [
            {
              kind: 'item' as const,
              id: 'add',
              label: t('addPeople'),
              onSelect: () => {
                onAddPeople(channel);
              },
            },
          ]
        : []),
      ...(canConvert
        ? [
            {
              kind: 'item' as const,
              id: 'convert',
              label: t('convertTitle'),
              onSelect: () => {
                setGroupDialog('convert');
              },
            },
          ]
        : []),
      { kind: 'separator' as const, id: 'sep' },
      {
        kind: 'item' as const,
        id: 'leave',
        label: t('leaveGroup'),
        danger: true,
        onSelect: () => {
          setGroupDialog('leave');
        },
      },
    ],
    [room, canConvert, channel, onAddPeople, t],
  );

  return (
    <>
      <header className="bm-header">
        <h2 className="bm-header__title">
          {isDirect ? (
            name
          ) : (
            <>
              <ChannelMark isPrivate={isPrivate} label={t('privateChannel')} /> {name}
            </>
          )}
        </h2>
        {info && !(isDirect && !isGroup) && (
          <span className="ph-muted bm-header__count">
            {info.memberCount === 1 ? t('memberCountOne') : t('memberCount', { count: info.memberCount })}
          </span>
        )}
        {pinsAvailable && !tabRow && (
          <button
            ref={pinsButton}
            type="button"
            className="bm-header__button"
            aria-expanded={pinsOpen}
            onClick={() => {
              setPinsOpen((open) => !open);
              setThread(undefined);
            }}
          >
            <Icon name="pin" size={12} /> {t('pins')}
          </button>
        )}
        {isGroup ? (
          <MenuButton
            label={t('groupOptions')}
            buttonClassName="bm-header__button"
            button={<Icon name="more" size={14} />}
            placement="below"
            entries={groupMenu}
          />
        ) : (
          !isDirect && (
            <button
              type="button"
              className="bm-header__button"
              onClick={() => {
                onInfoOpenChange(true);
              }}
            >
              {t('channelInfo')}
            </button>
          )
        )}
      </header>
      {tabRow && (
        <ConversationTabs
          base={tabsBase}
          tabs={tabList}
          selected={activeTab}
          buttons={tabButtons}
          onSelect={(tab) => {
            setMainTab(tab);
          }}
        />
      )}
      <div className="bm-stage">
        {tabRow && away && (
          <div
            role="tabpanel"
            id={panelId(tabsBase, activeTab)}
            aria-labelledby={tabId(tabsBase, activeTab)}
            className="bm-tabview"
          >
            {changeError && (
              <TabError
                text={changeError}
                onClose={() => {
                  setChangeError('');
                  tabButtons.current.get(activeTab)?.focus();
                }}
              />
            )}
            <Suspense fallback={null}>
              {activeTab === 'pins' ? (
                <PinsPanel
                  variant="tab"
                  api={api}
                  orgId={orgId}
                  conversationId={channel.id}
                  nameOf={nameOf}
                  locale={locale}
                  onGoTo={goToPinned}
                  onUnpin={pinning ? pinning.toggle : undefined}
                  onClose={closePins}
                />
              ) : (
                <FilesLinksContent
                  tab={activeTab}
                  api={api}
                  orgId={orgId}
                  conversationId={channel.id}
                  ownAccountId={ownAccountId}
                  nameOf={nameOf}
                  isNameKnown={isNameKnown}
                  onNeedNames={needNames}
                  locale={locale}
                  participantIds={isDirect ? (participants ?? []) : undefined}
                  onGoTo={goToFromTab}
                />
              )}
            </Suspense>
          </div>
        )}
        {/* The messages stay in the page (not drawn, not reachable) while another tab shows, so the scroll position, the
          draft and the files being attached are still there when the person comes back. */}
        <div
          className="bm-view"
          data-away={away || undefined}
          inert={away || undefined}
          {...(tabRow
            ? {
                role: 'tabpanel',
                id: panelId(tabsBase, 'messages'),
                'aria-labelledby': tabId(tabsBase, 'messages'),
              }
            : {})}
        >
          {pinsAvailable && pinsOpen && !tabRow && (
            <Suspense fallback={null}>
              <PinsPanel
                api={api}
                orgId={orgId}
                conversationId={channel.id}
                nameOf={nameOf}
                locale={locale}
                onGoTo={goToPinned}
                onUnpin={pinning ? pinning.toggle : undefined}
                onClose={closePins}
              />
            </Suspense>
          )}
          {shownThread && (
            <Suspense fallback={null}>
              <ThreadPanel
                key={shownThread.rootId ?? shownThread.threadId}
                api={api}
                orgId={orgId}
                conversationId={channel.id}
                channelName={name}
                root={threadRoot}
                rootHidden={
                  config.planLimitsEnabled &&
                  (shownThread.rootHidden === true || knownRootHidden || rootNowHidden)
                }
                threadId={threadId}
                pending={pending}
                authorName={authorName}
                mentionName={mentionName}
                ownAccountId={ownAccountId}
                ownName={user.name}
                locale={locale}
                readOn={readOn && !away}
                canReply={
                  composerShown &&
                  !(
                    config.planLimitsEnabled &&
                    (shownThread.rootHidden === true || knownRootHidden || rootNowHidden)
                  )
                }
                initialPosition={initialThreadPosition}
                followOverride={threadId === undefined ? undefined : followChoices[threadId]}
                onFollowingChange={changeFollowing}
                editing={threadEditing}
                editingId={activeEditingId}
                reacting={threadReacting}
                pinning={threadPinning}
                saving={messageSaving}
                focusMessageId={shownThread.focusId}
                onClose={closeThread}
              />
            </Suspense>
          )}
          {query.isPending && (
            <Status>
              <Spinner />
              {t('loading')}
            </Status>
          )}
          {query.isError && !query.data && !lost && (
            <div className="bm-stack">
              <Alert>{t('generic')}</Alert>
              <Button
                onClick={() => {
                  void query.refetch();
                }}
              >
                {t('tryAgain')}
              </Button>
            </div>
          )}
          {query.data && (
            <>
              {readOn && baseline && baseline.unreadCount > 0 && (
                <UnreadBanner
                  count={baseline.unreadCount}
                  since={unreadSince}
                  onMarkRead={markReadFromBanner}
                  onGoToFirst={firstUnread ? goToFirstUnread : undefined}
                />
              )}
              {rows.length === 0 && (
                <p className="ph-muted bm-empty">{t(isDirect ? 'emptyDm' : 'emptyChannel')}</p>
              )}
              <AttachmentsContext.Provider value={attachmentsValue}>
                <PollsOnContext.Provider value={pollsValue !== null}>
                  <PollsContext.Provider value={pollsValue}>
                    <MessageList
                      channelName={name}
                      rows={rows}
                      hasEarlier={query.hasNextPage}
                      loadingEarlier={query.isFetchingNextPage}
                      historyNotice={atBoundary ? <HistoryBoundaryNotice days={visibleDays} /> : undefined}
                      onLoadEarlier={loadEarlier}
                      hasNewer={query.hasPreviousPage}
                      loadingNewer={query.isFetchingPreviousPage}
                      onLoadNewer={loadNewer}
                      authorName={authorName}
                      mentionName={mentionName}
                      ownAccountId={ownAccountId}
                      ownName={user.name}
                      locale={locale}
                      onRetry={retry}
                      onDiscard={discard}
                      onJoin={join}
                      editing={editing}
                      editingId={activeEditingId}
                      onReply={replyEnabled ? startReply : undefined}
                      reacting={reacting}
                      pinning={pinning}
                      saving={messageSaving}
                      threading={threading}
                      forwarding={forwarding}
                      onViewed={readOn && !away ? viewed : undefined}
                      newFromId={readOn && firstUnreadLoaded ? firstUnread?.id : undefined}
                      onMarkUnread={readOn ? markUnread : undefined}
                      seenLine={seenLine}
                      detached={detached}
                      onJumpToLatest={jumpToLatest}
                      onJumpUnloaded={
                        config.messageReplyEnabled ||
                        config.messagePinsEnabled ||
                        config.forwardingEnabled ||
                        tabRow ||
                        readOn
                          ? jumpUnloaded
                          : undefined
                      }
                      quotesJumpUnloaded={config.messageReplyEnabled}
                      ref={listRef}
                    />
                  </PollsContext.Provider>
                </PollsOnContext.Provider>
              </AttachmentsContext.Provider>
              {/* Always in the page, so a screen reader hears the text when it appears. */}
              <p className="bm-jump-notice" role="status">
                {jumpNotice && (
                  <>
                    {jumpNotice === 'gone' ? t('messageUnavailable') : t('generic')}{' '}
                    <button
                      type="button"
                      className="ph-link"
                      onClick={() => {
                        setJumpNotice(undefined);
                      }}
                    >
                      {t('close')}
                    </button>
                  </>
                )}
              </p>
              <NewMessageAnnouncer
                rows={rows}
                ownAccountId={ownAccountId}
                authorName={authorName}
                active={!detached}
              />
            </>
          )}
          {changeError && !away && (
            <div className="bm-stack">
              <Alert>{changeError}</Alert>
              <Button
                onClick={() => {
                  setChangeError('');
                }}
              >
                {t('close')}
              </Button>
            </div>
          )}
          {savingDialog}
          {deleting !== undefined && (
            <DeleteMessageDialog
              onConfirm={() => {
                void confirmDelete(deleting);
              }}
              onCancel={() => {
                setDeleting(undefined);
              }}
            />
          )}
          {forwardOf !== undefined && config.forwardingEnabled && (
            <Suspense fallback={null}>
              <ForwardDialog
                api={api}
                orgId={orgId}
                message={forwardOf}
                conversations={forwardTargets}
                ownAccountId={ownAccountId}
                sourceName={name}
                nameOf={nameOf}
                onClose={() => {
                  setForwardOf(undefined);
                }}
                onForwarded={(result) => {
                  setForwardOf(undefined);
                  onForwarded(result);
                }}
              />
            </Suspense>
          )}
          {archived ? (
            <p className="bm-archived">{t('archivedBanner')}</p>
          ) : previewing ? (
            <PreviewBar
              join={() => api.joinConversation(orgId, channel.id)}
              onJoined={() => {
                setJoinedFromBar(true);
                void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
                void queryClient.invalidateQueries({ queryKey: conversationKey(orgId, channel.id) });
              }}
            />
          ) : stateKnown ? (
            <>
              {config.typingEnabled && (
                <TypingIndicator
                  client={client}
                  orgId={orgId}
                  conversationId={channel.id}
                  ownAccountId={ownAccountId}
                  nameOf={authorName}
                />
              )}
              {offHoursBanner}
              <Composer
                schedule={composerSchedule}
                polls={composerPolls}
                attachments={composerAttachments}
                onTyping={notifyTyping}
                focusOnMount={joinedFromBar}
                channelName={name}
                {...(isDirect
                  ? { label: t('dmComposerLabel', { name }), placeholder: t('dmPlaceholder', { name }) }
                  : {})}
                onEditLast={editEnabled ? editNewest : undefined}
                reply={replyBar}
                onCancelReply={cancelReply}
                ref={composerRef}
                onSend={(text, blocks, files) => {
                  pending.send(
                    channel.id,
                    text,
                    blocks,
                    activeReply && {
                      messageId: activeReply.id,
                      deleted: false,
                      authorAccountId: activeReply.authorAccountId,
                      text: truncateQuote(textOrFiles(activeReply, activeReply.text, ta)),
                    },
                    files,
                  );
                  if (activeReply) onReplyTargetChange(channel.id, undefined);
                  // The new message goes after the newest ones: a window in the history makes way for them.
                  // A jump still on its way is abandoned: its window must not replace the newest messages after the send.
                  if (detached) {
                    listRef.current?.followLatest();
                    jumpToLatest();
                  } else {
                    cancelJump();
                  }
                }}
              />
            </>
          ) : null}
        </div>
      </div>
      {groupDialog === 'convert' && (
        <Suspense fallback={null}>
          <ConvertToChannelDialog
            api={api}
            orgId={orgId}
            conversationId={channel.id}
            existingNames={otherNames}
            onClose={() => {
              setGroupDialog(undefined);
            }}
            onConverted={() => {
              // The live event says the same, but it is a hint: the list and the details are read again.
              void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
              void queryClient.invalidateQueries({ queryKey: conversationKey(orgId, channel.id) });
              setGroupDialog(undefined);
            }}
            onGone={() => {
              onGone(channel.id);
            }}
          />
        </Suspense>
      )}
      {groupDialog === 'leave' && (
        <Suspense fallback={null}>
          <LeaveGroupDialog
            api={api}
            orgId={orgId}
            conversationId={channel.id}
            onClose={() => {
              setGroupDialog(undefined);
            }}
            onLeaving={() => {
              onLeaving(channel.id, true);
            }}
            onLeaveFailed={() => {
              onLeaving(channel.id, false);
            }}
            onLeft={() => {
              onGone(channel.id);
            }}
          />
        </Suspense>
      )}
      {infoOpen && !isDirect && (
        <Suspense fallback={null}>
          <ChannelInfoDialog
            api={api}
            orgId={orgId}
            channel={channel}
            ownAccountId={ownAccountId}
            memberName={authorName}
            existingNames={otherNames}
            onClose={() => {
              onInfoOpenChange(false);
            }}
            onLeaving={() => {
              onLeaving(channel.id, true);
            }}
            onLeaveFailed={() => {
              onLeaving(channel.id, false);
            }}
            onLeft={() => {
              onGone(channel.id);
            }}
            onGone={() => {
              onGone(channel.id);
            }}
          />
        </Suspense>
      )}
    </>
  );
}
