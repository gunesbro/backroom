import { createLocalStore, type LocalStore, type LocalStoreOptions } from '@backroom/local-store';
import type { Channel, Message } from '../api';

// The device cache of one account (docs/contracts/phase-2.md, "Client details (step 15)"): one database per account,
// one scope per organization of a cell. It holds the epoch and the sync cursor, the conversation list, a little
// bookkeeping per conversation and the newest messages of the conversations that were opened.

/** The newest messages kept per conversation. */
export const MAX_MESSAGES_PER_CONVERSATION = 1000;
/** The whole cache, as the serialized size; a smaller share of the browser's quota wins. */
export const MAX_CACHE_BYTES = 200 * 1024 * 1024;
/** Conversations whose messages are kept; the least recently opened go first. */
export const MAX_CACHED_CONVERSATIONS = 500;
/** The largest key-value entry (the list, the bookkeeping): 10,000 memberships fit. */
export const MAX_ENTRY_BYTES = 4 * 1024 * 1024;
/** Never below this, whatever the quota says. */
const MIN_CACHE_BYTES = 8 * 1024 * 1024;

export type SyncStore = LocalStore<Message>;

/** The scope of one organization: its cursor and its conversations are separate from every other organization's. */
export const scopeOf = (cellId: string, orgId: string) => `${cellId}/${orgId}`;

/** What is kept of the conversation list. `complete`: every page of the list was loaded when it was written. */
export type CachedList = { conversations: Channel[]; complete: boolean; epoch?: string | undefined };

/** What is known of one conversation: its numbers at the last sync, and the change number its cached messages are current to. */
export type ConversationMeta = { changeSeq: number; lastMessageSeq: number; synced?: number | undefined };
export type MetaMap = Record<string, ConversationMeta>;

const LIST_KEY = 'list';
const META_KEY = 'meta';

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

export async function readList(store: SyncStore, scope: string): Promise<CachedList | undefined> {
  const value = await store.getKv(scope, LIST_KEY);
  if (!isRecord(value) || !Array.isArray(value.conversations)) return undefined;
  const conversations = value.conversations.filter(
    (item): item is Channel => isRecord(item) && typeof item.id === 'string' && typeof item.name === 'string',
  );
  return {
    conversations,
    complete: value.complete === true,
    epoch: typeof value.epoch === 'string' ? value.epoch : undefined,
  };
}

export function writeList(store: SyncStore, scope: string, list: CachedList): Promise<boolean> {
  return store.setKv(scope, LIST_KEY, list);
}

export async function readMeta(store: SyncStore, scope: string): Promise<MetaMap> {
  const value = await store.getKv(scope, META_KEY);
  if (!isRecord(value)) return {};
  const meta: MetaMap = {};
  for (const [id, entry] of Object.entries(value)) {
    if (!isRecord(entry) || typeof entry.changeSeq !== 'number' || typeof entry.lastMessageSeq !== 'number')
      continue;
    meta[id] = {
      changeSeq: entry.changeSeq,
      lastMessageSeq: entry.lastMessageSeq,
      ...(typeof entry.synced === 'number' ? { synced: entry.synced } : {}),
    };
  }

  return meta;
}

export function writeMeta(store: SyncStore, scope: string, meta: MetaMap): Promise<boolean> {
  return store.setKv(scope, META_KEY, meta);
}

type Entry = { generation: number; store: Promise<SyncStore> };
const stores = new Map<string, Entry>();
/** Accounts whose cache was deleted (sign-out, here or in another tab): nothing is read or written for them until a sign-in opens it again. */
const closed = new Set<string>();
const generations = new Map<string, number>();
const generationOf = (accountId: string) => generations.get(accountId) ?? 0;

type CacheOptions = Pick<LocalStoreOptions, 'indexedDB' | 'markerStorage'>;

/** The cache budget: 200 MB, or a fifth of what the browser grants this origin when that is less. */
async function budget(): Promise<number> {
  try {
    const estimate = await navigator.storage.estimate();
    if (estimate.quota !== undefined && estimate.quota > 0) {
      return Math.max(MIN_CACHE_BYTES, Math.min(MAX_CACHE_BYTES, Math.floor(estimate.quota / 5)));
    }
  } catch {
    // No estimate (an old or locked-down browser): the fixed budget.
  }

  return MAX_CACHE_BYTES;
}

function createInner(accountId: string, options: CacheOptions): Promise<SyncStore> {
  return budget().then((maxBytes) =>
    createLocalStore<Message>({
      accountId,
      ...options,
      onRemoteClear: () => {
        closeAccount(accountId);
      },
      limits: {
        maxMessagesPerConversation: MAX_MESSAGES_PER_CONVERSATION,
        maxConversations: MAX_CACHED_CONVERSATIONS,
        maxBytes,
        maxKvValueBytes: MAX_ENTRY_BYTES,
      },
    }),
  );
}

