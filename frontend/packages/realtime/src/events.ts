// Live events of the cell's hub (docs/contracts/phase-1.md and phase-2.md, "Live events"). Payloads are MessagePack
// maps with camelCase keys. Events are hints: the HTTP API stays the source of truth, and clients catch up by `seq`.

/** What a reply shows of the message it quotes: a snapshot of the moment it was posted (deleted: the id only). */
export type LiveQuote = {
  messageId: string;
  deleted: boolean;
  authorAccountId?: string | null | undefined;
  text?: string | null | undefined;
};

/** What a reference row ("also send to channel") shows: the reply it stands for and that reply's thread. */
export type LiveBroadcast = {
  messageId: string;
  threadId: string;
  rootMessageId?: string | null | undefined;
};

/**
 * What a forwarded copy shows of its original. A live event cannot be per reader: it carries the link
 * (`originalMessageId` and the fields next to it) only for a public-channel source, and clients read a private source's
 * message again over HTTP to get the link.
 */
/** A file a message carries (Phase 2 step 22). `hasThumbnail` is false until thumbnails exist. */
export type LiveAttachment = {
  fileId: string;
  name: string;
  size: number;
  kind: string;
  hasThumbnail: boolean;
};

export type LiveForward = {
  originalMessageId?: string | null | undefined;
  originalConversationId?: string | null | undefined;
  threadId?: string | null | undefined;
  rootMessageId?: string | null | undefined;
  source: { kind: 'public_channel' | 'private_channel' | 'dm'; name?: string | null | undefined };
  authorAccountId?: string | null | undefined;
  blocks?: unknown;
  text?: string | null | undefined;
  deleted: boolean;
  createdAt?: string | null | undefined;
  /** The original's files (none when it is deleted or hidden by the plan). */
  attachments?: LiveAttachment[] | null | undefined;
};

export type LiveMessage = {
  id: string;
  seq: number;
  clientMessageId: string;
  authorAccountId: string;
  text: string;
  /** The rich text blocks, when the event carries them. Unchecked: read with `parseBlocks`. */
  blocks?: unknown;
  createdAt: string;
  /** The quote, when the message is a reply. */
  replyTo?: LiveQuote | null | undefined;
  /** The number of the message's latest change (equal to `seq` for a new message). */
  versionSeq?: number | undefined;
  /** `text`, or `thread_broadcast` for a reference row. */
  kind?: string | undefined;
  /** Set on a reference row. */
  broadcastOf?: LiveBroadcast | null | undefined;
  /** Set on a forwarded copy (then `blocks` is empty and `text` is the note's). */
  forward?: LiveForward | null | undefined;
  /** The note of a forwarded copy. */
  noteBlocks?: unknown;
  /** The message's files in attach order; present (also empty) when the server has attachments on. */
  attachments?: LiveAttachment[] | null | undefined;
};

/**
 * To the conversation's group (docs/contracts/phase-2.md, "Live events"): every new message, reply and reference row. A reply in
 * a thread always comes as this event: `conversationId` is then the thread's parent (the group the event goes to),
 * `threadId` the thread (its conversation id) and `seq` the reply's number in the thread. A reference row of the parent
 * ("also send to channel") has `message.kind` `thread_broadcast` and `message.broadcastOf`, and no `threadId`.
 */
export type MessagePostedV2 = {
  orgId: string;
  conversationId: string;
  message: LiveMessage;
  changeSeq: number;
  epoch: string;
  threadId?: string | null | undefined;
};

/**
 * To the group of the conversation a root message is in: its thread's reply count and the time of its latest reply
 * (ISO 8601) changed. `versionSeq` is the root's new change number.
 */
export type ThreadSummaryChanged = {
  orgId: string;
  conversationId: string;
  rootMessageId: string;
  threadId: string;
  replyCount: number;
  lastReplyAt: string;
  versionSeq: number;
  changeSeq: number;
  epoch: string;
};

/** To the uploader's own account group: the scan of an uploaded file finished clean (`status` `ready`). */
export type FileReady = { orgId: string; accountId: string; fileId: string; status: string; kind: string };

/** To the uploader's own account group: the scan found malware or could not be completed (`reason`); never the name. */
export type FileRejected = { orgId: string; accountId?: string; fileId: string; reason: string };

export type ChannelCreated = { orgId: string; channel: { id: string; name: string; createdAt: string } };
export type SessionRevoked = { reason: string };
/** To the account's own group (docs/contracts/phase-2.md); `removed` also stops delivery of that conversation's events. */
export type MembershipChanged = { orgId: string; conversationId: string; change: 'added' | 'removed' };

/**
 * To the conversation's group: its current name, description, archive state and member count after a change (a rename,
 * an archive, a join or leave, an ownership transfer). It has no owner field: clients read the conversation again.
 */
