import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { ConversationFile, ConversationLink, ConversationTabsApi, TabPage } from './types';

/** Items asked for per page (the server allows 1 to 100). */
const PAGE = 50;

const text = (value: unknown): string => (typeof value === 'string' ? value : '');

/** Reads a page from outside: every item is checked, one that lacks what the list needs is skipped. */
function readPage<T>(
  raw: { items?: unknown; next?: unknown },
  read: (item: Record<string, unknown>) => T | null,
): TabPage<T> {
  const items: T[] = [];
  if (Array.isArray(raw.items)) {
    for (const item of raw.items as unknown[]) {
      if (typeof item !== 'object' || item === null) continue;
      const parsed = read(item as Record<string, unknown>);
      if (parsed) items.push(parsed);
    }
  }
  return { items, next: typeof raw.next === 'string' && raw.next !== '' ? raw.next : null };
}

/** The tab lists of one cell; `conversation` builds a conversation's base URL. */
export function createConversationTabsApi(
  conversation: (orgId: string, conversationId: string) => string,
  getAccessToken: AccessTokenSource,
): ConversationTabsApi {
  return {
    listFiles: async (orgId, conversationId, filter, before, signal) => {
      const query = new URLSearchParams({ limit: String(PAGE) });
      if (filter.kind) query.set('kind', filter.kind);
      if (filter.sharedBy) query.set('sharedBy', filter.sharedBy);
      if (before !== undefined) query.set('before', before);
      const raw = await requestJson<{ items?: unknown; next?: unknown }>(
        `${conversation(orgId, conversationId)}/files?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return readPage<ConversationFile>(raw, (item) => {
        const fileId = text(item.fileId);
        const messageId = text(item.messageId);
        if (fileId === '' || messageId === '') return null;
        return {
          fileId,
          name: text(item.name),
          size: typeof item.size === 'number' ? item.size : 0,
          kind: text(item.kind) || 'other',
          hasThumbnail: item.hasThumbnail === true,
          sharedBy: text(item.sharedBy),
          messageId,
          createdAt: text(item.createdAt),
          ...(text(item.threadId) !== '' ? { threadId: text(item.threadId) } : {}),
          ...(text(item.rootMessageId) !== '' ? { rootMessageId: text(item.rootMessageId) } : {}),
        };
      });
    },
    listLinks: async (orgId, conversationId, before, signal) => {
      const query = new URLSearchParams({ limit: String(PAGE) });
      if (before !== undefined) query.set('before', before);
      const raw = await requestJson<{ items?: unknown; next?: unknown }>(
        `${conversation(orgId, conversationId)}/links?${query.toString()}`,
        getAccessToken,
        { signal },
      );
      return readPage<ConversationLink>(raw, (item) => {
        const url = text(item.url);
        const messageId = text(item.messageId);
        if (url === '' || messageId === '') return null;
        return {
          messageId,
          url,
          host: text(item.host),
          sharedBy: text(item.sharedBy),
          createdAt: text(item.createdAt),
        };
      });
    },
  };
}
