import { createContext, useContext } from 'react';
import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { Block } from './rich-text/blocks';
import { createScheduledApi } from './scheduled/scheduled-api';
import type { ScheduledApi } from './scheduled/types';
import { createSidebarApi } from './sidebar/sidebar-api';
import type { SidebarApi, SidebarPrefs } from './sidebar/types';
import { createFilesApi } from './attachments/files-api';
import type { Attachment, FilesApi } from './attachments/types';
import { createPollsApi } from './polls/polls-api';
import type { PollsApi } from './polls/types';
import { createSavedApi } from './saved/saved-api';
import type { SavedApi, SavedState } from './saved/types';
import { createConversationTabsApi } from './files-links/files-links-api';
import type { ConversationTabsApi } from './files-links/types';
import { createPlanLimitsApi } from './plan-limits/plan-limits-api';
import type { HistoryBoundary, PlanLimits } from './plan-limits/types';
import type { DeltaPage, SnapshotPage } from './sync/types';

/** The kinds of conversation (docs/contracts/phase-2.md, flow 1); the sidebar lists channels only so far. */
export type ConversationKind = 'public_channel' | 'private_channel' | 'dm' | 'group_dm' | 'thread';
/**
 * The person's read position in a conversation (docs/contracts/phase-2.md, flow 3). `unreadCount` counts messages after
 * the position that are not deleted and not the person's own, up to 100. Missing on a conversation when the server has
 * read state off: nothing about unread is then shown.
 */
export type ReadState = { lastReadSeq: number; version: number; unreadCount: number };
/** The list's `filter` values (step 17); `unread` needs the cell's read state. */
export type ConversationFilter = 'unread' | 'starred' | 'muted' | 'groups' | 'people';
/** The newest live message of a conversation as the list shows it: at most 120 characters of plain text. */
export type ConversationPreview = { messageId: string; authorAccountId: string; text: string };
/** `kind` is missing only in data made before private channels: such a channel is public. */
export type Channel = {
  id: string;
  name: string;
  createdAt: string;
  kind?: ConversationKind;
  description?: string | null;
  readState?: ReadState | undefined;
  /** DMs and group DMs: the other open members (at most 8), by account id; missing on channels. */
  participantAccountIds?: string[] | undefined;
  /** The newest send's time (ISO) and the newest live message's preview (list, with sidebar prefs on); missing when none. */
  lastMessageAt?: string | undefined;
  preview?: ConversationPreview | undefined;
  /** Sync (step 15): the conversation's change and newest message numbers, as of the last sync. */
  changeSeq?: number | undefined;
  lastMessageSeq?: number | undefined;
  /** Sidebar prefs (step 17): the person's own, as the list or sync carried them; missing with the feature off. */
  prefs?: SidebarPrefs | undefined;
  /**
   * The newest message number this client knew when the conversation was hidden (until a message with a higher number
   * arrives, it stays out). Set by the client only, never sent by the server.
   */
  hiddenAtSeq?: number | undefined;
  /** When (ms) the newest live message of this session was posted; orders "recent activity" until the list is read again. Client only. */
  lastActivityAt?: number | undefined;
  /** Plan limits (step 20): where the visible history starts, as the last sync carried it; missing when nothing is hidden. */
  historyBoundary?: HistoryBoundary | undefined;
  /**
   * Plan limits (step 20): the list said `lastMessageAt: null`, the conversation has messages but none is visible. A
   * conversation without any send has no `lastMessageAt` at all.
   */
  noVisibleMessages?: boolean | undefined;
};
/** One conversation as its reader sees it. `role` is the reader's own (null without a membership). */
export type ConversationDetail = {
  id: string;
  kind: ConversationKind;
  name: string | null;
  description: string | null;
  createdAt: string;
  archivedAt: string | null;
  memberCount: number;
  /** Only a private channel has an owner. */
  ownerAccountId: string | null;
  role: 'owner' | 'member' | null;
  /** DMs and group DMs: the other open members (at most 8), by account id. */
  participantAccountIds?: string[] | undefined;
};
export type ConversationMember = { accountId: string; role: 'owner' | 'member'; joinedAt: string };
export type ConversationMemberPage = { members: ConversationMember[]; next: string | null };
export type NewChannel = {
  name: string;
  private?: boolean;
  description?: string;
  /** At most 50 other active members of the organization. */
  memberAccountIds?: readonly string[];
};

/** The most people one request may add to a channel (also when it is created). */
export const MAX_ADDED_MEMBERS = 50;
/** The most other people a DM or group DM has (a group has 9 people with the person themself). */
export const MAX_DM_PEOPLE = 8;

/** The answer to opening a DM: the conversation, and whether this call created it (201) or it existed (200). */
export type OpenedDm = { conversation: Channel; created: boolean };
/** One page of public channels to browse (not only the ones the person is in). */
export type ChannelPage = { channels: Channel[]; next: string | null };
/** One page of the person's own conversations (their open memberships). */
export type ConversationPage = {
  conversations: Channel[];
  next: string | null;
  /** The cell epoch of the page's read positions (sent with every read state change), when the server has read state on. */
  epoch?: string | undefined;
};

