import { toSendAt } from '../scheduled/times';
import type { NewPoll, ResultsVisibility } from './types';

// What the create dialog checks before it asks the server; the limits are the server's
// (docs/contracts/phase-2.md, flow 4), which answers the final word.

export const MAX_QUESTION_LENGTH = 300;
export const MAX_OPTION_LENGTH = 100;
export const MIN_OPTIONS = 2;
export const MAX_OPTIONS = 10;
/** The end time is 5 minutes to 90 days ahead of the server's clock. */
export const MIN_END_AHEAD_MS = 5 * 60_000;
export const MAX_END_AHEAD_DAYS = 90;
const MAX_END_AHEAD_MS = MAX_END_AHEAD_DAYS * 86_400_000;

/** An option row keeps its id while it moves, so its field keeps its focus and its text. */
export type OptionRow = { id: number; text: string };

export type PollDraft = {
  question: string;
  options: readonly OptionRow[];
  multiple: boolean;
  anonymous: boolean;
  resultsVisibility: ResultsVisibility;
  /** The end time, or undefined for none; an Invalid Date for a custom field that holds no time. */
  endsAt: Date | undefined;
};

export type OptionProblem = 'long' | 'duplicate';

export type DraftProblems = {
  question?: 'empty' | 'long';
  /** Fewer than 2 options with text. */
  options?: 'few';
  /** By the id of the row. */
  option: ReadonlyMap<number, OptionProblem>;
  ends?: 'invalid' | 'soon' | 'far';
};

/** The text as the server stores it: no space around it, composed form. */
export const preparePollText = (raw: string): string => raw.trim().normalize('NFC');

/** Equal options the way the server compares them: ignoring case, with no locale (Turkish "i" is not special). */
const sameKey = (text: string): string => text.toUpperCase();

export function validateDraft(
  draft: PollDraft,
  now: Date,
): { problems: DraftProblems; body: NewPoll | undefined } {
  const option = new Map<number, OptionProblem>();
  const problems: { -readonly [K in keyof DraftProblems]: DraftProblems[K] } = { option };
  const question = preparePollText(draft.question);
  if (question === '') problems.question = 'empty';
  else if (question.length > MAX_QUESTION_LENGTH) problems.question = 'long';

  // Rows with no text are left out, as a person leaves them blank; at least 2 must have text.
  const filled = draft.options
    .map((row) => ({ id: row.id, text: preparePollText(row.text) }))
    .filter((row) => row.text !== '');
  if (filled.length < MIN_OPTIONS) problems.options = 'few';
  const seen = new Set<string>();
  for (const row of filled) {
    if (row.text.length > MAX_OPTION_LENGTH) option.set(row.id, 'long');
    else if (seen.has(sameKey(row.text))) option.set(row.id, 'duplicate');
    seen.add(sameKey(row.text));
  }

  if (draft.endsAt) {
    const ahead = draft.endsAt.getTime() - now.getTime();
    if (Number.isNaN(ahead)) problems.ends = 'invalid';
    else if (ahead < MIN_END_AHEAD_MS) problems.ends = 'soon';
    else if (ahead > MAX_END_AHEAD_MS) problems.ends = 'far';
  }

  const valid = !problems.question && !problems.options && option.size === 0 && !problems.ends;
  return {
    problems,
    body: valid
      ? {
          question,
          options: filled.map((row) => row.text),
          multiple: draft.multiple,
          anonymous: draft.anonymous,
          resultsVisibility: draft.resultsVisibility,
          ...(draft.endsAt ? { closesAt: toSendAt(draft.endsAt) } : {}),
        }
      : undefined,
  };
}
