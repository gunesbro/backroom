import { MAX_SECTION_NAME } from './types';

/** The server's bounds on a display text (Messaging `DisplayText`): code points per user-perceived character, on average and in one. */
const MAX_CODE_POINTS_PER_CHARACTER = 4;
const MAX_CODE_POINTS_IN_ONE_CHARACTER = 10;

function countCodePoints(text: string): number {
  return Array.from(text, () => 1).length;
}

/** The name as it is sent: NFC, trimmed. */
export function normalizeSectionName(raw: string): string {
  return raw.normalize('NFC').trim();
}

/**
 * True when the server would refuse the name for its length: after NFC and trimming it must have 1 to 80
 * user-perceived characters (grapheme clusters), at most 4 code points per character on average and 10 in one.
 */
export function sectionNameProblem(raw: string): boolean {
  const name = normalizeSectionName(raw);
  if (name === '') return true;
  const codePoints = countCodePoints(name);
  if (codePoints > MAX_SECTION_NAME * MAX_CODE_POINTS_PER_CHARACTER) return true;
  let characters = 0;
  for (const { segment } of new Intl.Segmenter(undefined, { granularity: 'grapheme' }).segment(name)) {
    characters += 1;
    if (characters > MAX_SECTION_NAME || countCodePoints(segment) > MAX_CODE_POINTS_IN_ONE_CHARACTER)
      return true;
  }

  return false;
}
