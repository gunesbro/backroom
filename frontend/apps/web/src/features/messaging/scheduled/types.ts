import type { Block } from '../rich-text/blocks';

// Scheduled messages and the off-hours warning (docs/contracts/phase-2.md, "Server details (step 18, scheduled
// messages and off-hours)").

/** `failed`: the send was refused or could not be delivered; the draft stays for 7 days. */
export type ScheduledStatus = 'pending' | 'failed';

/** One of the person's own drafts. The content is `text` (plain) or `blocks` (rich text). */
export type ScheduledMessage = {
  id: string;
  conversationId: string;
  threadRootMessageId?: string | undefined;
  replyToMessageId?: string | undefined;
  alsoSendToChannel: boolean;
  text?: string | undefined;
  blocks?: Block[] | undefined;
  /** ISO 8601 instant. */
  sendAt: string;
  status: ScheduledStatus;
  /** The error code of the refused send, without `messaging.` (plus `.reason`), or `delivery_failed`. */
  failureCode?: string | undefined;
  failedAt?: string | undefined;
};

export type ScheduledPage = { items: ScheduledMessage[]; next: string | null };

/** The body of a new draft: the body of a send, and when to send it (`sendAt` carries an explicit offset or Z). */
export type NewScheduled = {
  conversationId: string;
  text?: string;
  blocks?: Block[];
  replyToMessageId?: string;
  threadRootMessageId?: string;
  alsoSendToChannel?: boolean;
  sendAt: string;
};

/** What can change on a draft; a new `sendAt` makes a failed draft pending again. */
export type ScheduledPatch = { text?: string; blocks?: Block[]; sendAt?: string };

export type SentNow = { conversationId: string; messageId: string; threadId?: string | undefined };

/** One other member of a DM: whether it is outside working hours there (never the time zone). */
export type RecipientHours = {
  accountId: string;
  outsideHours: boolean;
  /** `HH:mm` there; null when the zone is unknown. */
  localTime: string | null;
  /** The next start of the working day (ISO instant); set only when outside hours. */
  nextStart: string | null;
};

export interface ScheduledApi {
  list: (orgId: string, after: string | undefined, signal?: AbortSignal) => Promise<ScheduledPage>;
  create: (orgId: string, input: NewScheduled) => Promise<ScheduledMessage>;
  get: (orgId: string, id: string, signal?: AbortSignal) => Promise<ScheduledMessage>;
  update: (orgId: string, id: string, patch: ScheduledPatch) => Promise<ScheduledMessage>;
  remove: (orgId: string, id: string) => Promise<void>;
  sendNow: (orgId: string, id: string) => Promise<SentNow>;
  recipientHours: (orgId: string, conversationId: string, signal?: AbortSignal) => Promise<RecipientHours[]>;
}
