import { type InfiniteData, type QueryClient } from '@tanstack/react-query';
import {
  archivedConversationsKey,
  browseChannelsKey,
  conversationKey,
  conversationMembersKey,
  conversationScopeKey,
  conversationsKey,
  messagesKey,
  pinsKey,
  type ConversationPages,
  type MessagePages,
  type PinPages,
} from './queries';
import { lastSeenSeq, rememberSeq } from './seq-memory';
import { dropTabLists } from './files-links/tab-lists';
import { forgetConversationThreads, threadRootKey } from './threads-list';
import type {
  ConversationUpdated,
  MessageDeleted,
  MessageEdited,
  PinChanged,
  ReactionsChanged,
  ThreadSummaryChanged,
} from '@backroom/realtime';
import {
  readQuote,
  type ChannelPage,
  type ConversationDetail,
  type Forward,
  type Message,
  type MessagePin,
  type MessageQuote,
  type MessagingApi,
  type ReactionSummary,
} from './api';
import { truncateQuote } from './text';

// Applying live events to the query cache. Live events are hints (ADR 0011): everything here is idempotent, and a
// missed event is repaired by `catchUpChannel`.

/** A reconnect catch-up reads at most this many pages (50 messages each); beyond that the channel is reloaded. */
export const MAX_CATCH_UP_PAGES = 10;

/**
 * Puts a message into the newest page in `seq` order (newest first), unless the page already has it by id or by
 * `clientMessageId` (the person's own optimistic send). Does nothing when the channel is not in the cache or its
 * newest page is not loaded; returns whether the message is in the cache afterwards. It never moves the position
 * used for catch-up (`lastSeenSeq`): live events can be dropped, so only reads of the server do that.
 */
export function applyLiveMessage(
  queryClient: QueryClient,
  orgId: string,
  channelId: string,
  event: Message,
): boolean {
  // A live quote may carry nulls (the wire's missing values): read it as the HTTP API's.
  let message = event.replyTo ? { ...event, replyTo: readQuote(event.replyTo) } : event;
  // A copy's files come with its original's content (`forward.attachments`); the HTTP API puts them on the message.
  message = withCopyFiles(message);
  // The quote is a snapshot: if the original is already a tombstone here, the reply shows it as deleted.
  const quoted = message.replyTo;
  if (quoted && !quoted.deleted && findMessage(queryClient, orgId, channelId, quoted.messageId)?.deletedAt) {
    message = { ...message, replyTo: { messageId: quoted.messageId, deleted: true } };
  }
  const result = { present: false };
  queryClient.setQueryData<MessagePages>(messagesKey(orgId, channelId), (data) => {
    const first = data?.pages[0];
    if (!data || !first || data.pageParams[0] !== undefined) return data;
    result.present = true;
    // A tombstone has no client message id: an empty one matches nothing.
    const known = data.pages.some((page) =>
      page.messages.some(
        ({ id, clientMessageId }) =>
          id === message.id || (clientMessageId !== '' && clientMessageId === message.clientMessageId),
      ),
    );
    if (known) return data;
    const at = first.messages.findIndex(({ seq }) => seq < message.seq);
    const messages = [...first.messages];
    messages.splice(at === -1 ? messages.length : at, 0, message);
    return { ...data, pages: [{ ...first, messages }, ...data.pages.slice(1)] };
  });
  return result.present;
}

/**
 * Replaces the message with this id (if cached) by what `change` makes of it; nothing happens when it returns
 * undefined. Returns whether a message was replaced.
 */
function changeMessage(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  change: (current: Message) => Message | undefined,
): boolean {
  const result = { replaced: false };
  queryClient.setQueryData<MessagePages>(messagesKey(orgId, conversationId), (data) => {
    if (!data) return data;
    for (const [pageIndex, page] of data.pages.entries()) {
      const at = page.messages.findIndex(({ id }) => id === messageId);
      const current = page.messages[at];
      if (!current) continue;
      const next = change(current);
      if (!next) return data;
      const messages = page.messages.with(at, next);
      result.replaced = true;
      return { ...data, pages: data.pages.with(pageIndex, { ...page, messages }) };
    }

    return data;
  });
  return result.replaced;
}

const versionOf = (message: Message) => message.versionSeq ?? 0;

/** The cached message with this id, if it is loaded. */
function findMessage(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
): Message | undefined {
  const data = queryClient.getQueryData<MessagePages>(messagesKey(orgId, conversationId));
  for (const page of data?.pages ?? []) {
    const found = page.messages.find(({ id }) => id === messageId);
    if (found) return found;
  }

  return undefined;
}

