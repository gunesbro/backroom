import type { Message } from '../api';

// Polls (docs/contracts/phase-2.md, "Server details (step 19, polls)").

export type ResultsVisibility = 'always' | 'after_voting' | 'after_closing';

export type PollOption = {
  optionId: number;
  text: string;
  /** Absent while the results are not visible to this reader. */
  voteCount?: number | undefined;
};

/** A poll as `GET /polls/{messageId}` gives it to this reader: what they may see, and their own choice only. */
export type Poll = {
  messageId: string;
  conversationId: string;
  /** The number of the poll's latest change; a read or a live event with a lower number is old news. */
  versionSeq: number;
  question: string;
  multiple: boolean;
  anonymous: boolean;
  resultsVisibility: ResultsVisibility;
  createdAt: string;
  /** Always set: the stored end, else creation + 30 days. ISO 8601. */
  closesAt: string;
  closedAt?: string | undefined;
  closed: boolean;
  resultsVisible: boolean;
  /** Absent while the results are not visible. */
  voterCount?: number | undefined;
  options: PollOption[];
  /** The reader's own choice; never anyone else's, and empty for everyone once an anonymous poll is closed. */
  myOptionIds: number[];
  epoch: string;
};

/** What the creating dialog collects (the server's body without the id of the message). */
export type NewPoll = {
  question: string;
  options: string[];
  multiple: boolean;
  anonymous: boolean;
  resultsVisibility: ResultsVisibility;
  /** ISO 8601 instant with `Z`; absent: the poll closes 30 days after it is created. */
  closesAt?: string | undefined;
};

export type CreatedPoll = { message: Message; poll?: Poll | undefined; created: boolean };

export type Voter = { accountId: string; votedAt: string };
export type VoterPage = { items: Voter[]; next: string | null };

export interface PollsApi {
  create: (
    orgId: string,
    conversationId: string,
    clientMessageId: string,
    input: NewPoll,
  ) => Promise<CreatedPoll>;
  get: (orgId: string, messageId: string, signal?: AbortSignal) => Promise<Poll>;
  vote: (orgId: string, messageId: string, optionIds: number[]) => Promise<Poll>;
  withdraw: (orgId: string, messageId: string) => Promise<Poll>;
  close: (orgId: string, messageId: string) => Promise<Poll>;
  voters: (
    orgId: string,
    messageId: string,
    optionId: number,
    after: string | undefined,
    signal?: AbortSignal,
  ) => Promise<VoterPage>;
}