export type ConversationUpdated = {
  orgId: string;
  conversationId: string;
  name: string | null;
  description: string | null;
  /** ISO 8601, or null while the conversation is open. */
  archivedAt: string | null;
  memberCount: number;
  changeSeq: number;
  epoch: string;
};

/**
 * To the conversation's group: a message was edited. It carries the new content; `versionSeq` is the message's new
 * change number, and a client ignores an event that is not newer than the version it has.
 */
export type MessageEdited = {
  orgId: string;
  conversationId: string;
  messageId: string;
  versionSeq: number;
  changeSeq: number;
  /** The new rich text blocks. Unchecked: read with `parseBlocks`. */
  blocks: unknown;
  text: string;
  /** ISO 8601. */
  editedAt: string;
  epoch: string;
  /** A forwarded copy follows its original: the new content of the original (no per-reader link). */
  forward?: LiveForward | null | undefined;
  /** The copy's own note, when it has one. */
  noteBlocks?: unknown;
  /** The new list of files (Phase 2 step 22): present means the whole new list (`[]` none), absent means unchanged. */
  attachments?: LiveAttachment[] | null | undefined;
  /** Set when the message is a reply in a thread: `conversationId` is then the thread's parent, and the numbers the thread's. */
  threadId?: string | null | undefined;
};

/** To the conversation's group: a message was deleted. It carries no content; clients show the tombstone. */
export type MessageDeleted = {
  orgId: string;
  conversationId: string;
  messageId: string;
  versionSeq: number;
  changeSeq: number;
  epoch: string;
  /** Set when the message is a reply in a thread: `conversationId` is then the thread's parent, and the numbers the thread's. */
  threadId?: string | null | undefined;
};

/** One emoji's reactions on a message, as the live event carries them (`reactedByMe` is the client's own to fill). */
export type LiveReaction = { emoji: string; count: number; sample: string[] };

/**
 * To the conversation's group: the reactions of a message changed. It carries the message's whole summary, without
 * `reactedByMe` (it differs per person: a client keeps its own). `versionSeq` is the message's new change number.
 */
export type ReactionsChanged = {
  orgId: string;
  conversationId: string;
  messageId: string;
  versionSeq: number;
  changeSeq: number;
  reactions: LiveReaction[];
  epoch: string;
  /** Set when the message is a reply in a thread: `conversationId` is then the thread's parent, and the numbers the thread's. */
  threadId?: string | null | undefined;
};

/** Who pinned a message and when (ISO 8601). */
export type LivePin = { by: string; at: string };

/**
 * To the conversation's group: a message was pinned or unpinned (docs/contracts/phase-2.md, "Pins"). `pinned` is who
 * pinned it and when, or null after an unpin; `versionSeq` is the message's new change number.
 */
export type PinChanged = {
  orgId: string;
  conversationId: string;
  messageId: string;
  versionSeq: number;
  changeSeq: number;
  pinned: LivePin | null;
  epoch: string;
  /** Set when the message is a reply in a thread: `conversationId` is then the thread's parent, and the numbers the thread's. */
  threadId?: string | null | undefined;
};

/** Automatic presence (docs/contracts/phase-2.md, flow 9); never platform or device. */
export type PresenceState = 'online' | 'idle' | 'offline';

/** A custom status: an emoji and/or a text of at most 100 characters, with an optional expiry (ISO 8601). */
export type CustomStatus = { emoji: string | null; text: string | null; expiresAt: string | null };

/** Sent to the watchers of a person (`presence:{accountId}` groups), at most one per person per 5 s. */
export type PresenceChanged = {
  orgId: string;
  accountId: string;
  state: PresenceState;
  /** ISO 8601; clients treat a past time as off. */
  dndUntil: string | null;
  customStatus: CustomStatus | null;
};

/**
 * To the conversation's group (the sender's own other devices too): the person is typing. Never stored; one per person
 * and conversation per 3 s at most. `threadId` is null for the conversation itself.
 */
export type UserTyping = {
  orgId: string;
  conversationId: string;
  threadId: string | null;
  accountId: string;
};

/**
 * To the person's own account group (every device of theirs, the one that made the change included): the read position
 * of a conversation changed (docs/contracts/phase-2.md, flow 3). Clients keep the highest `lastReadSeq` they get within
 * one `version`, and adopt a higher `version` as it is.
 */
export type ReadStateChanged = {
  orgId: string;
  conversationId: string;
  accountId: string;
  lastReadSeq: number;
  version: number;
  epoch: string;
};

/**
 * To the author of messages in a DM or group DM: `accountId` (the reader) has seen up to `seenUpToSeq` (never past the
 * receiver's own newest message). A hint: the author's client reads `GET .../messages/{id}/seen` again.
 */