/** The cached copy of a message, if it is loaded (to learn what it was before a live change). */
export const cachedMessage = findMessage;

/**
 * Changes the quote of every cached reply to this message (a quote is a snapshot, so an edit or delete of the original
 * reaches it here). One pass over the loaded pages, which hold at most a few hundred messages; nothing changes (and
 * nothing re-renders) when no reply quotes the message.
 */
function changeQuotes(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  change: (quote: MessageQuote) => MessageQuote | undefined,
): void {
  queryClient.setQueryData<MessagePages>(messagesKey(orgId, conversationId), (data) => {
    if (!data) return data;
    const touched = { pages: 0, messages: 0 };
    const pages = data.pages.map((page) => {
      const before = touched.messages;
      const messages = page.messages.map((message) => {
        const quote = message.replyTo;
        if (quote?.messageId !== messageId) return message;
        const next = change(quote);
        if (!next) return message;
        touched.messages += 1;
        return { ...message, replyTo: next };
      });
      if (touched.messages === before) return page;
      touched.pages += 1;
      return { ...page, messages };
    });
    return touched.pages > 0 ? { ...data, pages } : data;
  });
}

/** A quote after its original was edited: the new text, cut as the server cuts it; a deleted quote stays deleted. */
function editedQuote(text: string): (quote: MessageQuote) => MessageQuote | undefined {
  return (quote) => (quote.deleted ? undefined : { ...quote, text: truncateQuote(text) });
}

/** A quote after its original was deleted: the id only. */
const deletedQuote = (quote: MessageQuote): MessageQuote | undefined =>
  quote.deleted ? undefined : { messageId: quote.messageId, deleted: true };

/** What a deleted message keeps: its place (ADR 0011, the tombstone). */
export function tombstoneOf(message: Message, versionSeq: number, deletedAt: string): Message {
  return {
    id: message.id,
    seq: message.seq,
    versionSeq,
    createdAt: message.createdAt,
    deletedAt,
    clientMessageId: '',
    authorAccountId: '',
    text: '',
    // Deleting a root keeps its thread: the tombstone still opens it.
    ...(message.thread ? { thread: message.thread } : {}),
  };
}

/**
 * The conversation whose cache an event of a message belongs to: a reply's event is announced to the thread's parent
 * (`conversationId`) and names the thread (`threadId`), whose messages are cached under the thread's own id.
 */
export const cacheOf = (event: { conversationId: string; threadId?: string | null | undefined }): string =>
  event.threadId ?? event.conversationId;

/**
 * The server's own copy of a changed message (the answer to an edit): it replaces the cached one only if it is
 * newer, so a live event that arrived first, or a later change, is never overwritten.
 */
export function applyMessageChange(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  message: Message,
): void {
  const replaced = changeMessage(queryClient, orgId, conversationId, message.id, (current) =>
    versionOf(message) > versionOf(current) ? message : undefined,
  );
  if (replaced && !message.deletedAt)
    changeQuotes(queryClient, orgId, conversationId, message.id, editedQuote(message.text));
}

/**
 * The answer to an edit of a reference row is the reply's own copy (the server acts on the reply): its content goes to
 * the row in the channel, which keeps its own change number (the row's numbers are the channel's, the reply's are the
 * thread's; the row's live event settles the number), and the reply's copy goes to the thread's cache if it is loaded.
 * Returns whether `messageId` was a reference row that was changed.
 */
export function applyEditThroughRow(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  rowId: string,
  edited: Message,
): boolean {
  const row = findMessage(queryClient, orgId, conversationId, rowId);
  const broadcast = row?.broadcastOf;
  if (!row || row.deletedAt || !broadcast) return false;
  changeMessage(queryClient, orgId, conversationId, rowId, (current) => ({
    ...current,
    text: edited.text,
    blocks: edited.blocks,
    editedAt: edited.editedAt,
  }));
  applyMessageChange(queryClient, orgId, broadcast.threadId, edited);
  return true;
}

/**
 * A message the server says changed since the cache last looked (`changed_after`): new, edited or deleted. One the
 * cache has is replaced if the copy is newer (a tombstone also marks the quotes of it); a new one is put in place by
 * its `seq`, but only inside the loaded window: an old message that was edited and is not loaded is left to be read
 * when the history is scrolled, never placed next to newer ones with a gap between.
 */
