import type { Message } from '../api';
import type { ReminderPreset } from './reminder-times';

/** The reader's own saved state of a message (docs/contracts/phase-2.md, "Server details (step 18)"): the pending reminder, if any. */
export type SavedState = { remindAt?: string | undefined };

export type SavedTab = 'saved' | 'reminders';

/** One saved message of the list: the conversation to read it in (a thread reply's parent, with `threadId` the thread). */
export type SavedItem = {
  conversationId: string;
  threadId?: string | undefined;
  savedAt: string;
  remindAt?: string | undefined;
  message: Message;
};

export type SavedPage = { items: SavedItem[]; next: string | null; epoch?: string | undefined };

/** What a save or a reminder change answers: the pending reminder, left out when there is none. */
export type SavedAnswer = { messageId: string; remindAt?: string | undefined };

/** The saved items calls of one cell. */
export type SavedApi = {
  /** One page of the tab (`GET /saved`): saved newest first, reminders soonest first; `next` is an opaque cursor. */
  list: (orgId: string, tab: SavedTab, after: string | undefined, signal?: AbortSignal) => Promise<SavedPage>;
  /**
   * Saves a message (`PUT /saved/{messageId}`). `remindAt` absent keeps the reminder, an ISO 8601 time with a zone sets
   * it, `null` clears it. Repeating a call changes nothing.
   */
  save: (orgId: string, messageId: string, remindAt?: string | null) => Promise<SavedAnswer>;
  /** Takes the message out of the saved items (`DELETE /saved/{messageId}`); idempotent. */
  unsave: (orgId: string, messageId: string) => Promise<void>;
};

/** What the message list can do with saving (Phase 2 step 18); absent: no save button on the messages. */
export type MessageSaving = {
  /** Saves the message, or takes it out of the saved items. */
  toggle: (message: Message) => void;
  /** Saves the message with a reminder at the preset's time (counted when pressed, in the browser's time zone). */
  remind: (message: Message, preset: ReminderPreset) => void;
  /** Opens the dialog for a time of the person's own choice. */
  custom: (message: Message) => void;
  /** Takes the message's reminder away; the message stays saved. */
  clearReminder: (message: Message) => void;
};
