import type { QueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import { ApiError } from '@/shared/http';
import type { Message, MessagingApi } from '../api';
import { applyChangedMessage, catchUpChannel, MAX_CATCH_UP_PAGES } from '../live-cache';
import {
  conversationsKey,
  isDetached,
  messagesKey,
  type ConversationPages,
  type MessagePages,
} from '../queries';
import { floorOf, hasLink, knownFloor, setFloor } from '../plan-limits/floors';
import { rememberSeq } from '../seq-memory';
import { sectionsKey } from '../sidebar/sidebar-cache';
import type { SidebarSection } from '../sidebar/types';
import {
  purgeConversationFrom,
  readList,
  readMeta,
  readSectionsKv,
  updateMeta,
  writeList,
  writeSectionsKv,
  type SyncStore,
} from './cache';

// The two-way glue between the query cache (what is on screen) and the device cache: what a start or a switch
// draws first, what is written back, and the catch-up of what was drawn from disk.

type Scope = { queryClient: QueryClient; store: SyncStore; scope: string; orgId: string };

/** The sidebar from the device cache, unless the query cache has the list already (the read came first). */
export async function seedList({ queryClient, store, scope, orgId }: Scope): Promise<boolean> {
  const key = conversationsKey(orgId);
  if (queryClient.getQueryData(key)) return false;
  const list = await readList(store, scope);
  // An incomplete list has no way to load the rest, so only a complete one is drawn.
  if (!list?.complete || list.conversations.length === 0 || queryClient.getQueryData(key)) return false;
  queryClient.setQueryData<ConversationPages>(key, {
    pages: [{ conversations: list.conversations, next: null, epoch: list.epoch }],
    pageParams: [undefined],
  });
  return true;
}

/** The sidebar's sections from the device cache, unless the query cache has them already; marked stale, so they are read again. */
export async function seedSections({ queryClient, store, scope, orgId }: Scope): Promise<boolean> {
  const key = sectionsKey(orgId);
  if (queryClient.getQueryData(key)) return false;
  const sections = await readSectionsKv(store, scope);
  if (!sections || queryClient.getQueryData(key)) return false;
  queryClient.setQueryData<SidebarSection[]>(key, sections, { updatedAt: 0 });
  return true;
}

/**
 * A conversation's newest cached messages into the query cache, unless it has some already. The view then has what
 * it can show at once; `catchUpCached` brings it up to date. Returns the messages it seeded (newest first), if any.
 */
export async function seedMessages(
  { queryClient, store, scope, orgId }: Scope,
  conversationId: string,
): Promise<Message[] | undefined> {
  const key = messagesKey(orgId, conversationId);
  if (queryClient.getQueryData(key)) return undefined;
  const [stored, cursors] = await Promise.all([
    store.getMessages(scope, conversationId),
    store.getCursors(scope),
  ]);
  // What the plan hid at the last sync is not drawn, even if it is still on disk (the next sync deletes it).
  const floor = config.planLimitsEnabled
    ? ((await readMeta(store, scope))[conversationId]?.boundarySeq ?? 0)
    : 0;
  if (floor > 0) setFloor(orgId, conversationId, floor);
  const cached = floor > 0 ? stored?.filter((message) => message.seq >= floor) : stored;
  if (!cached || cached.length === 0 || cursors.epoch === undefined || queryClient.getQueryData(key))
    return undefined;
  const newestFirst = cached.toReversed();
  const oldest = newestFirst.at(-1)?.seq ?? 0;
  queryClient.setQueryData<MessagePages>(key, {
    pages: [{ messages: newestFirst, next: oldest > 1 ? oldest : null, epoch: cursors.epoch }],
    pageParams: [undefined],
  });
  // The position the catch-up reads from; only the server's answers move it on.
  rememberSeq(orgId, conversationId, newestFirst[0]?.seq ?? 0);
  return newestFirst;
}

export type CatchUpResult = 'done' | 'gone' | 'resync' | 'failed';

/**
 * Brings the messages drawn from disk up to date: everything changed since (`changed_after`, with the epoch: edits
 * and deletes as well as new messages), then what is newer than the newest one held. A conversation the server no
 * longer shows the person answers `gone`; a different epoch answers `resync` and the view starts over.
 */
export async function catchUpCached(
  { queryClient, store, scope, orgId }: Scope,
  api: MessagingApi,
  conversationId: string,
  signal?: AbortSignal,
): Promise<CatchUpResult> {
  const key = messagesKey(orgId, conversationId);
  const data = queryClient.getQueryData<MessagePages>(key);
  const epoch = (await store.getCursors(scope)).epoch ?? data?.pages[0]?.epoch;
  if (!data || isDetached(data) || epoch === undefined) return 'failed';
  try {
    // A read that is under way could come back without what this finds, and replace it.
    await queryClient.cancelQueries({ queryKey: key });
    const held = data.pages.flatMap((page) => page.messages);
    let changedAfter = held.reduce((most, { seq, versionSeq }) => Math.max(most, versionSeq ?? seq), 0);
    const oldest = held.reduce((least, { seq }) => Math.min(least, seq), Number.MAX_SAFE_INTEGER);
    for (let page = 0; page < MAX_CATCH_UP_PAGES; page += 1) {
      const changed = await api.listChanged(orgId, conversationId, changedAfter, epoch, signal);
      if (signal?.aborted) return 'failed';
      for (const message of changed.messages) {
        applyChangedMessage(queryClient, orgId, conversationId, message, oldest);
      }

      if (changed.next === null) break;
      if (changed.next <= changedAfter) break;
      changedAfter = changed.next;
      if (page === MAX_CATCH_UP_PAGES - 1) {
        // Too much changed to walk: the newest messages are read again.
        await queryClient.resetQueries({ queryKey: key });
        return 'done';
      }
    }

    await catchUpChannel(api, queryClient, orgId, conversationId, signal);
    return 'done';
  } catch (error) {
    if (error instanceof ApiError) {
      if (error.status === 403 || error.status === 404) return 'gone';
      if (error.code === 'messaging.resync_required') {
        // The numbers held are of another epoch: nothing of this view is trusted.
        await queryClient.resetQueries({ queryKey: key });
        return 'resync';
      }
    }

    return 'failed';
  }
}

/** Marks the conversation's cached messages as current to the change number last heard of it. */
export async function markSynced(store: SyncStore, scope: string, conversationId: string): Promise<void> {
  await updateMeta(store, scope, (meta) => {
    const entry = meta[conversationId];
    if (!entry || entry.synced === entry.changeSeq) return meta;
    return { ...meta, [conversationId]: { ...entry, synced: entry.changeSeq } };
  });
}

const newestFirstOf = (data: MessagePages) => data.pages.flatMap((page) => page.messages);

/**
 * Writes what the query cache holds back to the device cache: the conversation list, and the loaded newest messages of
 * each conversation in it. One write at a time per target, and a change that comes while one runs makes one more write
 * of the then current state, so the disk follows the screen without a timer and without a write per event queued up.
 */
export function watchAndPersist({ queryClient, store, scope, orgId }: Scope): {
  stop: () => void;
  /** Messages that were read from disk into the view: they are on disk already. */
  seeded: (conversationId: string, newestFirst: readonly Message[]) => void;
  /** The conversation's device page was emptied: what was written of it is not on disk any more, so the next write is a whole one. */
  forget: (conversationId: string) => void;
} {
  const listKey = conversationsKey(orgId);
  const writes = new Map<string, { again: boolean }>();
  /** The seq range last written for a conversation: a view that does not reach it would leave a hole, so it replaces. */
  const written = new Map<string, { min: number; max: number }>();
  /** The message objects already written, so only what changed is written again. */
  const saved = new Map<string, WeakSet<Message>>();
  /** Bumped when a conversation's device page is emptied: a write that was already running must not leave its content. */
  const generations = new Map<string, number>();
  const generationOf = (conversationId: string) => generations.get(conversationId) ?? 0;
  let stoppedFlag = false;
  const isStopped = () => stoppedFlag;

  const single = (target: string, write: () => Promise<void>) => {
    const running = writes.get(target);
    if (running) {
      running.again = true;
      return;
    }

    const state = { again: false };
    const wantsAgain = () => state.again;
    writes.set(target, state);
    void (async () => {
      try {
        do {
          state.again = false;
          if (!isStopped()) await write();
        } while (wantsAgain() && !isStopped());
      } finally {
        writes.delete(target);
      }
    })();
  };

  const persistList = () => {
    const data = queryClient.getQueryData<ConversationPages>(listKey);
    if (!data) return;
    const conversations = data.pages.flatMap((page) => page.conversations);
    const complete = data.pages.at(-1)?.next === null;
    const epoch = data.pages.find((page) => page.epoch !== undefined)?.epoch;
    single('list', async () => {
      await writeList(store, scope, { conversations, complete, epoch });
    });
  };

  const persistMessages = (conversationId: string) => {
    single(conversationId, async () => {
      const data = queryClient.getQueryData<MessagePages>(messagesKey(orgId, conversationId));
      const isListed = () =>
        queryClient
          .getQueryData<ConversationPages>(listKey)
          ?.pages.some((page) => page.conversations.some(({ id }) => id === conversationId)) === true;
      const listed = isListed();
      // Only conversations of the list (never a thread), only the view of the newest messages, and only a page with
      // an epoch: its seqs belong to one.
      if (!data || !listed || isDetached(data) || data.pages[0]?.epoch === undefined) return;
      // The seqs of a page belong to its epoch: they are written only where the cache holds the same one.
      if ((await store.getCursors(scope)).epoch !== data.pages[0].epoch) return;
      // The sync has not said what the plan hides here (or forgot): nothing is written until it does.
      if (config.planLimitsEnabled && knownFloor(orgId, conversationId) === undefined) return;
      const floor = floorOf(orgId, conversationId);
      const messages =
        floor > 0 ? newestFirstOf(data).filter((message) => message.seq >= floor) : newestFirstOf(data);
      const newest = messages[0];
      const oldest = messages.at(-1);
      if (!newest || !oldest) return;
      const generation = generationOf(conversationId);
      const last = written.get(conversationId);
      const seen = saved.get(conversationId) ?? new WeakSet<Message>();
      saved.set(conversationId, seen);
      const changed = messages.filter((message) => !seen.has(message));
      if (changed.length === 0 && last) return;
      if (last && oldest.seq <= last.max) {
        await store.mergeMessages(scope, conversationId, changed);
        written.set(conversationId, {
          min: Math.min(last.min, oldest.seq),
          max: Math.max(last.max, newest.seq),
        });
      } else {
        await store.putPage(scope, conversationId, messages);
        written.set(conversationId, { min: oldest.seq, max: newest.seq });
      }

      // The page was emptied while this was being written (a copy it holds may be hidden now): empty it again, and
      // remember nothing of this write.
      if (generationOf(conversationId) !== generation) {
        await store.putPage(scope, conversationId, []);
        written.delete(conversationId);
        saved.delete(conversationId);
        return;
      }

      // Access ended while this was being written (the list no longer has it), or the epoch moved: nothing of it
      // stays.
      if (!isListed() || (await store.getCursors(scope)).epoch !== data.pages[0].epoch) {
        written.delete(conversationId);
        saved.delete(conversationId);
        await purgeConversationFrom(store, scope, conversationId);
        return;
      }

      for (const message of changed) seen.add(message);
      // A new conversation: its numbers are the ones heard last; a change after them is not in what was written.
      const links = config.planLimitsEnabled && changed.some(hasLink);
      await updateMeta(store, scope, (meta) => {
        const entry = meta[conversationId];
        // A message that quotes or copies another: a boundary move may make it show a hidden one.
        if (entry)
          return links && entry.links !== true
            ? { ...meta, [conversationId]: { ...entry, links: true } }
            : meta;
        // Checked again when the entry is written: a purge in between must not get its entry back.
        return isListed()
          ? {
              ...meta,
              [conversationId]: {
                changeSeq: 0,
                lastMessageSeq: 0,
                synced: 0,
                ...(config.planLimitsEnabled ? { links } : {}),
              },
            }
          : meta;
      });

      // The boundary moved while this was being written, or before its bookkeeping existed (a sync that found no entry
      // read no device page): the sync set the floor before it looked, so this check, which comes after the write and
      // after the entry, sees it; a write that finished before the sync read the device was cut by the sync.
      const nowFloor = floorOf(orgId, conversationId);
      if (nowFloor > floor) {
        await store.putPage(
          scope,
          conversationId,
          messages.filter((message) => message.seq >= nowFloor),
        );
        written.delete(conversationId);
        saved.delete(conversationId);
      }
    });
  };

  const persistSections = () => {
    const sections = queryClient.getQueryData<SidebarSection[]>(sectionsKey(orgId));
    if (!sections) return;
    single('sections', async () => {
      await writeSectionsKv(store, scope, sections);
    });
  };

  const unsubscribe = queryClient.getQueryCache().subscribe((event) => {
    if (event.type !== 'updated' || event.action.type !== 'success') return;
    const key = event.query.queryKey as readonly unknown[];
    if (key[0] === 'orgs' && key[1] === orgId && key[2] === 'sidebar' && key[3] === 'sections') {
      persistSections();
      return;
    }
    if (key[0] !== 'orgs' || key[1] !== orgId || key[2] !== 'conversations') return;
    if (key.length === 4 && key[3] === 'list') persistList();
    else if (key.length === 5 && key[4] === 'messages' && typeof key[3] === 'string') persistMessages(key[3]);
  });

  return {
    stop: () => {
      stoppedFlag = true;
      unsubscribe();
    },
    forget: (conversationId) => {
      generations.set(conversationId, generationOf(conversationId) + 1);
      written.delete(conversationId);
      saved.delete(conversationId);
    },
    seeded: (conversationId, newestFirst) => {
      const newest = newestFirst[0];
      const oldest = newestFirst.at(-1);
      if (!newest || !oldest) return;
      written.set(conversationId, { min: oldest.seq, max: newest.seq });
      saved.set(conversationId, new WeakSet(newestFirst));
    },
  };
}