export function applyChangedMessage(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  message: Message,
  oldestLoadedSeq: number,
): void {
  if (findMessage(queryClient, orgId, conversationId, message.id)) {
    applyMessageChange(queryClient, orgId, conversationId, message);
    if (message.deletedAt) changeQuotes(queryClient, orgId, conversationId, message.id, deletedQuote);
    return;
  }

  if (message.seq >= oldestLoadedSeq) applyLiveMessage(queryClient, orgId, conversationId, message);
}

/**
 * A forwarded copy shows its original's files: a live copy carries them inside `forward`, where the HTTP API has them on the
 * message itself. Either way a message's own `attachments` is the list that is drawn.
 */
function withCopyFiles(message: Message): Message {
  const forward = message.forward;
  const files = forward?.attachments;
  if (!forward || !files) return message;
  return { ...message, forward: withoutFiles(forward), attachments: files };
}

function withoutFiles(forward: Forward): Forward {
  const rest = { ...forward };
  delete rest.attachments;
  return rest;
}

/**
 * A file the person deleted leaves the cached message at once (the list of the open conversation, the thread's, the
 * followed threads' root). The version stays: the live event of the same change carries the number and the new list.
 */
export function removeAttachmentFromCache(
  queryClient: QueryClient,
  orgId: string,
  messageId: string,
  fileId: string,
): void {
  const without = (current: Message): Message | undefined =>
    current.attachments?.some((file) => file.fileId === fileId)
      ? { ...current, attachments: current.attachments.filter((file) => file.fileId !== fileId) }
      : undefined;
  for (const [key] of queryClient.getQueriesData<MessagePages>({
    queryKey: ['orgs', orgId, 'conversations'],
  })) {
    const conversationId = key[3];
    if (key[4] === 'messages' && typeof conversationId === 'string') {
      changeMessage(queryClient, orgId, conversationId, messageId, without);
    }
    // The pins panel keeps its own copy of a pinned message.
    if (key[4] === 'pins' && typeof conversationId === 'string') {
      changePinned(queryClient, orgId, conversationId, messageId, without);
    }
  }
  queryClient.setQueryData<Message>(threadRootKey(orgId, messageId), (root) =>
    root ? (without(root) ?? root) : root,
  );
}

/** A live edit: new content, unless the event is not newer than the version the cache has (or the message is gone). */
export function applyMessageEdited(queryClient: QueryClient, event: MessageEdited): void {
  const conversationId = cacheOf(event);
  // The replies' quotes follow the same rule: nothing for a stale event or a deleted original. An original that is
  // not loaded cannot be judged, and the quote takes the edit.
  const original = findMessage(queryClient, event.orgId, conversationId, event.messageId);
  if (!original || (event.versionSeq > versionOf(original) && !original.deletedAt)) {
    changeQuotes(queryClient, event.orgId, conversationId, event.messageId, editedQuote(event.text));
  }
  const edit = (current: Message): Message | undefined =>
    event.versionSeq > versionOf(current) && !current.deletedAt
      ? {
          ...current,
          text: event.text,
          blocks: event.blocks,
          editedAt: event.editedAt,
          versionSeq: event.versionSeq,
          // A copy follows its original: its content changed, the note is its own.
          ...(event.forward
            ? { forward: withoutFiles(followedForward(current.forward, event.forward)) }
            : {}),
          // The files: a copy takes its original's list (none when that is gone), any other message the new list when
          // the event has one (absent: unchanged).
          ...(event.forward
            ? { attachments: event.forward.attachments ?? [] }
            : event.attachments
              ? { attachments: event.attachments }
              : {}),
          ...(event.forward && event.noteBlocks !== undefined ? { noteBlocks: event.noteBlocks } : {}),
        }
      : undefined;
  changeMessage(queryClient, event.orgId, conversationId, event.messageId, edit);
  // The followed threads' preview of a root follows its edits.
  queryClient.setQueryData<Message>(threadRootKey(event.orgId, event.messageId), (root) =>
    root ? (edit(root) ?? root) : root,
  );
  changePinned(queryClient, event.orgId, conversationId, event.messageId, edit);
}

/** The fields of a forward that say where its original is: present only for a reader who may read it now. */
const LINK_FIELDS = ['originalMessageId', 'originalConversationId', 'threadId', 'rootMessageId'] as const;

/**
 * The forward of a copy after its original changed (a live event, which carries no per-reader link): the new content
 * with the link the reader already had. A deleted original has no content and no link.
 */
