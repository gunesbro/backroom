import { createContext, useContext } from 'react';
import type { PollsApi } from './types';

/** What a poll row needs from the conversation that shows it. Absent: polls are off, and a poll shows as its question. */
export type PollsContextValue = {
  api: PollsApi;
  orgId: string;
  conversationId: string;
  ownAccountId: string | undefined;
  /** The display name of a person (a voter). */
  nameOf: (accountId: string) => string;
};

export const PollsContext = createContext<PollsContextValue | null>(null);

/**
 * Whether polls are on for the rows of the list: a plain boolean, so the rows of the list do not draw again when the
 * full value changes (only the poll rows read that).
 */
export const PollsOnContext = createContext(false);

export const usePolls = (): PollsContextValue | null => useContext(PollsContext);
export const usePollsOn = (): boolean => useContext(PollsOnContext);
