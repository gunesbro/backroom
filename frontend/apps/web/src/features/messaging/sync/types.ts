// The wire shapes of the sync endpoints (docs/contracts/phase-2.md, "Server details (step 14)"). Types only, so the
// API module can use them without loading the sync code.

import type { HistoryBoundary } from '../plan-limits/types';
import type { SidebarPrefs, SidebarSection } from '../sidebar/types';

export type SyncReadState = { lastReadSeq: number; version: number; seenSeq: number; unreadCount: number };

/** The compact state of one conversation the person is an open member of. */
export type SyncConversation = {
  conversationId: string;
  kind: string;
  changeSeq: number;
  lastMessageSeq: number;
  archived: boolean;
  readState?: SyncReadState | undefined;
  /** With `Features:SidebarPrefs`: the person's prefs (defaults without a row). */
  prefs?: SidebarPrefs | undefined;
  /** With `Features:PlanLimits` and a limit: where the visible history starts (every conversation entry carries it). */
  historyBoundary?: HistoryBoundary | undefined;
};

/** One row of the person's activity feed; `kind` is an open set (an unknown kind is ignored). */
export type FeedRow = {
  feedSeq: number;
  kind: string;
  conversationId?: string | undefined;
  messageId?: string | undefined;
  actorAccountId?: string | undefined;
  createdAt: string;
};

export type DeltaPage = {
  epoch: string;
  activity: FeedRow[];
  conversations: SyncConversation[];
  /** The token of the next page (send it as `since`), or null on the last page. */
  next: string | null;
  /** Set only on the last page: the cursor to store. */
  cursor: string | null;
  pending: boolean;
  degraded: boolean;
  /** Last page only, with `Features:SidebarPrefs`: all the person's sections. */
  sections?: SidebarSection[] | undefined;
};

export type SnapshotConversation = {
  id: string;
  kind: string;
  name: string | null;
  createdAt: string;
  changeSeq: number;
  lastMessageSeq: number;
  archived: boolean;
  readState?: SyncReadState | undefined;
  participantAccountIds?: string[] | undefined;
  prefs?: SidebarPrefs | undefined;
  historyBoundary?: HistoryBoundary | undefined;
};

export type SnapshotThread = {
  threadId: string;
  conversationId: string;
  rootMessageId: string;
  replyCount: number;
  lastReplyAt: string;
  readState: { lastReadSeq: number; version: number; unreadCount: number };
};

export type OpenMention = { conversationId: string; messageId: string; seq: number };

export type SnapshotPage = {
  epoch: string;
  cursor: string;
  conversations: SnapshotConversation[];
  /** First page only, with `Features:Threads`. */
  followedThreads?: SnapshotThread[] | undefined;
  /** First page only, with `Features:ReadState`. */
  openMentions?: OpenMention[] | undefined;
  /** First page only, with `Features:SidebarPrefs`. */
  sections?: SidebarSection[] | undefined;
  next: string | null;
};