export function followedForward(current: Forward | null | undefined, event: Forward): Forward {
  if (event.deleted) return { source: event.source, deleted: true };
  if (event.originalMessageId || !current?.originalMessageId) return event;
  return {
    ...event,
    originalMessageId: current.originalMessageId,
    originalConversationId: current.originalConversationId,
    threadId: current.threadId,
    rootMessageId: current.rootMessageId,
  };
}

/**
 * The link of a copy, read again over HTTP for this reader (a live event cannot carry it for a private or direct
 * source): only the link fields are taken, and only when the cached copy still has none, so a change that arrived in
 * between is never overwritten.
 */
export function applyForwardLink(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  fresh: Forward,
): void {
  if (fresh.deleted || !fresh.originalMessageId) return;
  changeMessage(queryClient, orgId, conversationId, messageId, (current) => {
    const forward = current.forward;
    if (!forward || forward.deleted || forward.originalMessageId) return undefined;
    const link = Object.fromEntries(LINK_FIELDS.map((field) => [field, fresh[field]]));
    return { ...current, forward: { ...forward, ...link } };
  });
}

/** A live delete: the message becomes its tombstone, unless the event is not newer than the cache's version. */
export function applyMessageDeleted(
  queryClient: QueryClient,
  event: MessageDeleted,
  now: () => Date = () => new Date(),
): void {
  const conversationId = cacheOf(event);
  // A delete is final: the quotes of its replies lose author and text whatever order the events came in.
  changeQuotes(queryClient, event.orgId, conversationId, event.messageId, deletedQuote);
  // A delete erases the message's pin (the server does it in the same statement).
  removeFromPins(queryClient, event.orgId, conversationId, event.messageId, event.versionSeq);
  changeMessage(queryClient, event.orgId, conversationId, event.messageId, (current) =>
    event.versionSeq > versionOf(current)
      ? tombstoneOf(current, event.versionSeq, now().toISOString())
      : undefined,
  );
  // ...and its delete: the preview shows the tombstone at once.
  queryClient.setQueryData<Message>(threadRootKey(event.orgId, event.messageId), (root) =>
    root && event.versionSeq > versionOf(root)
      ? tombstoneOf(root, event.versionSeq, now().toISOString())
      : root,
  );
}

/** Applies a change to the copy of a message in the cached pins list, if it is there. */
function changePinned(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  change: (current: Message) => Message | undefined,
): void {
  queryClient.setQueryData<PinPages>(pinsKey(orgId, conversationId), (data) => {
    if (!data) return data;
    for (const [pageIndex, page] of data.pages.entries()) {
      const at = page.messages.findIndex(({ id }) => id === messageId);
      const current = page.messages[at];
      if (!current) continue;
      const next = change(current);
      if (!next) return data;
      return {
        ...data,
        pages: data.pages.with(pageIndex, { ...page, messages: page.messages.with(at, next) }),
      };
    }

    return data;
  });
}

/** Takes a message out of the cached pins list, unless the list's copy is newer than the change that removes it. */
function removeFromPins(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  versionSeq: number,
): void {
  queryClient.setQueryData<PinPages>(pinsKey(orgId, conversationId), (data) => {
    const held = data?.pages.flatMap((page) => page.messages).find(({ id }) => id === messageId);
    if (!data || !held || versionOf(held) >= versionSeq) return data;
    return {
      ...data,
      pages: data.pages.map((page) => ({
        ...page,
        messages: page.messages.filter(({ id }) => id !== messageId),
      })),
    };
  });
}

/** After a reconnect the pins lists may have missed events: every cached one of the organization is read again. */
export function refreshPins(queryClient: QueryClient, orgId: string): void {
  void queryClient.invalidateQueries({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: ({ queryKey }) => queryKey[4] === 'pins',
  });
}

/** Takes a message out of the cached pins list at once (an unpin pressed in the panel); a refusal reads the list again. */
export function dropPinOptimistically(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
): void {
  queryClient.setQueryData<PinPages>(pinsKey(orgId, conversationId), (data) =>
    data
      ? {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            messages: page.messages.filter(({ id }) => id !== messageId),
          })),
        }
      : data,
  );
}

/**
 * A live pin or unpin: the message's `pinned` is replaced, unless the event is not newer than the cache's version
 * (or the message is a tombstone or not loaded). The pins list follows: an unpin takes the message out of it; a pin
 * puts the message into it (from the loaded messages) or, when the message is not loaded, reads the list again.
 */