/**
 * The store as one holder of it sees it: once the account is closed (or opened again by a later sign-in) every call
 * does nothing and reads find nothing. A write that was queued before the close runs before the deletion; none starts
 * after it, so nothing of a signed-out account is written back (the underlying store would wake its database).
 */
function guarded(accountId: string, inner: SyncStore, generation: number): SyncStore {
  const alive = () => !closed.has(accountId) && generationOf(accountId) === generation;
  return {
    get kind() {
      return inner.kind;
    },
    getMessages: (cell, conv) => (alive() ? inner.getMessages(cell, conv) : Promise.resolve(undefined)),
    putPage: (cell, conv, messages) => (alive() ? inner.putPage(cell, conv, messages) : Promise.resolve()),
    mergeMessages: (cell, conv, messages) =>
      alive() ? inner.mergeMessages(cell, conv, messages) : Promise.resolve(),
    getCursors: (cell) => (alive() ? inner.getCursors(cell) : Promise.resolve({ conversationSeqs: {} })),
    setCursors: (cell, patch) => (alive() ? inner.setCursors(cell, patch) : Promise.resolve()),
    getKv: (cell, key) => (alive() ? inner.getKv(cell, key) : Promise.resolve(undefined)),
    setKv: (cell, key, value) => (alive() ? inner.setKv(cell, key, value) : Promise.resolve(false)),
    deleteKv: (cell, key) => (alive() ? inner.deleteKv(cell, key) : Promise.resolve()),
    purgeConversation: (cell, conv) => (alive() ? inner.purgeConversation(cell, conv) : Promise.resolve()),
    purgeCell: (cell) => (alive() ? inner.purgeCell(cell) : Promise.resolve()),
    clear: () => inner.clear(),
    close: () => {
      inner.close();
    },
  };
}

/** Marks the account closed: every holder of its store stops reading and writing, at once. */
export function closeAccount(accountId: string): void {
  closed.add(accountId);
  generations.set(accountId, generationOf(accountId) + 1);
}

/**
 * The account's cache, opened once and shared by every organization. Only called with the sync flag on: nothing
 * opens IndexedDB otherwise. If the browser has none (or refuses it) the store keeps its data in memory for the
 * session, so the app works the same and nothing stays on the device. `reopen` (a sign-in) lifts a close; without it a
 * closed account gets a store that does nothing.
 */
export async function openCache(
  accountId: string,
  options: CacheOptions = {},
  reopen = false,
): Promise<SyncStore> {
  if (reopen && closed.has(accountId)) {
    closed.delete(accountId);
    generations.set(accountId, generationOf(accountId) + 1);
  }

  let entry = stores.get(accountId);
  if (!entry || entry.generation !== generationOf(accountId)) {
    entry = { generation: generationOf(accountId), store: createInner(accountId, options) };
    stores.set(accountId, entry);
  }

  return guarded(accountId, await entry.store, entry.generation);
}

/**
 * Deletes the account's cache on this device (sign-out): every organization and cell in it. The account is closed
 * first, so nothing that is still running writes it back, and its database is closed and forgotten afterwards.
 */
export async function clearCache(accountId: string, options: CacheOptions = {}): Promise<void> {
  const known = stores.get(accountId);
  closeAccount(accountId);
  stores.delete(accountId);
  const inner = await (known?.store ?? createInner(accountId, options));
  try {
    await inner.clear();
  } finally {
    inner.close();
  }
}

/** Deletes one conversation's cached content (access lost), also before the cache of this session is open. */
export async function purgeStoredConversation(
  accountId: string,
  scope: string,
  conversationId: string,
): Promise<void> {
  const store = await openCache(accountId);
  await store.purgeConversation(scope, conversationId);
  const list = await readList(store, scope);
  if (list?.conversations.some(({ id }) => id === conversationId)) {
    await writeList(store, scope, {
      ...list,
      conversations: list.conversations.filter(({ id }) => id !== conversationId),
    });
  }

  const meta = await readMeta(store, scope);
  if (conversationId in meta) {
    await writeMeta(
      store,
      scope,
      Object.fromEntries(Object.entries(meta).filter(([id]) => id !== conversationId)),
    );
  }
}

/** Closes the open caches (tests, and a page that is going away). */
export async function closeCaches(): Promise<void> {
  const open = [...stores.values()];
  stores.clear();
  closed.clear();
  generations.clear();
  for (const entry of open) (await entry.store).close();
}