/** What a read state change answers: the position now, its version and the cell epoch. */
export type ReadStateAnswer = { lastReadSeq: number; version: number; epoch: string };
/** Who has seen a message: a count in channels, the people (at most 8, by account id) in DMs and group DMs. */
export type SeenInfo = { count?: number; accounts?: string[] };
/**
 * What a reply shows of the message it quotes (docs/contracts/phase-2.md, flow 2): a live original has its author and
 * its text (at most 200 characters); a deleted one only `deleted: true`, with no author and no text.
 */
export type MessageQuote = {
  messageId: string;
  deleted: boolean;
  authorAccountId?: string | null | undefined;
  text?: string | null | undefined;
};
/** Where a forwarded message was first posted: a public channel by its name, anything else only by its kind. */
export type ForwardSource = {
  kind: 'public_channel' | 'private_channel' | 'dm';
  name?: string | null | undefined;
};

/**
 * What a forwarded copy shows of its original (docs/contracts/phase-2.md, "Forward"): the original's current content, read
 * for this reader. The link (`originalMessageId` and the fields next to it) is present only when the reader can read
 * the original now; a deleted original has no content and no link. Unchecked server data: `blocks` is read with
 * `parseBlocks`.
 */
export type Forward = {
  originalMessageId?: string | null | undefined;
  originalConversationId?: string | null | undefined;
  /** A reply in a thread: the thread, and its root (the way a thread is reached). */
  threadId?: string | null | undefined;
  rootMessageId?: string | null | undefined;
  source: ForwardSource;
  authorAccountId?: string | null | undefined;
  blocks?: unknown;
  text?: string | null | undefined;
  deleted: boolean;
  /**
   * Plan limits (step 20): the original is hidden by the organization's visible history. The copy then has no content,
   * no attachments and no link, and shows a placeholder.
   */
  hidden?: boolean | undefined;
  createdAt?: string | null | undefined;
  /** Live events only: the original's files; the cache moves them to the copy's `attachments`. */
  attachments?: Attachment[] | null | undefined;
};

export type Message = {
  id: string;
  /** The channel's sequence number: messages are ordered and paged by it, never by id or time. */
  seq: number;
  clientMessageId: string;
  authorAccountId: string;
  /** Plain text. The server also derives `blocks`; Phase 1 has one paragraph, so the text is all that is read. */
  text: string;
  /** The rich text blocks (docs/contracts/phase-2.md). Unchecked server data: read it with `parseBlocks`. */
  blocks?: unknown;
  createdAt: string;
  /**
   * The number of the message's latest change (an edit or the delete); a change is applied only if its number is
   * higher than this one. The server always sends it; it is missing only in older fixtures, and counts as 0.
   */
  versionSeq?: number | undefined;
  /** When the message was last edited (ISO 8601); null or missing: never. */
  editedAt?: string | null | undefined;
  /**
   * Set on a tombstone (ADR 0011): a deleted message keeps only its place. `clientMessageId`, `authorAccountId` and
   * `text` are then empty strings, and `blocks` is missing.
   */
  deletedAt?: string | null | undefined;
  /** The quote of a reply; missing on a message that is not a reply (and on a tombstone). */
  replyTo?: MessageQuote | null | undefined;
  /** Reactions in the order of their first one; missing when the server has reactions off, and on a tombstone. */
  reactions?: ReactionSummary[] | undefined;
  /**
   * Who pinned the message and when; null when it is not pinned; missing when the server has pins off (and on a
   * tombstone). Members see it (docs/contracts/phase-2.md, "Pins and saved messages").
   */
  pinned?: MessagePin | null | undefined;
  /** The reader's own saved state (with its pending reminder); missing when not saved, on a tombstone and with the server's flag off. */
  saved?: SavedState | undefined;
  /**
   * `text`, or `thread_broadcast` for a reference row ("also send to channel"); missing when the server has threads off
   * (and on a tombstone). Its presence is how the client knows threads are on.
   */
  kind?: string | undefined;
  /** A root message's thread (also on its tombstone: deleting a root keeps its thread); missing before the first reply. */
  thread?: ThreadSummary | null | undefined;
  /** Set on a reference row: the reply it shows and that reply's thread. */
  broadcastOf?: BroadcastOf | null | undefined;
  /**
   * Set on a forwarded copy (Phase 2 step 16): the original's content as this reader may see it. The copy's own `text`
   * and `blocks` are then the note (`blocks` is empty; the note's blocks are `noteBlocks`).
   */
  forward?: Forward | null | undefined;
  /** The note of a forwarded copy; missing without one. */
  noteBlocks?: unknown;
  /**
   * The files of the message in attach order (Phase 2 step 22); missing when the server has attachments off and on a
   * tombstone. A forwarded copy carries its original's files (none when the original is deleted or hidden).
   */
  attachments?: Attachment[] | null | undefined;
};

/** A root message's thread: its id (a conversation id), the number of replies posted and the latest reply's time. */
export type ThreadSummary = {
  threadId: string;
  replyCount: number;
  lastReplyAt: string | null;
  /** Whether the reader follows the thread (their own state); missing when the server does not say. */
  following?: boolean | undefined;
};

/** What a reference row shows: the reply and the thread it is in. */
export type BroadcastOf = {
  messageId: string;
  threadId: string;
  /** The thread's root message; missing on a server that does not send it. */
  rootMessageId?: string | null | undefined;
};

