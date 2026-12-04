/** The longest message text, in UTF-16 characters after normalization (docs/contracts/phase-1.md, decision 12). */
export const MAX_MESSAGE_LENGTH = 4000;

/** Show how many characters are left once this few remain. */
export const COUNTER_FROM_REMAINING = 200;

const SEPARATOR = /^[\p{Zs}\p{Zl}\p{Zp}]$/u;

/**
 * .NET's `char.IsWhiteSpace`, which the server's `Trim()` uses: U+0009 to U+000D, U+0085 and the Unicode space,
 * line and paragraph separators (Zs, Zl, Zp). It is not JavaScript's set: JS also trims U+FEFF, .NET does not.
 */
function isWhiteSpace(unit: string): boolean {
  const code = unit.charCodeAt(0);
  return (
    (code >= 0x09 && code <= 0x0d) || code === 0x20 || code === 0x85 || (code > 0x7f && SEPARATOR.test(unit))
  );
}

/** Trims in one pass from each end (a regular expression on a long run of spaces is quadratic). */
function trim(text: string): string {
  let start = 0;
  let end = text.length;
  while (start < end && isWhiteSpace(text.charAt(start))) start += 1;
  while (end > start && isWhiteSpace(text.charAt(end - 1))) end -= 1;
  return text.slice(start, end);
}

/**
 * The text as the server stores it: trimmed the way .NET trims, NFC, line endings (`\r\n` and a lone `\r`) as `\n`.
 * The length is counted on this, so the composer's count is the server's.
 */
export function normalizeMessageText(raw: string): string {
  return trim(raw).normalize('NFC').replaceAll('\r\n', '\n').replaceAll('\r', '\n');
}

/** The longest text of a quote, in UTF-16 characters (the server cuts a quoted text there). */
export const MAX_QUOTE_LENGTH = 200;

const graphemes = new Intl.Segmenter('en', { granularity: 'grapheme' });

/**
 * At most `MAX_QUOTE_LENGTH` UTF-16 characters, cut back to a character boundary (never inside a surrogate pair or a
 * combining sequence), as the server cuts the quote it sends. Used where the client builds a quote itself.
 */
export function truncateQuote(text: string): string {
  if (text.length <= MAX_QUOTE_LENGTH) return text;
  let end = 0;
  for (const { segment } of graphemes.segment(text)) {
    if (end + segment.length > MAX_QUOTE_LENGTH) break;
    end += segment.length;
  }

  return text.slice(0, end);
}

/** The ending a number's last spoken word takes after "'" in Turkish ("-den"), by the digit it ends with. */
const ABLATIVE_BY_DIGIT = ['dan', 'den', 'den', 'ten', 'ten', 'ten', 'dan', 'den', 'den', 'dan'] as const;
/** The same for the round tens of a minute: on, yirmi, otuz, kırk, elli. */
const ABLATIVE_BY_TENS = ['dan', 'dan', 'den', 'dan', 'tan', 'den'] as const;

/**
 * "10:12'den beri": the Turkish ablative ending depends on how the last number is spoken ("on iki" takes -den, "on
 * üç" -ten, "on altı" -dan), so it is worked out from the time that ends the text (a minute, or the hour when the
 * minutes are 00; texts without such a time take -den).
 */
export function turkishSince(time: string): string {
  const match = /(\d{1,2})[:.](\d{2})$/u.exec(time);
  let ending = 'den';
  if (match) {
    const hour = Number(match[1]);
    const minute = Number(match[2]);
    if (minute !== 0) {
      ending =
        minute % 10 === 0
          ? (ABLATIVE_BY_TENS[minute / 10] ?? 'den')
          : (ABLATIVE_BY_DIGIT[minute % 10] ?? 'den');
    } else if (hour % 10 === 0) {
      ending = hour === 20 ? 'den' : 'dan';
    } else {
      ending = ABLATIVE_BY_DIGIT[hour % 10] ?? 'den';
    }
  }

  return `${time}'${ending} beri`;
}

const FRONT_VOWELS = new Set(['e', 'i', 'ö', 'ü']);
const BACK_VOWELS = new Set(['a', 'ı', 'o', 'u']);
const VOICELESS = new Set(['ç', 'f', 'h', 'k', 'p', 's', 'ş', 't']);

/**
 * The Turkish "-daki" after a name and an apostrophe ("# duyurular'daki"): the vowel follows the last vowel of the name
 * (front: -deki, back: -daki) and the consonant its last letter (voiceless: -t). A name that ends in anything but a
 * letter, or has no vowel, takes "-daki": how it is said cannot be known.
 */
export function turkishLocativeKi(name: string): string {
  const lower = name.toLocaleLowerCase('tr-TR');
  const chars = Array.from(lower);
  const letters = chars.filter((char) => /\p{L}/u.test(char));
  const last = chars.at(-1) ?? '';
  const vowel = letters.findLast((char) => FRONT_VOWELS.has(char) || BACK_VOWELS.has(char)) ?? 'a';
  const front = FRONT_VOWELS.has(vowel);
  const voiceless = /\p{L}/u.test(last) && VOICELESS.has(last);
  return `${voiceless ? 't' : 'd'}${front ? 'e' : 'a'}ki`;
}
