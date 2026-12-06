import { createContext, useContext } from 'react';
import type { PollsApi } from './types';

/** What a poll row needs from the conversation that shows it. Absent: polls are off, and a poll shows as its question. */
export type PollsContextValue = {
  api: PollsApi;
  orgId: string;
  ownAccountId: string | undefined;
  /** The display name of a person (a voter). */
  nameOf: (accountId: string) => string;
};

export const PollsContext = createContext<PollsContextValue | null>(null);

export const usePolls = (): PollsContextValue | null => useContext(PollsContext);