export function applyPinChanged(queryClient: QueryClient, event: PinChanged): void {
  const { orgId, messageId, versionSeq, pinned } = event;
  const conversationId = cacheOf(event);
  const replaced = changeMessage(queryClient, orgId, conversationId, messageId, (current) =>
    versionSeq > versionOf(current) && !current.deletedAt ? { ...current, pinned, versionSeq } : undefined,
  );
  // A reference row ("also send to channel") shows the pin of its reply, but pins of a reply are the thread's: the
  // channel's pins list never takes the row.
  if (findMessage(queryClient, orgId, conversationId, messageId)?.kind === 'thread_broadcast') return;
  if (pinned === null) {
    removeFromPins(queryClient, orgId, conversationId, messageId, versionSeq);
    return;
  }

  if (!queryClient.getQueryData(pinsKey(orgId, conversationId))) return;
  const known = findMessage(queryClient, orgId, conversationId, messageId);
  if (!known) {
    void queryClient.invalidateQueries({ queryKey: pinsKey(orgId, conversationId) });
    return;
  }

  // A stale event changed nothing in the messages: the pins list is as new as they are.
  if (!replaced) return;
  queryClient.setQueryData<PinPages>(pinsKey(orgId, conversationId), (data) => {
    const first = data?.pages[0];
    if (!data || !first) return data;
    const without = data.pages.map((page) => ({
      ...page,
      messages: page.messages.filter(({ id }) => id !== messageId),
    }));
    const firstMessages = without[0]?.messages ?? [];
    const copy = { ...known, pinned, versionSeq };
    const pinnedAt = Date.parse(pinned.at);
    const at = firstMessages.findIndex((item) => Date.parse(item.pinned?.at ?? '') < pinnedAt);
    // Older than everything on the first page while more pages follow: it belongs on a later page, read when loaded.
    if (at === -1 && first.next !== null) return data;
    const messages = [...firstMessages];
    messages.splice(at === -1 ? messages.length : at, 0, copy);
    return { ...data, pages: [{ ...first, messages }, ...without.slice(1)] };
  });
}

/**
 * Shows the person's pin (or its removal) before the server has answered. Keeps the message's version, so the live
 * event of the change (a higher one) still applies. Returns what undoes it, or undefined when nothing changed.
 */
export function pinOptimistically(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  pinned: MessagePin | null,
): { previous: MessagePin | null; versionSeq: number } | undefined {
  const result: { undo?: { previous: MessagePin | null; versionSeq: number } } = {};
  changeMessage(queryClient, orgId, conversationId, messageId, (current) => {
    if (current.deletedAt || current.pinned === undefined) return undefined;
    result.undo = { previous: current.pinned, versionSeq: versionOf(current) };
    return { ...current, pinned };
  });
  return result.undo;
}

/** Takes the optimistic pin back, unless a live change came meanwhile (its version is higher: it is the truth). */
export function undoPin(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  undo: { previous: MessagePin | null; versionSeq: number },
): void {
  changeMessage(queryClient, orgId, conversationId, messageId, (current) =>
    versionOf(current) === undo.versionSeq ? { ...current, pinned: undo.previous } : undefined,
  );
}

/**
 * A live change of a message's reactions: the whole summary replaces the cached one, unless the event is not newer
 * than the cache's version (or the message is a tombstone or not loaded). `reactedByMe` is not in the event: each
 * emoji keeps what this client knows of the person's own reaction, and one it has not seen is not theirs.
 */
export function applyReactionsChanged(
  queryClient: QueryClient,
  event: ReactionsChanged,
  ownAccountId?: string,
): void {
  changeMessage(queryClient, event.orgId, cacheOf(event), event.messageId, (current) => {
    if (event.versionSeq <= versionOf(current) || current.deletedAt) return undefined;
    const mine = new Set(current.reactions?.filter((reaction) => reaction.reactedByMe).map((r) => r.emoji));
    return {
      ...current,
      versionSeq: event.versionSeq,
      reactions: event.reactions.map(({ emoji, count, sample }) => ({
        emoji,
        count,
        sample,
        // The sample (the three earliest) can show my reaction made on another device; it cannot show its absence.
        reactedByMe: (ownAccountId !== undefined && sample.includes(ownAccountId)) || mine.has(emoji),
      })),
    };
  });
}