/** One thread the person follows (`GET .../threads`): where its root is, how it stands and the person's read state in it. */
export type FollowedThread = {
  threadId: string;
  conversationId: string;
  rootMessageId: string;
  replyCount: number;
  lastReplyAt: string;
  /** The person's position in the thread; `unreadCount` stops at 100. */
  readState: ReadState;
  /** Plan limits (step 20): the plan hides the root message; the list shows a placeholder for it. */
  rootHidden?: boolean | undefined;
};

/** One page of followed threads, newest reply first; `next` is an opaque cursor. */
export type FollowedThreadPage = { threads: FollowedThread[]; next: string | null };

/** The answer to a reply: the reply, and the thread it is in (created by the first reply). */
export type SentReply = {
  message: Message;
  threadId: string;
  /** A new reply (201); false for a repeat of one already stored (200), which changes nothing. */
  created: boolean;
};

/** The pin of a message: the pinner's account id (not a name) and the time (ISO 8601). */
export type MessagePin = { by: string; at: string };

/** One page of a conversation's pinned messages, newest pin first; `next` is an opaque cursor. */
export type PinPage = { messages: Message[]; next: string | null };

/** One emoji's reactions on a message (docs/contracts/phase-2.md, "Reactions"). */
export type ReactionSummary = {
  emoji: string;
  count: number;
  /** Whether the signed-in person reacted with it. */
  reactedByMe: boolean;
  /** The three earliest reactors. */
  sample: string[];
};

/** A message as the server sends it: a tombstone has null instead of its content. */
export type WireMessage = Omit<Message, 'clientMessageId' | 'authorAccountId' | 'text'> & {
  clientMessageId: string | null;
  authorAccountId: string | null;
  text: string | null;
};

/** A conversation of the list as the server sends it: a DM has no name. */
type WireChannel = Omit<Channel, 'name' | 'lastMessageAt'> & {
  name: string | null;
  /** `null` (step 20): every message of the conversation is hidden by the plan. */
  lastMessageAt?: string | null | undefined;
};

/** Reads a conversation of the wire into ours: no name is the empty string (a DM is titled by its people). */
function readChannel(raw: WireChannel): Channel {
  const { lastMessageAt, ...rest } = raw;
  return {
    ...rest,
    name: raw.name ?? '',
    ...(typeof lastMessageAt === 'string' ? { lastMessageAt } : {}),
    ...(lastMessageAt === null ? { noVisibleMessages: true } : {}),
  };
}

/** A deleted original keeps no author and no text, whatever else the quote carries. */
export function readQuote(quote: MessageQuote): MessageQuote {
  if (quote.deleted) return { messageId: quote.messageId, deleted: true };
  return {
    messageId: quote.messageId,
    deleted: false,
    authorAccountId: quote.authorAccountId ?? '',
    text: quote.text ?? '',
  };
}

/** Reads a message of the wire into ours: a tombstone loses everything but its place, whatever else it carries. */
export function readMessage(raw: WireMessage): Message {
  if (!raw.deletedAt) return (raw.replyTo ? { ...raw, replyTo: readQuote(raw.replyTo) } : raw) as Message;
  return {
    id: raw.id,
    seq: raw.seq,
    versionSeq: raw.versionSeq,
    createdAt: raw.createdAt,
    deletedAt: raw.deletedAt,
    clientMessageId: '',
    authorAccountId: '',
    text: '',
    // Deleting a root keeps its thread: the tombstone still opens it.
    ...(raw.thread ? { thread: raw.thread } : {}),
  };
}
/** What a page of messages says about the plan's boundary (step 20); nothing without a limit. */
function boundaryOf(raw: {
  historyBoundary?: HistoryBoundary | undefined;
  historyBoundaryReached?: boolean | undefined;
}): Pick<MessagePage, 'historyBoundary' | 'historyBoundaryReached'> {
  return {
    ...(raw.historyBoundary ? { historyBoundary: raw.historyBoundary } : {}),
    ...(raw.historyBoundaryReached === true ? { historyBoundaryReached: true } : {}),
  };
}

/**
 * Where a page starts: the newest messages (none), earlier than a seq, later than a seq, or around a message (a jump
 * to it, docs/contracts/phase-2.md, "Jump to a message"). `epoch` is the cell epoch a seq cursor belongs to: the pages
 * of a jump carry the one of its answer, so the server can tell a cursor of another epoch (`409 resync_required`).
 */
export type MessageCursor =
  | { before: number; epoch?: string }
  | { after: number; epoch?: string }
  | { around: string; limit?: number }
  | undefined;
export type MessagePage = {
  messages: Message[];
  next: number | null;
  /** The cell epoch of the page's seqs (the cursors that follow carry it). */
  epoch?: string;
  /** The page reaches the conversation's newest message (a read `after`, or around, with nothing newer). */
  newest?: boolean;
  /** Plan limits (step 20): where the visible history starts, when the organization limits it. */
  historyBoundary?: HistoryBoundary;
  /** Plan limits (step 20): this page ends at the boundary while older messages are hidden (`next` is then null). */
  historyBoundaryReached?: boolean;
};
export type Member = { accountId: string; displayName: string; email: string | null };
export type MemberPage = { members: Member[]; next: string | null };

