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

/** The file, UTF-8, ready for the upload. The name comes from `nameSource` (the visible text), not from the file's text. */
export function longTextFile(
  text: string,
  locale: Locale,
  fallback: string,
  nameSource: string = text,
): File {
  return new File([text], longTextFileName(nameSource, locale, fallback), { type: 'text/plain' });
}

const linkOf = (run: TextNode): string | undefined => {
  const mark = run.marks?.find((candidate) => candidate.type === 'link');
  return mark?.type === 'link' ? mark.href : undefined;
};
const isCode = (run: TextNode): boolean => run.marks?.some((mark) => mark.type === 'code') === true;

/** The longest run of backticks in a text: a fence must be longer than that. */
function longestBackticks(text: string): number {
  let longest = 0;
  for (const [ticks] of text.matchAll(/`+/gu)) longest = Math.max(longest, ticks.length);
  return longest;
}

/** Inline code with a fence longer than any backtick inside, padded when the code starts or ends with one. */
function inlineCode(text: string): string {
  const fence = '`'.repeat(longestBackticks(text) + 1);
  const pad = text.startsWith('`') || text.endsWith('`') ? ' ' : '';
  return `${fence}${pad}${text}${pad}${fence}`;
}

/** Whether the text of a link is its address (a `mailto:` address without the scheme; a bare site without the slash). */
function sameAddress(text: string, href: string): boolean {
  if (text === href) return true;
  if (/^mailto:/iu.test(href)) return text === href.slice('mailto:'.length);
  // The address of a site alone ends in "/" once normalized; an address with a path keeps its slash.
  return /^[a-z][a-z\d+.-]*:\/\/[^/?#]+\/$/iu.test(href) && text === href.slice(0, -1);
}

/** Neighbouring code runs become one piece of inline code. */
function withCode(runs: readonly TextNode[]): string {
  let out = '';
  for (let index = 0; index < runs.length;) {
    const run = runs[index];
    if (!run) break;
    if (!isCode(run)) {
      out += run.text;
      index += 1;
      continue;
    }
    let code = '';
    while (index < runs.length && runs[index] && isCode(runs[index] as TextNode)) {
      code += (runs[index] as TextNode).text;
      index += 1;
    }
    out += inlineCode(code);
  }
  return out;
}

/** Neighbouring runs of one link are written together, with the address once after the last (unless the text is it). */
function runsText(runs: readonly TextNode[]): string {
  let out = '';
  for (let start = 0; start < runs.length;) {
    const first = runs[start];
    if (!first) break;
    const href = linkOf(first);
    let end = start + 1;
    while (end < runs.length && runs[end] && linkOf(runs[end] as TextNode) === href) end += 1;
    const group = runs.slice(start, end);
    const shown = withCode(group);
    out +=
      href === undefined || sameAddress(group.map((run) => run.text).join(''), href)
        ? shown
        : `${shown} (${href})`;
    start = end;
  }
  return out;
}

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
      case 'code_block': {
        const code = block.children.map((run) => run.text).join('');
        const fence = '`'.repeat(Math.max(3, longestBackticks(code) + 1));
        lines.push(fence, code, fence);
        break;
      }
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