export type SeenChanged = {
  orgId: string;
  conversationId: string;
  accountId: string;
  seenUpToSeq: number;
  epoch: string;
};

/** To the person's own account group after "mark all read": the conversation list is read again. */
export type ReadStatesReset = { orgId: string; accountId: string; epoch: string };

/** A person's own prefs of one conversation, as the sidebar uses them (`mutedUntil` is an ISO time, "forever" or null). */
export type SidebarPrefs = {
  starred: boolean;
  muted: boolean;
  mutedUntil: string | null;
  hidden: boolean;
  sectionId: string | null;
};

/** To the person's own account group: their prefs of a conversation changed (docs/contracts/phase-2.md, "Server details (step 17)"). */
export type ConversationPrefsChanged = {
  orgId: string;
  accountId: string;
  conversationId: string;
  prefs: SidebarPrefs;
  epoch: string | null;
};

/** To the person's own account group: their sidebar sections changed; the client reads `GET /sidebar/sections` again. */
export type SidebarSectionsChanged = { orgId: string; accountId: string };

/** To the person's own account group: a message was saved, unsaved or its reminder changed; the client reads again. */
export type SavedChanged = { orgId: string; accountId: string; messageId: string };
/** To the person's own account group: one of their scheduled messages changed, was sent or failed (docs/contracts/phase-2.md, step 18); the client reads it again. */
export type ScheduledChanged = { orgId: string; accountId: string; scheduledId: string };

/**
 * To the conversation's group: a poll changed (a vote, a withdrawal, a close by the creator or by the closing job). It
 * carries no counts, because what a reader may see depends on the reader; the client reads the poll again
 * (docs/contracts/phase-2.md, "Server details (step 19, polls)").
 */
export type PollChanged = {
  orgId: string;
  conversationId: string;
  messageId: string;
  versionSeq: number;
  changeSeq: number;
  epoch: string;
};

/**
 * The organization's visible history limit changed (docs/contracts/phase-2.md, "Server details (step 20, limit
 * settings)"). `visibleFrom` is the first moment whose messages are visible when the event was handled (null: unlimited).
 * It is only a signal: clients sync after a random delay of 0 to 30 seconds, and the sync carries the boundary.
 */
export type HistoryBoundaryChanged = {
  orgId: string;
  visibleFrom: string | null;
};

export type RealtimeEvents = {
  'MessagePosted.v2': MessagePostedV2;
  ThreadSummaryChanged: ThreadSummaryChanged;
  ChannelCreated: ChannelCreated;
  SessionRevoked: SessionRevoked;
  PresenceChanged: PresenceChanged;
  MembershipChanged: MembershipChanged;
  ConversationUpdated: ConversationUpdated;
  MessageEdited: MessageEdited;
  MessageDeleted: MessageDeleted;
  ReactionsChanged: ReactionsChanged;
  PinChanged: PinChanged;
  ReadStateChanged: ReadStateChanged;
  SeenChanged: SeenChanged;
  ReadStatesReset: ReadStatesReset;
  ConversationPrefsChanged: ConversationPrefsChanged;
  SidebarSectionsChanged: SidebarSectionsChanged;
  SavedChanged: SavedChanged;
  ScheduledChanged: ScheduledChanged;
  PollChanged: PollChanged;
  HistoryBoundaryChanged: HistoryBoundaryChanged;
  UserTyping: UserTyping;
  FileReady: FileReady;
  FileRejected: FileRejected;
};

export type RealtimeEventName = keyof RealtimeEvents;

export const EVENT_NAMES: readonly RealtimeEventName[] = [
  'MessagePosted.v2',
  'ThreadSummaryChanged',
  'ChannelCreated',
  'SessionRevoked',
  'PresenceChanged',
  'MembershipChanged',
  'ConversationUpdated',
  'MessageEdited',
  'MessageDeleted',
  'ReactionsChanged',
  'PinChanged',
  'ReadStateChanged',
  'SeenChanged',
  'ReadStatesReset',
  'ConversationPrefsChanged',
  'SidebarSectionsChanged',
  'SavedChanged',
  'ScheduledChanged',
  'PollChanged',
  'HistoryBoundaryChanged',
  'UserTyping',
  'FileReady',
  'FileRejected',
];

/** What a client reports about its person's input; the server takes one report per 10 s per connection. */
export type ActivityState = 'active' | 'idle';

/** The most people one connection may watch (`WatchPresence`). */
export const MAX_WATCHED_ACCOUNTS = 200;

/** `connecting`: first attempt; `reconnecting`: after a loss; `stopped`: closed on purpose or the session ended. */
export type ConnectionStatus = 'connecting' | 'connected' | 'reconnecting' | 'stopped';
