import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { RecipientHours, ScheduledApi, ScheduledMessage, ScheduledPage } from './types';

/** Items per page of the list (the server's default is 50, its maximum 100). */
export const SCHEDULED_PAGE_SIZE = 50;

/** The scheduled message calls of one cell; `org` builds the organization's base URL. */
export function createScheduledApi(
  org: (orgId: string) => string,
  getAccessToken: AccessTokenSource,
): ScheduledApi {
  const base = (orgId: string) => `${org(orgId)}/scheduled-messages`;
  const one = (orgId: string, id: string) => `${base(orgId)}/${encodeURIComponent(id)}`;
  return {
    list: (orgId, after, signal) => {
      const query = new URLSearchParams({ limit: String(SCHEDULED_PAGE_SIZE) });
      if (after) query.set('after', after);
      return requestJson<ScheduledPage>(`${base(orgId)}?${query.toString()}`, getAccessToken, { signal });
    },
    create: (orgId, body) =>
      requestJson<ScheduledMessage>(base(orgId), getAccessToken, { method: 'POST', body }),
    get: (orgId, id, signal) => requestJson<ScheduledMessage>(one(orgId, id), getAccessToken, { signal }),
    update: (orgId, id, body) =>
      requestJson<ScheduledMessage>(one(orgId, id), getAccessToken, { method: 'PATCH', body }),
    remove: (orgId, id) => requestJson(one(orgId, id), getAccessToken, { method: 'DELETE' }),
    sendNow: (orgId, id) => requestJson(`${one(orgId, id)}/send-now`, getAccessToken, { method: 'POST' }),
    recipientHours: async (orgId, conversationId, signal) =>
      (
        await requestJson<{ items: RecipientHours[] }>(
          `${org(orgId)}/dms/${encodeURIComponent(conversationId)}/recipient-hours`,
          getAccessToken,
          { signal },
        )
      ).items,
  };
}
