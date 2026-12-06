import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { Message, WireMessage } from '../api';
import type { SavedApi, SavedItem } from './types';

/** The page size of the saved lists (the server's default is 50, its largest 100). */
export const SAVED_PAGE_SIZE = 50;

/**
 * The saved items calls of one cell; `org` builds the organization's base URL and `read` turns a message of the wire
 * into ours (passed in, so this file does not import the messaging API that imports it).
 */
export function createSavedApi(
  org: (orgId: string) => string,
  getAccessToken: AccessTokenSource,
  read: (raw: WireMessage) => Message,
): SavedApi {
  const item = (orgId: string, messageId: string) => `${org(orgId)}/saved/${encodeURIComponent(messageId)}`;
  return {
    list: async (orgId, tab, after, signal) => {
      const query = new URLSearchParams({ tab, limit: String(SAVED_PAGE_SIZE) });
      if (after) query.set('after', after);
      const page = await requestJson<{
        items: (Omit<SavedItem, 'message'> & { message: WireMessage })[];
        next: string | null;
        epoch?: string;
      }>(`${org(orgId)}/saved?${query.toString()}`, getAccessToken, { signal });
      return {
        items: page.items.map((raw) => ({ ...raw, message: read(raw.message) })),
        next: page.next,
        ...(page.epoch === undefined ? {} : { epoch: page.epoch }),
      };
    },
    save: (orgId, messageId, remindAt) =>
      requestJson(item(orgId, messageId), getAccessToken, {
        method: 'PUT',
        body: remindAt === undefined ? {} : { remindAt },
      }),
    unsave: (orgId, messageId) => requestJson(item(orgId, messageId), getAccessToken, { method: 'DELETE' }),
  };
}