/** Page size asked for; the server allows 1 to 100. */
export const PAGE_SIZE = 50;
/** Page size of the sync endpoints; the server allows 1 to 500. */
export const SYNC_PAGE_SIZE = 500;

/** A cell's conversation, channel and message endpoints (docs/contracts/phase-2.md, "HTTP APIs", Messaging). */
export interface MessagingApi {
  /** Sidebar sections and prefs (Phase 2 step 17); present on the real client, used only with the feature on. */
  sidebar?: SidebarApi;
  /** Saved messages and reminders (Phase 2 step 18). */
  saved?: SavedApi;
  /** Scheduled messages and the off-hours read (Phase 2 step 18); present on the real client, used only with the feature on. */
  scheduled?: ScheduledApi;
  /** Polls (Phase 2 step 19); present on the real client, used only with the feature on. */
  polls?: PollsApi;
  /** The file calls (Phase 2 step 22); absent in a client without them. */
  files?: FilesApi;
  /** The organization's plan limits (Phase 2 step 20); present on the real client, used only with the feature on. */
  /** The Files and Links tabs of a conversation (Phase 2 step 25). */
  tabs?: ConversationTabsApi;
  planLimits?: { get: (orgId: string, signal?: AbortSignal) => Promise<PlanLimits> };
  /** The person's own conversations: what the sidebar lists. Private conversations appear only to their members. */
  listConversations: (
    orgId: string,
    after: string | undefined,
    signal?: AbortSignal,
    /**
     * `archived`: only the person's archived conversations instead, which the plain list leaves out. `filter`, `kind`
     * and `q` (a participant's name, 1 to 100 characters) are step 17's: the cell ignores them with sidebar prefs off.
     */
    options?: {
      archived?: boolean;
      filter?: ConversationFilter;
      kind?: ConversationKind | 'direct';
      q?: string;
    },
  ) => Promise<ConversationPage>;
  /**
   * Sets the person's read position (`PUT .../conversations/{id}/read-state`). `auto` only moves forward and only with
   * the current `version` (`409 messaging.read_state_stale` carries the current state in the error's extensions);
   * `explicit` sets the value (also backwards) and bumps the version.
   */
  putReadState: (
    orgId: string,
    conversationId: string,
    change: { mode: 'auto' | 'explicit'; epoch: string; lastReadSeq: number; version?: number },
  ) => Promise<ReadStateAnswer>;
  /** Marks every conversation read, explicitly (`POST .../read-states/mark-all-read`); rate limited. */
  markAllRead: (orgId: string) => Promise<void>;
  /** Who has seen one of the person's own messages (`GET .../messages/{id}/seen`); only the author may ask. */
  getSeen: (orgId: string, messageId: string, signal?: AbortSignal) => Promise<SeenInfo>;
  /** Public channels of the organization, joined or not: the browse list. */
  browseChannels: (orgId: string, after: string | undefined, signal?: AbortSignal) => Promise<ChannelPage>;
  createChannel: (orgId: string, channel: NewChannel) => Promise<Channel>;
  /** One conversation the person may read; anything else answers `404 messaging.conversation_not_found`. */
  getConversation: (
    orgId: string,
    conversationId: string,
    signal?: AbortSignal,
  ) => Promise<ConversationDetail>;
  /** Renames or describes a channel (its owner, or `channels.manage-public`); an empty description removes it. */
  updateConversation: (
    orgId: string,
    conversationId: string,
    change: { name?: string; description?: string },
  ) => Promise<ConversationDetail>;
  /**
   * Opens the DM or group DM with these 1 to 8 other people, creating it the first time (`POST .../dms`). A group
   * DM is identified by its set of people: the same set answers the existing one.
   */
  openDm: (orgId: string, accountIds: readonly string[]) => Promise<OpenedDm>;
  /** Turns a group DM into a private channel in place (`POST .../convert-to-private-channel`); the person becomes its owner. */
  convertToPrivateChannel: (orgId: string, conversationId: string, name: string) => Promise<void>;
  archiveConversation: (orgId: string, conversationId: string) => Promise<void>;
  unarchiveConversation: (orgId: string, conversationId: string) => Promise<void>;
  /** One page of a conversation's members, by account id. */
  listConversationMembers: (
    orgId: string,
    conversationId: string,
    after: string | undefined,
    signal?: AbortSignal,
  ) => Promise<ConversationMemberPage>;
  /** Adds 1 to 50 active members of the organization to a private channel; people already in it are skipped. */
  addConversationMembers: (
    orgId: string,
    conversationId: string,
    accountIds: readonly string[],
  ) => Promise<void>;
  /** Hands a private channel to one of its members (its owner only). */
  transferOwnership: (orgId: string, conversationId: string, accountId: string) => Promise<void>;
  /** The person's own permission keys in the organization (`GET /me/permissions`): what to offer, never a grant. */
  listMyPermissions: (orgId: string, signal?: AbortSignal) => Promise<string[]>;
  /** Joins a public channel; joining one the person is in succeeds. */
  joinConversation: (orgId: string, conversationId: string) => Promise<void>;
  /** Leaves a conversation (not a DM); leaving one the person is not in succeeds. */
  leaveConversation: (orgId: string, conversationId: string) => Promise<void>;
  /**
   * Always newest first: `before` pages back (the `next` of the previous page), `after` pages forward, and `around`
   * answers a message with the messages around it, `next` being the cursor of the older side (an anchor that cannot be
   * read answers `404 messaging.message_not_found`).
   */
  listMessages: (
    orgId: string,
    conversationId: string,
    cursor: MessageCursor,
    signal?: AbortSignal,
  ) => Promise<MessagePage>;
  /**
   * The messages whose latest change is newer than `changedAfter`: new, edited and deleted ones (tombstones), in the
   * order of those changes. `next` is the following `changedAfter`, null on the last page. The epoch is required; a
   * different one answers `409 messaging.resync_required`.
   */
  listChanged: (
    orgId: string,
    conversationId: string,
    changedAfter: number,
    epoch: string,
    signal?: AbortSignal,
  ) => Promise<{ messages: Message[]; next: number | null; epoch: string }>;
  /** One page of the sync delta (`GET .../sync`); `since` is the stored cursor or the previous page's `next`. */
  syncDelta: (orgId: string, since: string | undefined, signal?: AbortSignal) => Promise<DeltaPage>;
  /** One page of the full state (`GET .../sync/snapshot`); `after` is the previous page's `next`. */
  syncSnapshot: (orgId: string, after: string | undefined, signal?: AbortSignal) => Promise<SnapshotPage>;
  /** Idempotent by `clientMessageId`: a repeat answers with the stored message. */
  sendMessage: (
    orgId: string,
    conversationId: string,
    input: {
      clientMessageId: string;
      text: string;
      blocks?: Block[];
      replyToMessageId?: string;
      /** Ids of ready files of the sender in this conversation, at most 10. */
      attachments?: string[];
    },
  ) => Promise<Message>;
  /**
   * Replies in a thread (`POST .../conversations/{id}/messages/{rootId}/replies`); the first reply creates the thread.
   * Idempotent by `clientMessageId`: a repeat answers with the stored reply. `alsoSendToChannel` also posts a reference row
   * in the conversation (ignored on a repeat).
   */
  reply: (
    orgId: string,
    conversationId: string,
    rootId: string,
    input: {
      clientMessageId: string;
      text: string;
      blocks?: Block[];
      alsoSendToChannel?: boolean;
      attachments?: string[];
    },
  ) => Promise<SentReply>;
  /** The threads the person follows, newest reply first (`GET .../threads`); `unread`: only those with unread replies. */
  listFollowedThreads: (
    orgId: string,
    options: { after?: string | undefined; unread?: boolean; limit?: number },
    signal?: AbortSignal,
  ) => Promise<FollowedThreadPage>;
  /** Follows a thread (`PUT /threads/{threadId}/follow`); repeating it changes nothing. */
  followThread: (orgId: string, threadId: string) => Promise<void>;
  /** Stops following a thread (`DELETE /threads/{threadId}/follow`); repeating it changes nothing. */
  unfollowThread: (orgId: string, threadId: string) => Promise<void>;
  /**
   * Replaces the content of the person's own message (`PATCH /messages/{id}`); answers the changed message. The
   * answer's `versionSeq` is the number the live event of the same edit carries.
   */
  editMessage: (orgId: string, messageId: string, blocks: Block[]) => Promise<Message>;
  /** Deletes a message for everyone (`DELETE /messages/{id}`): the author's own, or any with moderator permission. */
  deleteMessage: (orgId: string, messageId: string) => Promise<void>;
  /** Reacts with an emoji (`PUT /messages/{id}/reactions/{emoji}`); repeating it changes nothing. */
  addReaction: (orgId: string, messageId: string, emoji: string) => Promise<void>;
  /** Takes the person's own reaction back (`DELETE`); a reaction that is not there changes nothing. */
  removeReaction: (orgId: string, messageId: string, emoji: string) => Promise<void>;
  /** Pins a message (`PUT /messages/{id}/pin`); needs `messages.pin`, and repeating it changes nothing. */
  pinMessage: (orgId: string, messageId: string) => Promise<void>;
  /** Takes the pin away (`DELETE /messages/{id}/pin`); a message that is not pinned changes nothing. */
  unpinMessage: (orgId: string, messageId: string) => Promise<void>;
  /** One page of the conversation's pinned messages, newest pin first (`GET /conversations/{id}/pins`). */
  listPins: (
    orgId: string,
    conversationId: string,
    after: string | undefined,
    signal?: AbortSignal,
  ) => Promise<PinPage>;
  /** One page of members, to put names to authors. */
  listMembers: (orgId: string, after: string | undefined, signal?: AbortSignal) => Promise<MemberPage>;
  /**
   * Forwards a message to 1 to 10 targets, all or nothing (`POST /messages/{id}/forward`). Idempotent by
   * `clientRequestId`: a repeat answers with the copies of the first call (200 instead of 201).
   */
  forwardMessage: (orgId: string, messageId: string, request: ForwardRequest) => Promise<ForwardAnswer>;
}

