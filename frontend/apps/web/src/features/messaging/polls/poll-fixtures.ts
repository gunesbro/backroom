import { vi } from 'vitest';
import type { Message } from '../api';
import type { Poll, PollsApi } from './types';

export const ORG = 'org-1';
export const CREATOR = 'a-creator';
export const VIEWER = 'a-viewer';

export const pollOf = (over: Partial<Poll> = {}): Poll => ({
  messageId: 'm-poll',
  conversationId: 'c-1',
  versionSeq: 3,
  question: 'Which day for the team dinner?',
  multiple: false,
  anonymous: false,
  resultsVisibility: 'always',
  createdAt: '2026-12-01T10:00:00Z',
  closesAt: '2099-12-08T10:00:00Z',
  closed: false,
  resultsVisible: true,
  voterCount: 3,
  options: [
    { optionId: 1, text: 'Wednesday', voteCount: 2 },
    { optionId: 2, text: 'Thursday', voteCount: 1 },
    { optionId: 3, text: 'Friday', voteCount: 0 },
  ],
  myOptionIds: [],
  epoch: 'e1',
  ...over,
});

export const pollMessage = (over: Partial<Message> = {}): Message => ({
  id: 'm-poll',
  seq: 5,
  versionSeq: 3,
  clientMessageId: 'client-poll',
  authorAccountId: CREATOR,
  text: 'Which day for the team dinner?',
  createdAt: '2026-12-01T10:00:00Z',
  kind: 'poll',
  ...over,
});

/** A small server: what it holds changes with the calls, as the real one's answers do. */
export function fakePolls(initial: Poll) {
  const state = { poll: initial };
  const api = {
    create: vi.fn<PollsApi['create']>(() => Promise.reject(new Error('not used'))),
    get: vi.fn<PollsApi['get']>(() => Promise.resolve(structuredClone(state.poll))),
    vote: vi.fn<PollsApi['vote']>((_org, _id, optionIds) => {
      const before = new Set(state.poll.myOptionIds);
      state.poll = {
        ...state.poll,
        versionSeq: state.poll.versionSeq + 1,
        myOptionIds: [...optionIds],
        resultsVisible: true,
        voterCount: (state.poll.voterCount ?? 0) + (before.size === 0 ? 1 : 0),
        options: state.poll.options.map((option) => ({
          ...option,
          voteCount:
            (option.voteCount ?? 0) +
            (optionIds.includes(option.optionId) ? 1 : 0) -
            (before.has(option.optionId) ? 1 : 0),
        })),
      };
      return Promise.resolve(structuredClone(state.poll));
    }),
    withdraw: vi.fn<PollsApi['withdraw']>(() => {
      const before = new Set(state.poll.myOptionIds);
      state.poll = {
        ...state.poll,
        versionSeq: state.poll.versionSeq + 1,
        myOptionIds: [],
        voterCount: Math.max(0, (state.poll.voterCount ?? 0) - (before.size > 0 ? 1 : 0)),
        options: state.poll.options.map((option) => ({
          ...option,
          voteCount: Math.max(0, (option.voteCount ?? 0) - (before.has(option.optionId) ? 1 : 0)),
        })),
      };
      return Promise.resolve(structuredClone(state.poll));
    }),
    close: vi.fn<PollsApi['close']>(() => {
      state.poll = {
        ...state.poll,
        versionSeq: state.poll.versionSeq + 1,
        closed: true,
        closedAt: '2026-12-02T10:00:00Z',
        resultsVisible: true,
      };
      return Promise.resolve(structuredClone(state.poll));
    }),
    voters: vi.fn<PollsApi['voters']>(() => Promise.resolve({ items: [], next: null })),
  } satisfies PollsApi;
  return { api, state };
}