/** The summary after the person reacted (`on`) or took the reaction back; the same array when nothing changes. */
function toggled(
  reactions: readonly ReactionSummary[],
  emoji: string,
  on: boolean,
  ownAccountId: string,
): ReactionSummary[] | undefined {
  const at = reactions.findIndex((reaction) => reaction.emoji === emoji);
  const current = reactions[at];
  if (current?.reactedByMe === on) return undefined;
  if (on) {
    if (!current) return [...reactions, { emoji, count: 1, reactedByMe: true, sample: [ownAccountId] }];
    const sample = current.sample.length < 3 ? [...current.sample, ownAccountId] : current.sample;
    return reactions.with(at, { ...current, count: current.count + 1, reactedByMe: true, sample });
  }

  if (!current) return undefined;
  if (current.count <= 1) return reactions.filter((_, index) => index !== at);
  const sample = current.sample.filter((id) => id !== ownAccountId);
  return reactions.with(at, { ...current, count: current.count - 1, reactedByMe: false, sample });
}

/** Whether the person has reacted with this emoji according to the cache; undefined when the message is not loaded. */
export function reactionStateOf(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  emoji: string,
): boolean | undefined {
  const reactions = findMessage(queryClient, orgId, conversationId, messageId)?.reactions;
  return reactions?.some((reaction) => reaction.emoji === emoji && reaction.reactedByMe);
}

/**
 * Shows the person's reaction (or its removal) before the server has answered. Keeps the message's version, so the
 * live event of the change (a higher one) still applies. Returns whether anything changed; to undo, call it again
 * with the opposite `on` rather than putting back a copy, which could overwrite a live change that came meanwhile.
 */
export function reactOptimistically(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  emoji: string,
  on: boolean,
  ownAccountId: string,
): boolean {
  return changeMessage(queryClient, orgId, conversationId, messageId, (current) => {
    if (current.deletedAt || !current.reactions) return undefined;
    const reactions = toggled(current.reactions, emoji, on, ownAccountId);
    return reactions ? { ...current, reactions } : undefined;
  });
}

/**
 * Shows a message as deleted before the server has answered. The tombstone keeps the message's own version, so the
 * live event of the delete (a higher one) still applies. Returns the message that was replaced, to put back if the
 * delete is refused.
 */
export function deleteMessageOptimistically(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
  now: () => Date = () => new Date(),
): Message | undefined {
  const result: { original?: Message } = {};
  changeMessage(queryClient, orgId, conversationId, messageId, (current) => {
    if (current.deletedAt) return undefined;
    result.original = current;
    return tombstoneOf(current, versionOf(current), now().toISOString());
  });
  if (result.original) changeQuotes(queryClient, orgId, conversationId, messageId, deletedQuote);
  return result.original;
}

/** Puts back what an optimistic delete replaced, unless the message has changed again since. */
export function restoreMessage(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  original: Message,
): void {
  const restored = changeMessage(queryClient, orgId, conversationId, original.id, (current) =>
    current.deletedAt && versionOf(current) === versionOf(original) ? original : undefined,
  );
  // The replies' quotes were turned into deleted ones with it: they show the original again.
  if (restored) {
    changeQuotes(queryClient, orgId, conversationId, original.id, (quote) =>
      quote.deleted
        ? {
            messageId: original.id,
            deleted: false,
            authorAccountId: original.authorAccountId,
            text: truncateQuote(original.text),
          }
        : undefined,
    );
  }
}

/**
 * A root message's thread changed (a reply was posted): its summary is replaced, unless the event is not newer than
 * the version the cache has (or the root is not loaded). The root's version moves with it.
 */
export function applyThreadSummaryChanged(queryClient: QueryClient, event: ThreadSummaryChanged): void {
  changeMessage(queryClient, event.orgId, event.conversationId, event.rootMessageId, (current) =>
    event.versionSeq > versionOf(current)
      ? {
          ...current,
          versionSeq: event.versionSeq,
          // The event does not say whether the reader follows: that stays as it was.
          thread: {
            ...current.thread,
            threadId: event.threadId,
            replyCount: event.replyCount,
            lastReplyAt: event.lastReplyAt,
          },
        }
      : undefined,
  );
}

/** The change number the cache holds for a message (0 when it is not loaded): read before a request that may change it. */
export function cachedVersion(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  messageId: string,
): number {
  const found = findMessage(queryClient, orgId, conversationId, messageId);
  return found ? versionOf(found) : 0;
}

/**
 * The person's own new reply (a 201) shows on its root at once: the thread appears with one reply, or an existing one
 * counts one more and moves its latest reply time, and the person follows it (a reply follows again after an unfollow).
 * The root's version stays, so `ThreadSummaryChanged` still applies and sets the exact values; and when that event
 * came first (the root's version is not `versionBefore` any more) the count is left alone, so it never counts twice or
 * goes back.
 */