/** A target of a forward: a conversation the person can post to, or people to open a DM with. */
export type ForwardTarget = { conversationId: string } | { accountIds: readonly string[] };
export type ForwardRequest = {
  targets: readonly ForwardTarget[];
  note?: Block[];
  /** One per submit of the dialog, kept for a retry of the same submit. */
  clientRequestId: string;
};
/** One copy per distinct target, in the order the targets were named. */
export type ForwardAnswer = {
  copies: { conversationId: string; messageId: string; seq: number; epoch: string }[];
  /** The first call (201); false for a repeat that found the copies of the first (200). */
  created: boolean;
};
/** The most targets one forward may have, and the longest note (derived text, in UTF-16 characters). */
export const MAX_FORWARD_TARGETS = 10;
export const MAX_NOTE_LENGTH = 1000;

/** The cell's address is not one a token may be sent to. */
export class CellAddressError extends Error {
  constructor() {
    super('The cell address is not allowed.');
    this.name = 'CellAddressError';
  }
}

const LOOPBACK_HOSTS = new Set(['localhost', '127.0.0.1', '[::1]']);

/**
 * Whether a build may send cell tokens over http to a loopback host: the development server, and the desktop local
 * check (Vite mode desktop-local, a bundled build against the AppHost on the same machine). Never any other build.
 */
