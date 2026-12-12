import { useCallback, useLayoutEffect, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import { applyLiveMessage, cachedVersion, catchUpChannel, noteReplyPosted } from './live-cache';
import { advanceOwnPosition } from './read-state';
import { messagesKey } from './queries';
import type { Message, MessageQuote, MessagingApi } from './api';
import type { Block } from './rich-text/blocks';
import type { Attachment } from './attachments/types';

/**
 * A message the person sent that is not in a fetched page yet. `confirmed` ones have the server's message and stay
 * until a fetched page contains it, so a refetch that started before the answer cannot make it vanish.
 */
export type PendingMessage = {
  /** Chosen once per message: a retry sends the same id, so the server never stores a message twice. */
  clientMessageId: string;
  text: string;
  /** The rich text blocks, when the message was written in the rich text composer. */
  blocks?: Block[] | undefined;
  /** The ready files the message carries (Phase 2 step 22); the send names their ids, and a retry names the same ones. */
  attachments?: Attachment[] | undefined;
  /** The quote of the message this one replies to, as it was when the person sent it (drawn until the server answers). */
  replyTo?: MessageQuote | undefined;
  createdAt: string;
  status: 'sending' | 'failed' | 'confirmed';
  /** The error code of a failed send. */
  code?: string | undefined;
  /** The server's `reason` token of a refused message (`messaging.message_invalid`, `messaging.mention_invalid`). */
  reason?: string | undefined;
  /** The server's message, once confirmed. */
  message?: Message | undefined;
  /**
   * Set on a reply in a thread (it is kept under the root's id, not a conversation's): where to send it. The first
   * reply of a root has no thread yet; the server's answer names it.
   */
  thread?: { conversationId: string; rootId: string; alsoSendToChannel: boolean } | undefined;
};

type ByChannel = Readonly<Record<string, readonly PendingMessage[]>>;

const NONE: readonly PendingMessage[] = [];

/** Deleted originals remembered so that a reply started before the delete is known; the oldest go first. */
const MAX_DELETED_ORIGINALS = 1000;

const DELETED_REASONS: ReadonlySet<string> = new Set(['reply.deleted', 'reply.not_found']);

/** The quote of a deleted original: its id only, with no author and no text. */
const deletedQuote = (messageId: string): MessageQuote => ({ messageId, deleted: true });

/** The item with the quote of this original (its own and its confirmed message's) turned into a deleted one. */
function withDeletedOriginal(item: PendingMessage, messageId: string): PendingMessage {
  const own = item.replyTo?.messageId === messageId && !item.replyTo.deleted;
  const confirmed = item.message?.replyTo?.messageId === messageId && !item.message.replyTo.deleted;
  if (!own && !confirmed) return item;
  return {
    ...item,
    ...(own ? { replyTo: deletedQuote(messageId) } : {}),
    ...(confirmed && item.message ? { message: { ...item.message, replyTo: deletedQuote(messageId) } } : {}),
  };
}

/** Optimistic sending for one organization: pending messages per channel, replaced by the server's message. */
export function usePendingMessages(api: MessagingApi, orgId: string) {
  const queryClient = useQueryClient();
  const [byChannel, setByChannel] = useState<ByChannel>({});
  // Read by callbacks that must stay stable and must see the latest state.
  const latest = useRef(byChannel);
  useLayoutEffect(() => {
    latest.current = byChannel;
  });
  // Sends in flight, so a second click cannot post the same message twice before the state shows it.
  const inFlight = useRef(new Set<string>());
  // Originals known to be deleted: a send that still quotes one carries no author or text of it.
  const deletedOriginals = useRef(new Set<string>());

  const update = useCallback(
    (channelId: string, change: (list: readonly PendingMessage[]) => readonly PendingMessage[]) => {
      setByChannel((current) => {
        const list = change(current[channelId] ?? NONE);
        return list === (current[channelId] ?? NONE) ? current : { ...current, [channelId]: list };
      });
    },
    [],
  );

  const deliver = useCallback(
    async (channelId: string, pending: PendingMessage) => {
      if (inFlight.current.has(pending.clientMessageId)) return;
      inFlight.current.add(pending.clientMessageId);
      const patch = (change: Partial<PendingMessage>) => {
        update(channelId, (list) =>
          list.map((item) =>
            item.clientMessageId === pending.clientMessageId ? { ...item, ...change } : item,
          ),
        );
      };
      patch({ status: 'sending', code: undefined, reason: undefined });
      try {
        if (pending.thread) {
          const { conversationId, rootId, alsoSendToChannel } = pending.thread;
          const versionBefore = cachedVersion(queryClient, orgId, conversationId, rootId);
          const sent = await api.reply(orgId, conversationId, rootId, {
            clientMessageId: pending.clientMessageId,
            text: pending.text,
            ...(pending.blocks ? { blocks: pending.blocks } : {}),
            ...(pending.attachments?.length
              ? { attachments: pending.attachments.map((file) => file.fileId) }
              : {}),
            ...(alsoSendToChannel ? { alsoSendToChannel: true } : {}),
          });
          const threadKey = messagesKey(orgId, sent.threadId);
          await queryClient.cancelQueries({ queryKey: threadKey });
          applyLiveMessage(queryClient, orgId, sent.threadId, sent.message);
          // A repeat (200) of a reply already counted changes nothing on the root.
          if (sent.created) {
            noteReplyPosted(
              queryClient,
              orgId,
              conversationId,
              rootId,
              sent.threadId,
              sent.message.createdAt,
              versionBefore,
            );
          }
          // Sent before the thread's first page arrived (or before it was known): it is read when the panel needs it.
          if (!queryClient.getQueryData(threadKey))
            void queryClient.invalidateQueries({ queryKey: threadKey });
          // The reference row of "also send to channel" comes with the live event; reading what is new covers a
          // connection that is down (one read after the newest message the channel's view has seen).
          if (alsoSendToChannel) void catchUpChannel(api, queryClient, orgId, conversationId);
          patch({ status: 'confirmed', message: sent.message });
          return;
        }
        const message = await api.sendMessage(orgId, channelId, {
          clientMessageId: pending.clientMessageId,
          text: pending.text,
          ...(pending.blocks ? { blocks: pending.blocks } : {}),
          ...(pending.replyTo ? { replyToMessageId: pending.replyTo.messageId } : {}),
          ...(pending.attachments?.length
            ? { attachments: pending.attachments.map((file) => file.fileId) }
            : {}),
        });
        // A fetch that started before the answer could return a page without the message and overwrite it.
        await queryClient.cancelQueries({ queryKey: messagesKey(orgId, channelId) });
        applyLiveMessage(queryClient, orgId, channelId, message);
        // The server moved the sender's read position to the message (no version change): so does the list.
        advanceOwnPosition(queryClient, orgId, channelId, message.seq, message.authorAccountId);
        // Sent before the first page arrived: the cancel left that load unfinished, so load it again.
        if (!queryClient.getQueryData(messagesKey(orgId, channelId))) {
          void queryClient.invalidateQueries({ queryKey: messagesKey(orgId, channelId) });
        }
        patch({ status: 'confirmed', message });
      } catch (error) {
        const reason = error instanceof ApiError ? error.reason : undefined;
        patch({
          status: 'failed',
          code: error instanceof ApiError ? error.code : 'client.failed',
          reason,
          // The original is gone: the row must not keep its author and text.
          ...(pending.replyTo &&
          error instanceof ApiError &&
          error.code === 'messaging.reply_invalid' &&
          reason !== undefined &&
          DELETED_REASONS.has(reason)
            ? { replyTo: deletedQuote(pending.replyTo.messageId) }
            : {}),
        });
      } finally {
        inFlight.current.delete(pending.clientMessageId);
      }
    },
    [api, orgId, queryClient, update],
  );

  /** `text` is already normalized (the plain text derived from `blocks`, when there are blocks). */
  const send = useCallback(
    (
      channelId: string,
      text: string,
      blocks?: Block[],
      replyTo?: MessageQuote,
      attachments?: Attachment[],
    ) => {
      const known = replyTo !== undefined && deletedOriginals.current.has(replyTo.messageId);
      const pending: PendingMessage = {
        clientMessageId: crypto.randomUUID(),
        text,
        blocks,
        attachments: attachments?.length ? attachments : undefined,
        replyTo: known ? deletedQuote(replyTo.messageId) : replyTo,
        createdAt: new Date().toISOString(),
        status: 'sending',
      };
      update(channelId, (list) => [...list, pending]);
      void deliver(channelId, pending);
    },
    [deliver, update],
  );

  /**
   * Sends a reply in the thread of a root message. Its unsent and just-sent replies are kept under the root's id (the
   * list key), whether or not the thread exists yet. `text` is already normalized, as for `send`.
   */
  const sendReply = useCallback(
    (
      conversationId: string,
      rootId: string,
      text: string,
      blocks: Block[] | undefined,
      alsoSendToChannel: boolean,
      attachments?: Attachment[],
    ) => {
      const pending: PendingMessage = {
        clientMessageId: crypto.randomUUID(),
        text,
        blocks,
        attachments: attachments?.length ? attachments : undefined,
        createdAt: new Date().toISOString(),
        status: 'sending',
        thread: { conversationId, rootId, alsoSendToChannel },
      };
      update(rootId, (list) => [...list, pending]);
      void deliver(rootId, pending);
    },
    [deliver, update],
  );

  const retry = useCallback(
    (channelId: string, clientMessageId: string) => {
      const pending = latest.current[channelId]?.find((item) => item.clientMessageId === clientMessageId);
      if (pending?.status === 'failed') void deliver(channelId, pending);
    },
    [deliver],
  );

  const discard = useCallback(
    (channelId: string, clientMessageId: string) => {
      // A message that was refused or given up keeps no files: the uploads were never attached, so they are deleted now
      // (best effort; the server also deletes unattached uploads after a day).
      const dropped = latest.current[channelId]?.find((item) => item.clientMessageId === clientMessageId);
      const files = api.files;
      if (dropped?.status === 'failed' && files) {
        for (const file of dropped.attachments ?? [])
          void files.remove(orgId, file.fileId).catch(() => undefined);
      }
      update(channelId, (list) => list.filter((item) => item.clientMessageId !== clientMessageId));
    },
    [api, orgId, update],
  );

  /** Drops confirmed messages that a fetched page now contains. */
  const prune = useCallback(
    (channelId: string, fetchedIds: ReadonlySet<string>) => {
      update(channelId, (list) => {
        const kept = list.filter((item) => !(item.message && fetchedIds.has(item.message.id)));
        return kept.length === list.length ? list : kept;
      });
    },
    [update],
  );

  /**
   * A message was deleted: the quotes of unsent and just-sent replies to it (in any channel; ids are unique) lose its
   * author and text, as the cached replies do.
   */
  const markOriginalDeleted = useCallback((messageId: string) => {
    const deleted = deletedOriginals.current;
    deleted.delete(messageId);
    deleted.add(messageId);
    if (deleted.size > MAX_DELETED_ORIGINALS) {
      const oldest = deleted.values().next();
      if (!oldest.done) deleted.delete(oldest.value);
    }
    setByChannel((current) => {
      let changed = false;
      const next: Record<string, readonly PendingMessage[]> = {};
      for (const [channelId, list] of Object.entries(current)) {
        const mapped = list.map((item) => withDeletedOriginal(item, messageId));
        const same = mapped.every((item, index) => item === list[index]);
        if (!same) changed = true;
        next[channelId] = same ? list : mapped;
      }
      return changed ? next : current;
    });
  }, []);

  const forChannel = useCallback((channelId: string) => byChannel[channelId] ?? NONE, [byChannel]);

  return { forChannel, send, sendReply, retry, discard, prune, markOriginalDeleted };
}