export function noteReplyPosted(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  rootId: string,
  threadId: string,
  lastReplyAt: string,
  versionBefore: number,
): void {
  changeMessage(queryClient, orgId, conversationId, rootId, (current) => {
    const thread = current.thread;
    if (!thread) {
      return { ...current, thread: { threadId, replyCount: 1, lastReplyAt, following: true } };
    }

    const counted = versionOf(current) === versionBefore;
    const follows = thread.following === undefined ? {} : { following: true };
    if (!counted && thread.following !== false) return undefined;
    return {
      ...current,
      thread: {
        ...thread,
        ...(counted ? { replyCount: thread.replyCount + 1, lastReplyAt } : {}),
        ...follows,
      },
    };
  });
}

/** The person's choice to follow a thread or not shows on its root at once (a refusal puts it back). */
export function setThreadFollowing(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  rootId: string,
  following: boolean,
): void {
  changeMessage(queryClient, orgId, conversationId, rootId, (current) =>
    current.thread && current.thread.following !== following
      ? { ...current, thread: { ...current.thread, following } }
      : undefined,
  );
}

/**
 * A channel was created: the browse list is out of date. Nobody but the creator is a member of it yet, so the
 * person's own conversations do not change.
 */
export function noteChannelCreated(queryClient: QueryClient, orgId: string): void {
  void queryClient.invalidateQueries({ queryKey: browseChannelsKey(orgId) });
}

/**
 * The person is no longer in a conversation, or may not read it any more: it leaves the sidebar's list and the list
 * of archived channels, and everything cached about it (details, members, messages) is dropped (docs/contracts/phase-2.md, "Removal").
 */
export function forgetConversation(queryClient: QueryClient, orgId: string, conversationId: string): void {
  forgetConversationThreads(queryClient, orgId, conversationId);
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    if (!data?.pages.some((page) => page.conversations.some(({ id }) => id === conversationId))) return data;
    return {
      ...data,
      pages: data.pages.map((page) => ({
        ...page,
        conversations: page.conversations.filter(({ id }) => id !== conversationId),
      })),
    };
  });
  // The archived list too: a private channel's name must not stay cached after the person lost it.
  queryClient.setQueryData<InfiniteData<ChannelPage, string | undefined>>(
    archivedConversationsKey(orgId),
    (data) => {
      if (!data?.pages.some((page) => page.channels.some(({ id }) => id === conversationId))) return data;
      return {
        ...data,
        pages: data.pages.map((page) => ({
          ...page,
          channels: page.channels.filter(({ id }) => id !== conversationId),
        })),
      };
    },
  );
  dropTabLists(queryClient, orgId, conversationId, true);
  const queryKey = conversationScopeKey(orgId, conversationId);
  void queryClient.cancelQueries({ queryKey });
  queryClient.removeQueries({ queryKey });
}

/**
 * A conversation changed (name, description, archive state, member count). The event carries the new values, so the
 * caches are corrected in place and nothing is read again, except by a view that shows the owner and the members
 * (`refetch`): the event names neither. An archived conversation leaves the sidebar's list, as the server's list
 * leaves it out; one that came back is read again.
 */
export function applyConversationUpdated(
  queryClient: QueryClient,
  event: ConversationUpdated,
  refetch: boolean,
): void {
  const { orgId, conversationId, name, description, archivedAt, memberCount } = event;
  const found = { listed: false, direct: false };
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    const current = data?.pages.flatMap((page) => page.conversations).find(({ id }) => id === conversationId);
    if (!data || !current) return data;
    found.listed = true;
    // A direct message that got a name was converted into a private channel (by another member): its kind and its
    // place in the sidebar change, which the event does not carry, so both are read again below.
    found.direct = current.kind === 'dm' || current.kind === 'group_dm';
    if (archivedAt === null && (name === null || name === current.name)) return data;
    return {
      ...data,
      pages: data.pages.map((page) => ({
        ...page,
        conversations:
          archivedAt === null
            ? page.conversations.map((item) =>
                item.id === conversationId && name !== null ? { ...item, name } : item,
              )
            : page.conversations.filter(({ id }) => id !== conversationId),
      })),
    };
  });
  if (found.direct && name !== null) {
    void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
    void queryClient.invalidateQueries({ queryKey: conversationKey(orgId, conversationId) });
  }
  if (!found.listed && archivedAt === null) {
    void queryClient.invalidateQueries({ queryKey: conversationsKey(orgId) });
  }

  // Read again only where the archived channels are on screen.
  void queryClient.invalidateQueries({ queryKey: archivedConversationsKey(orgId) });

  queryClient.setQueryData<ConversationDetail>(
    conversationKey(orgId, conversationId),
    (detail) => detail && { ...detail, name, description, archivedAt, memberCount },
  );
  void queryClient.invalidateQueries({
    queryKey: conversationKey(orgId, conversationId),
    refetchType: refetch ? 'active' : 'none',
  });
  void queryClient.invalidateQueries({ queryKey: conversationMembersKey(orgId, conversationId) });
}

