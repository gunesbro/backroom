import type { Locale } from '@backroom/i18n';
import type { Block, TextNode } from '../rich-text/blocks';
import { normalizeMessageText } from '../text';

/** The file that holds a text too long for a message (the offer to attach it is in `long-text-offer.tsx`). */

/** The name is at most this many characters (whole grapheme clusters) before the extension. */
export const MAX_NAME_CHARACTERS = 60;
/** A cluster can be many code points; the server counts code points (255 at most), so the base is bounded as well. */
const MAX_NAME_CODE_POINTS = 120;
/** Only the start of the text is read: the name never needs more. */
const SCAN_LIMIT = 400;
const EXTENSION = '.txt';

// Kept: letters, digits, marks, punctuation and symbols (emoji included), and ZWNJ and ZWJ, which the server allows (they
// join emoji and shape some scripts). Removed: control characters, the other format characters (bidirectional overrides
// and isolates, the byte order mark, soft hyphens), line and paragraph separators, unassigned code points, lone
// surrogates and the replacement character; every kind of space becomes a plain one.
const FORMAT_CHARACTERS = /(?![\u200C\u200D])\p{Cf}/gu;
const DROPPED = /[\p{Cc}\p{Cs}\p{Cn}\p{Zl}\p{Zp}\uFFFD]/gu;
// Path separators, the characters Windows reserves, and `%` (it stays out of names that may be put in a URL by mistake).
const RESERVED_CHARACTERS = /[/\\:*?"<>|%]/gu;
const SPACES = /[\p{Zs}\s]+/gu;
// Names Windows reserves, with or without an extension.
const RESERVED_NAMES = /^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])$/iu;
const EDGE_DOTS_AND_SPACES = /^[.\s]+|[.\s]+$/gu;

const segmenters = new Map<string, Intl.Segmenter>();
function segmenter(locale: Locale): Intl.Segmenter {
  let found = segmenters.get(locale);
  if (!found) {
    found = new Intl.Segmenter(locale, { granularity: 'grapheme' });
    segmenters.set(locale, found);
  }
  return found;
}

/**
 * The file name for a long text: its first words, at most 60 characters plus `.txt`. The name follows the server's rules
 * (docs/contracts/phase-2.md, flow 6): NFC, no path separators, no control or format characters, never `.` or `..`.
 * Beyond them it avoids what other systems refuse (reserved Windows names, a leading or trailing dot or space). Cut on
 * whole grapheme clusters, and at a word boundary when the cut falls inside a word that is not the only one. Nothing
 * here changes letter case, so Turkish `İ` and `ı` stay as they were typed. `fallback` is the translated name used when
 * nothing usable is left.
 */
export function longTextFileName(text: string, locale: Locale, fallback: string): string {
  const cleaned = text
    .slice(0, SCAN_LIMIT)
    .replaceAll(FORMAT_CHARACTERS, '')
    .replaceAll(DROPPED, ' ')
    .replaceAll(RESERVED_CHARACTERS, ' ')
    .replaceAll(SPACES, ' ')
    .normalize('NFC')
    .replaceAll(EDGE_DOTS_AND_SPACES, '');
  let base = cut(cleaned, locale);
  base = base.replaceAll(EDGE_DOTS_AND_SPACES, '');
  if (base === '') base = cut(safe(fallback), locale).replaceAll(EDGE_DOTS_AND_SPACES, '');
  if (base === '') base = 'text';
  if (RESERVED_NAMES.test(base)) base = `${base}_`;
  return `${base}${EXTENSION}`;
}

function safe(name: string): string {
  return name
    .replaceAll(FORMAT_CHARACTERS, '')
    .replaceAll(DROPPED, ' ')
    .replaceAll(RESERVED_CHARACTERS, ' ')
    .replaceAll(SPACES, ' ')
    .normalize('NFC');
}

function cut(text: string, locale: Locale): string {
  let characters = 0;
  let codePoints = 0;
  let end = 0;
  let cutShort = false;
  for (const { segment } of segmenter(locale).segment(text)) {
    const points = Array.from(segment).length;
    if (characters === MAX_NAME_CHARACTERS || codePoints + points > MAX_NAME_CODE_POINTS) {
      cutShort = true;
      break;
    }
    characters += 1;
    codePoints += points;
    end += segment.length;
  }
  let result = text.slice(0, end);
  // Inside a word: back up to the last space, so the name ends on a whole word (a single long word is cut as it is).
  if (cutShort && !text.startsWith(' ', end)) {
    const space = result.lastIndexOf(' ');
    if (space > 0) result = result.slice(0, space);
  }
  return result.trim();
}

/** The file, UTF-8, ready for the upload. */
export function longTextFile(text: string, locale: Locale, fallback: string): File {
  return new File([text], longTextFileName(text, locale, fallback), { type: 'text/plain' });
}

/** The text of one run: inline code in backticks, a link as `text (address)` or only the address when the text is it. */
function runText(run: TextNode): string {
  const marks = run.marks ?? [];
  const link = marks.find((mark) => mark.type === 'link');
  const shown = marks.some((mark) => mark.type === 'code') ? `\`${run.text}\`` : run.text;
  if (!link) return shown;
  const bare = (value: string) => value.replace(/^mailto:/iu, '').replace(/\/$/u, '');
  return bare(run.text) === bare(link.href) ? shown : `${shown} (${link.href})`;
}

const runsText = (runs: readonly TextNode[]) => runs.map(runText).join('');

/**
 * The text of the file for a long rich text message. Unlike the server's plain text of the blocks (which only counts
 * the limit) it keeps what a reader of a text file needs: link addresses, list bullets and numbers, quote markers
 * (`> `) and code (fenced). Bold, italic and strikethrough are not kept.
 */
export function blocksToFileText(blocks: readonly Block[]): string {
  const lines: string[] = [];
  for (const block of blocks) {
    switch (block.type) {
      case 'paragraph':
        lines.push(runsText(block.children));
        break;
      case 'quote':
        for (const line of runsText(block.children).split('\n')) lines.push(`> ${line}`);
        break;
      case 'code_block':
        lines.push('```', block.children.map((run) => run.text).join(''), '```');
        break;
      case 'bulleted_list':
        for (const item of block.children) lines.push(`- ${runsText(item.children)}`);
        break;
      case 'numbered_list':
        block.children.forEach((item, index) => {
          lines.push(`${String(index + 1)}. ${runsText(item.children)}`);
        });
        break;
    }
  }
  return normalizeMessageText(lines.join('\n'));
}
