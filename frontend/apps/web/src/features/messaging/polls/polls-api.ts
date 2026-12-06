import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { Message, WireMessage } from '../api';
import type { PollsApi, Poll, VoterPage } from './types';

/** The voters list asks for this many at a time (the server's default is 50, its largest 100). */
export const VOTERS_PAGE_SIZE = 50;

/**
 * The poll calls of one cell; `org` builds the organization's base URL and `read` turns a message of the wire into
 * ours (passed in, so this file does not import the messaging API that imports it).
 */
export function createPollsApi(
  org: (orgId: string) => string,
  getAccessToken: AccessTokenSource,
  read: (raw: WireMessage) => Message,
): PollsApi {
  const poll = (orgId: string, messageId: string) => `${org(orgId)}/polls/${encodeURIComponent(messageId)}`;
  return {
    create: async (orgId, conversationId, clientMessageId, input) => {
      let created = true;
      const raw = await requestJson<{ message: WireMessage; poll?: Poll }>(
        `${org(orgId)}/conversations/${encodeURIComponent(conversationId)}/polls`,
        getAccessToken,
        {
          method: 'POST',
          body: { clientMessageId, ...input },
          onStatus: (status) => {
            created = status === 201;
          },
        },
      );
      return { message: read(raw.message), poll: raw.poll, created };
    },
    get: (orgId, messageId, signal) => requestJson<Poll>(poll(orgId, messageId), getAccessToken, { signal }),
    vote: (orgId, messageId, optionIds) =>
      requestJson<Poll>(`${poll(orgId, messageId)}/vote`, getAccessToken, {
        method: 'PUT',
        body: { optionIds },
      }),
    withdraw: (orgId, messageId) =>
      requestJson<Poll>(`${poll(orgId, messageId)}/vote`, getAccessToken, { method: 'DELETE' }),
    close: (orgId, messageId) =>
      requestJson<Poll>(`${poll(orgId, messageId)}/close`, getAccessToken, { method: 'POST' }),
    voters: (orgId, messageId, optionId, after, signal) => {
      const query = new URLSearchParams({ limit: String(VOTERS_PAGE_SIZE) });
      if (after) query.set('after', after);
      return requestJson<VoterPage>(
        `${poll(orgId, messageId)}/options/${encodeURIComponent(String(optionId))}/voters?${query.toString()}`,
        getAccessToken,
        { signal },
      );
    },
  };
}