/**
 * Fills the gap after a reconnect (or a long time in the background): reads `after={lastSeenSeq}` until `next` is
 * null, at most `MAX_CATCH_UP_PAGES` pages; beyond that, or without a known position, the channel is reset to its
 * newest page. A detached view is read again in place instead. Never throws: a failed read leaves the cache as it was
 * and returns false.
 */
export async function catchUpChannel(
  api: MessagingApi,
  queryClient: QueryClient,
  orgId: string,
  channelId: string,
  signal?: AbortSignal,
): Promise<boolean> {
  const queryKey = messagesKey(orgId, channelId);
  const data = queryClient.getQueryData<MessagePages>(queryKey);
  if (!data) return true; // Not loaded: opening the channel reads it.
  try {
    // A detached view (a window in the history) has no gap at its end to fill: it is read again where it is, so the
    // person is not taken away from what they are reading; going back to the newest messages reads those.
    if (data.pageParams[0] !== undefined) {
      await queryClient.invalidateQueries({ queryKey });
      return true;
    }
    let cursor = lastSeenSeq(orgId, channelId);
    // Every cursor carries the epoch of the pages it comes from (ADR 0011).
    let epoch = data.pages[0]?.epoch;
    if (cursor === undefined) {
      await queryClient.resetQueries({ queryKey });
      return true;
    }
    // A fetch already running could return a page without what this finds, and replace it.
    await queryClient.cancelQueries({ queryKey });
    for (let page = 0; page < MAX_CATCH_UP_PAGES; page += 1) {
      const result = await api.listMessages(
        orgId,
        channelId,
        epoch === undefined ? { after: cursor } : { after: cursor, epoch },
        signal,
      );
      epoch = result.epoch ?? epoch;
      // Pages are newest first; apply oldest first so each one lands at the head.
      if (signal?.aborted) return false;
      for (const message of result.messages.toReversed())
        applyLiveMessage(queryClient, orgId, channelId, message);
      // Only a read of the server moves the position: a live event may follow a dropped one.
      const newest = result.messages[0];
      if (newest) rememberSeq(orgId, channelId, newest.seq);
      if (result.next === null) return true;
      if (result.next <= cursor) break;
      cursor = result.next;
    }
    if (signal?.aborted) return false;
    await queryClient.resetQueries({ queryKey });
    return true;
  } catch {
    return false;
  }
}

/** Copies whose link was asked for once; the oldest are forgotten, so the set stays small. */
const MAX_LINK_REQUESTS = 200;
const linkRequested = new Set<string>();

/**
 * A live copy of a message from a private channel or a direct message has no link to its original. The reader may be
 * able to read the original, so the copy is read again once (the one message, `around` it with a limit of 1) and takes
 * the link of the answer. Once per copy: a failure or an answer without a link is not asked again, and nothing loops.
 */
export async function refreshForwardLink(
  api: MessagingApi,
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  message: Message,
): Promise<void> {
  const forward = message.forward;
  if (!forward || forward.deleted || forward.originalMessageId || forward.source.kind === 'public_channel')
    return;
  const key = `${orgId}/${message.id}`;
  if (linkRequested.has(key)) return;
  if (linkRequested.size >= MAX_LINK_REQUESTS) {
    const oldest = linkRequested.values().next();
    if (!oldest.done) linkRequested.delete(oldest.value);
  }
  linkRequested.add(key);
  try {
    const page = await api.listMessages(orgId, conversationId, { around: message.id, limit: 1 });
    const fresh = page.messages.find(({ id }) => id === message.id)?.forward;
    if (fresh) applyForwardLink(queryClient, orgId, conversationId, message.id, fresh);
  } catch {
    // A hint that did not come: the next read of the conversation carries the link.
  }
}
