// The Files and Links tabs of a conversation (docs/contracts/phase-2.md, flow 6 step 7, "Server details (step 25, tabs)").

/** The kinds the Files tab filters by (`kind=`). */
export type FileKindFilter = 'document' | 'image' | 'spreadsheet';

/** What the tab filters by: a kind and/or the person who shared (an account id). Empty: no filter. */
export type FileFilter = { kind?: FileKindFilter | undefined; sharedBy?: string | undefined };

export type ConversationFile = {
  fileId: string;
  /** For display only. */
  name: string;
  size: number;
  kind: string;
  hasThumbnail: boolean;
  sharedBy: string;
  /** The message that carries the file ("go to message"). */
  messageId: string;
  createdAt: string;
  /** Set when the message is a reply in a thread (the server omits both otherwise): "go to message" opens the thread there. */
  threadId?: string;
  rootMessageId?: string;
};

export type ConversationLink = {
  messageId: string;
  /** The address exactly as the message stores it: shown whole, never fetched or previewed. */
  url: string;
  host: string;
  sharedBy: string;
  createdAt: string;
};

/** A page may be shorter than asked, even empty, and still carry `next`: the reader keeps following it. */
export type TabPage<T> = { items: T[]; next: string | null };

export type ConversationTabsApi = {
  listFiles: (
    orgId: string,
    conversationId: string,
    filter: FileFilter,
    before: string | undefined,
    signal?: AbortSignal,
  ) => Promise<TabPage<ConversationFile>>;
  listLinks: (
    orgId: string,
    conversationId: string,
    before: string | undefined,
    signal?: AbortSignal,
  ) => Promise<TabPage<ConversationLink>>;
};