export function allowsLoopbackHttpCells(env: { DEV: boolean; MODE: string }): boolean {
  return env.DEV || env.MODE === 'desktop-local';
}

export const LOOPBACK_HTTP_CELLS = allowsLoopbackHttpCells(import.meta.env);

/**
 * The origin of a cell address the control plane sent, or undefined if a token must not go there: https only, and
 * http only for a loopback host in a build that allows it. Only the origin is used, never a path or query.
 */
export function cellOrigin(cellUrl: string, allowLoopbackHttp: boolean): string | undefined {
  let url: URL;
  try {
    url = new URL(cellUrl);
  } catch {
    return undefined;
  }
  if (url.username || url.password) return undefined;
  if (url.protocol === 'https:') return url.origin;
  if (url.protocol === 'http:' && allowLoopbackHttp && LOOPBACK_HOSTS.has(url.hostname)) return url.origin;
  return undefined;
}

export function createMessagingApi(
  cellUrl: string,
  cellToken: AccessTokenSource,
  { allowLoopbackHttp = LOOPBACK_HTTP_CELLS }: { allowLoopbackHttp?: boolean } = {},
): MessagingApi {
  const origin = cellOrigin(cellUrl, allowLoopbackHttp);
  // Every request asks for its token first, so a refused address never receives one.
  const getAccessToken: AccessTokenSource = origin ? cellToken : () => Promise.reject(new CellAddressError());
  const org = (orgId: string) => `${origin ?? 'about:blank'}/api/v1/orgs/${encodeURIComponent(orgId)}`;
  const conversation = (orgId: string, conversationId: string) =>
    `${org(orgId)}/conversations/${encodeURIComponent(conversationId)}`;
  const message = (orgId: string, messageId: string) =>
    `${org(orgId)}/messages/${encodeURIComponent(messageId)}`;
  return {
    sidebar: createSidebarApi(org, getAccessToken),
    saved: createSavedApi(org, getAccessToken, readMessage),
    scheduled: createScheduledApi(org, getAccessToken),
    polls: createPollsApi(org, getAccessToken, readMessage),
    files: createFilesApi(org, getAccessToken, allowLoopbackHttp),
    tabs: createConversationTabsApi(conversation, getAccessToken),
    planLimits: createPlanLimitsApi(org, getAccessToken),
    listConversations: async (orgId, after, signal, options) => {
      const query = new URLSearchParams({ limit: String(PAGE_SIZE) });
      if (options?.archived) query.set('archived', 'true');
      if (options?.filter) query.set('filter', options.filter);
      if (options?.kind) query.set('kind', options.kind);
      if (options?.q) query.set('q', options.q);
      if (after) query.set('after', after);
      const page = await requestJson<{ items: WireChannel[]; next: string | null; epoch?: string }>(
        `${org(orgId)}/conversations?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return {
        conversations: page.items.map(readChannel),
        next: page.next,
        ...(page.epoch === undefined ? {} : { epoch: page.epoch }),
      };
    },
    putReadState: (orgId, conversationId, change) =>
      requestJson(`${conversation(orgId, conversationId)}/read-state`, getAccessToken, {
        method: 'PUT',
        body: change,
      }),
    markAllRead: (orgId) =>
      requestJson(`${org(orgId)}/read-states/mark-all-read`, getAccessToken, { method: 'POST' }),
    getSeen: (orgId, messageId, signal) =>
      requestJson(`${message(orgId, messageId)}/seen`, getAccessToken, { signal }),
    browseChannels: (orgId, after, signal) => {
      const query = new URLSearchParams({ limit: String(PAGE_SIZE) });
      if (after) query.set('after', after);
      return requestJson(`${org(orgId)}/channels?${query.toString()}`, getAccessToken, { signal });
    },
    createChannel: (orgId, channel) =>
      requestJson(`${org(orgId)}/channels`, getAccessToken, { method: 'POST', body: channel }),
    getConversation: (orgId, conversationId, signal) =>
      requestJson(conversation(orgId, conversationId), getAccessToken, { signal }),
    updateConversation: (orgId, conversationId, change) =>
      requestJson(conversation(orgId, conversationId), getAccessToken, { method: 'PATCH', body: change }),
    openDm: async (orgId, accountIds) => {
      let created = false;
      const raw = await requestJson<WireChannel>(`${org(orgId)}/dms`, getAccessToken, {
        method: 'POST',
        body: { accountIds },
        onStatus: (status) => {
          created = status === 201;
        },
      });
      return { conversation: readChannel(raw), created };
    },
    convertToPrivateChannel: (orgId, conversationId, name) =>
      requestJson(`${conversation(orgId, conversationId)}/convert-to-private-channel`, getAccessToken, {
        method: 'POST',
        body: { name },
      }),
    archiveConversation: (orgId, conversationId) =>
      requestJson(`${conversation(orgId, conversationId)}/archive`, getAccessToken, { method: 'POST' }),
    unarchiveConversation: (orgId, conversationId) =>
      requestJson(`${conversation(orgId, conversationId)}/unarchive`, getAccessToken, { method: 'POST' }),
    listConversationMembers: async (orgId, conversationId, after, signal) => {
      const query = new URLSearchParams({ limit: String(PAGE_SIZE) });
      if (after) query.set('after', after);
      const page = await requestJson<{ items: ConversationMember[]; next: string | null }>(
        `${conversation(orgId, conversationId)}/members?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return { members: page.items, next: page.next };
    },
    addConversationMembers: (orgId, conversationId, accountIds) =>
      requestJson(`${conversation(orgId, conversationId)}/members`, getAccessToken, {
        method: 'POST',
        body: { accountIds },
      }),
    transferOwnership: (orgId, conversationId, accountId) =>
      requestJson(`${conversation(orgId, conversationId)}/owner`, getAccessToken, {
        method: 'PUT',
        body: { accountId },
      }),
    listMyPermissions: async (orgId, signal) =>
      (
        await requestJson<{ permissions: string[] }>(`${org(orgId)}/me/permissions`, getAccessToken, {
          signal,
        })
      ).permissions,
    joinConversation: (orgId, conversationId) =>
      requestJson(`${conversation(orgId, conversationId)}/join`, getAccessToken, { method: 'POST' }),
    leaveConversation: (orgId, conversationId) =>
      requestJson(`${conversation(orgId, conversationId)}/leave`, getAccessToken, { method: 'POST' }),
    listMessages: async (orgId, conversationId, cursor, signal) => {
      const query = new URLSearchParams({ limit: String(PAGE_SIZE) });
      const url = () => `${conversation(orgId, conversationId)}/messages?${query.toString()}`;
      if (cursor && 'around' in cursor) {
        // It takes no cursor, so no epoch; the answer's epoch goes with the cursors that continue from it.
        query.set('around', cursor.around);
        // A preview of one message asks for that message alone.
        if (cursor.limit !== undefined) query.set('limit', String(cursor.limit));
        const raw = await requestJson<{
          items: WireMessage[];
          before: number | null;
          after: number | null;
          epoch: string;
          historyBoundary?: HistoryBoundary;
          historyBoundaryReached?: boolean;
        }>(url(), getAccessToken, { signal });
        return {
          messages: raw.items.map(readMessage),
          next: raw.before,
          epoch: raw.epoch,
          newest: raw.after === null,
          ...boundaryOf(raw),
        };
      }

      if (cursor && 'before' in cursor) query.set('before', String(cursor.before));
      if (cursor && 'after' in cursor) query.set('after', String(cursor.after));
      if (cursor?.epoch !== undefined) query.set('epoch', cursor.epoch);
      const raw = await requestJson<{
        items: WireMessage[];
        next: number | null;
        epoch?: string;
        historyBoundary?: HistoryBoundary;
        historyBoundaryReached?: boolean;
      }>(url(), getAccessToken, { signal });
      // The answer's epoch is the one of its seqs: the cursors that continue from the page carry it, so a restore
      // between two reads is noticed by the server (`409 messaging.resync_required`).
      const answered = raw.epoch ?? cursor?.epoch;
      const epoch = answered === undefined ? {} : { epoch: answered };
      const page: MessagePage = {
        messages: raw.items.map(readMessage),
        next: raw.next,
        ...epoch,
        ...boundaryOf(raw),
      };
      if (!(cursor && 'after' in cursor)) return page;
      // `after` answers oldest first and its `next` points forward. Pages are kept newest first and a refetch rebuilds
      // the pages below the first one with `before={next}`, so `next` is made the cursor of the page below this one:
      // its oldest seq. An empty page has nothing newer, and nothing below it either. Without a `next` of its own the
      // page reaches the conversation's newest message.
      const newestFirst = page.messages.toReversed();
      return {
        messages: newestFirst,
        next: newestFirst.at(-1)?.seq ?? null,
        newest: raw.next === null,
        ...epoch,
        ...boundaryOf(raw),
      };
    },
    listChanged: async (orgId, conversationId, changedAfter, epoch, signal) => {
      const query = new URLSearchParams({
        limit: String(PAGE_SIZE),
        changed_after: String(changedAfter),
        epoch,
      });
      const raw = await requestJson<{ items: WireMessage[]; next: number | null; epoch: string }>(
        `${conversation(orgId, conversationId)}/messages?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return { messages: raw.items.map(readMessage), next: raw.next, epoch: raw.epoch };
    },
    syncDelta: (orgId, since, signal) => {
      const query = new URLSearchParams({ limit: String(SYNC_PAGE_SIZE) });
      if (since) query.set('since', since);
      return requestJson<DeltaPage>(`${org(orgId)}/sync?${query.toString()}`, getAccessToken, { signal });
    },
    syncSnapshot: (orgId, after, signal) => {
      const query = new URLSearchParams({ limit: String(SYNC_PAGE_SIZE) });
      if (after) query.set('after', after);
      return requestJson<SnapshotPage>(`${org(orgId)}/sync/snapshot?${query.toString()}`, getAccessToken, {
        signal,
      });
    },
    sendMessage: async (orgId, conversationId, input) =>
      readMessage(
        await requestJson<WireMessage>(`${conversation(orgId, conversationId)}/messages`, getAccessToken, {
          method: 'POST',
          body: input,
        }),
      ),
    reply: async (orgId, conversationId, rootId, input) => {
      let created = true;
      const raw = await requestJson<{ message: WireMessage; threadId: string }>(
        `${conversation(orgId, conversationId)}/messages/${encodeURIComponent(rootId)}/replies`,
        getAccessToken,
        {
          method: 'POST',
          body: input,
          onStatus: (status) => {
            created = status === 201;
          },
        },
      );
      return { message: readMessage(raw.message), threadId: raw.threadId, created };
    },
    listFollowedThreads: async (orgId, options, signal) => {
      const query = new URLSearchParams({ limit: String(options.limit ?? PAGE_SIZE) });
      if (options.unread) query.set('unread', 'true');
      if (options.after) query.set('after', options.after);
      const raw = await requestJson<{ items: FollowedThread[]; next: string | null }>(
        `${org(orgId)}/threads?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return { threads: raw.items, next: raw.next };
    },
    followThread: (orgId, threadId) =>
      requestJson(`${org(orgId)}/threads/${encodeURIComponent(threadId)}/follow`, getAccessToken, {
        method: 'PUT',
      }),
    unfollowThread: (orgId, threadId) =>
      requestJson(`${org(orgId)}/threads/${encodeURIComponent(threadId)}/follow`, getAccessToken, {
        method: 'DELETE',
      }),
    editMessage: async (orgId, messageId, blocks) =>
      readMessage(
        await requestJson<WireMessage>(message(orgId, messageId), getAccessToken, {
          method: 'PATCH',
          body: { blocks },
        }),
      ),
    deleteMessage: (orgId, messageId) =>
      requestJson(message(orgId, messageId), getAccessToken, { method: 'DELETE' }),
    addReaction: (orgId, messageId, emoji) =>
      requestJson(`${message(orgId, messageId)}/reactions/${encodeURIComponent(emoji)}`, getAccessToken, {
        method: 'PUT',
      }),
    removeReaction: (orgId, messageId, emoji) =>
      requestJson(`${message(orgId, messageId)}/reactions/${encodeURIComponent(emoji)}`, getAccessToken, {
        method: 'DELETE',
      }),
    pinMessage: (orgId, messageId) =>
      requestJson(`${message(orgId, messageId)}/pin`, getAccessToken, { method: 'PUT' }),
    unpinMessage: (orgId, messageId) =>
      requestJson(`${message(orgId, messageId)}/pin`, getAccessToken, { method: 'DELETE' }),
    listPins: async (orgId, conversationId, after, signal) => {
      const query = new URLSearchParams({ limit: String(PAGE_SIZE) });
      if (after !== undefined) query.set('after', after);
      const raw = await requestJson<{ items: WireMessage[]; next: string | null }>(
        `${conversation(orgId, conversationId)}/pins?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return { messages: raw.items.map(readMessage), next: raw.next };
    },
    listMembers: (orgId, after, signal) =>
      requestJson(
        `${org(orgId)}/members?limit=100${after ? `&after=${encodeURIComponent(after)}` : ''}`,
        getAccessToken,
        { signal },
      ),
    forwardMessage: async (orgId, messageId, request) => {
      let created = true;
      const raw = await requestJson<{ copies: ForwardAnswer['copies'] }>(
        `${message(orgId, messageId)}/forward`,
        getAccessToken,
        {
          method: 'POST',
          body: request,
          onStatus: (status) => {
            created = status === 201;
          },
        },
      );
      return { copies: raw.copies, created };
    },
  };
}

/** The cell an organization lives in. */
export type Cell = { id: string; url: string };

/** Builds the API of one cell; the app provides it, tests provide fakes or the real one against MSW. */
export type MessagingApiFactory = (cell: Cell) => MessagingApi;

/** A token for one cell (audience `cell-{id}`). Never the control plane's token: a cell must not receive it. */
export type CellTokenSource = (cellId: string) => Promise<string>;

/** Null while messaging is off (the feature flag): then no cell is called. */
export const MessagingApiContext = createContext<MessagingApiFactory | null>(null);

export function useMessagingEnabled(): boolean {
  return useContext(MessagingApiContext) !== null;
}

export function useMessagingApiFactory(): MessagingApiFactory {
  const factory = useContext(MessagingApiContext);
  if (!factory) {
    throw new Error('Messaging is used outside MessagingApiContext.');
  }

  return factory;
}
