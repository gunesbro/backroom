import { describe, expect, it } from 'vitest';
import { hasFormatting } from '../rich-text/blocks';
import { longTextFile, longTextFileName } from './long-text';

/** The server's rules for a display name (FileName.TryNormalize), as a check on what the client produces. */
function serverAccepts(name: string): boolean {
  if (name !== name.normalize('NFC') || name !== name.trim() || name === '' || name === '.' || name === '..')
    return false;
  const points = Array.from(name);
  if (points.length > 255) return false;
  return points.every((point) => {
    if (point === '/' || point === '\\' || point === '\uFFFD') return false;
    if (/[\p{Cc}\p{Cs}\p{Cn}\p{Zl}\p{Zp}]/u.test(point)) return false;
    return !/\p{Cf}/u.test(point) || point === '\u200C' || point === '\u200D';
  });
}

const name = (text: string, locale: 'en' | 'tr' = 'en') => longTextFileName(text, locale, 'Long message');

describe('longTextFileName', () => {
  it('Name_FromFirstWords_EndsInTxt', () => {
    expect(name('Quarterly plan for the next year\n\nmore text here')).toBe(
      'Quarterly plan for the next year more text here.txt',
    );
  });

  it('Name_LongText_IsAtMost60CharactersPlusExtensionAndEndsOnAWord', () => {
    const result = name('word '.repeat(100));
    expect(result.endsWith('.txt')).toBe(true);
    expect(Array.from(result.slice(0, -4)).length).toBeLessThanOrEqual(60);
    expect(result).toBe(`${'word '.repeat(12).trim()}.txt`);
    expect(serverAccepts(result)).toBe(true);
  });

  it('Name_OneVeryLongWord_IsCutAt60Characters', () => {
    expect(name('a'.repeat(500))).toBe(`${'a'.repeat(60)}.txt`);
  });

  it('Name_TurkishLetters_KeepTheirCaseInBothLocales', () => {
    for (const locale of ['en', 'tr'] as const) {
      expect(name('İstanbul ıslak İİ ıı', locale)).toBe('İstanbul ıslak İİ ıı.txt');
    }
  });

  it('Name_CutInTheMiddleOfAnEmojiSequence_KeepsWholeClusters', () => {
    const family = '\u{1F468}\u200D\u{1F469}\u200D\u{1F467}';
    const result = name(family.repeat(80));
    const base = result.slice(0, -4);
    expect(base).toBe(family.repeat(base.length / family.length));
    expect(Array.from(base).length).toBeLessThanOrEqual(120);
    expect(serverAccepts(result)).toBe(true);
    const flag = '\u{1F1F9}\u{1F1F7}';
    expect(name(flag.repeat(100)).slice(0, -4)).toBe(flag.repeat(60));
  });

  it('Name_CombiningMarks_AreNotSplitFromTheirLetter', () => {
    const accented = 'e\u0301';
    const result = name(accented.repeat(100));
    expect(Array.from(result.slice(0, -4).normalize('NFD')).length % 2).toBe(0);
    expect(result.slice(0, -4)).toBe('\u00E9'.repeat(60));
  });

  it('Name_RightToLeftText_KeepsLettersAndDropsBidirectionalControls', () => {
    const result = name('\u202Eمرحبا بالعالم\u202C \u2067שלום עולם\u2069 \u200F');
    expect(result).toBe('مرحبا بالعالم שלום עולם.txt');
    expect(/[\u202A-\u202E\u2066-\u2069\u200E\u200F]/u.test(result)).toBe(false);
    expect(serverAccepts(result)).toBe(true);
  });

  it('Name_PathAndReservedCharacters_AreRemoved', () => {
    expect(name('../../etc/passwd')).toBe('etc passwd.txt');
    expect(name('C:\\Windows\\system32 <b>"x"</b> | a?b*c')).toBe('C Windows system32 b x b a b c.txt');
  });

  it('Name_ControlCharactersAndNewLines_BecomeSpacesOrVanish', () => {
    expect(name('one\u0000two\tthree\r\nfour\u0085five\u2028six\u00AD seven\uFEFF')).toBe(
      'one two three four five six seven.txt',
    );
  });

  it('Name_LoneSurrogatesAndUnassigned_AreRemoved', () => {
    const result = name('ab\uD800cd\u0378ef');
    expect(result).toBe('ab cd ef.txt');
    expect(serverAccepts(result)).toBe(true);
  });

  it('Name_NothingUsableLeft_UsesTheTranslatedFallback', () => {
    expect(longTextFileName('\u202E\u202C\u0000 ... //// ', 'tr', 'Uzun mesaj')).toBe('Uzun mesaj.txt');
    expect(longTextFileName('...', 'en', 'Long message')).toBe('Long message.txt');
    expect(longTextFileName('///', 'en', '////')).toBe('text.txt');
  });

  it('Name_DotsAtTheEdges_AreTrimmedSoItIsNeverHiddenOrDotOnly', () => {
    expect(name('..hidden file...')).toBe('hidden file.txt');
    expect(name('..')).toBe('Long message.txt');
  });

  it('Name_ReservedWindowsName_GetsASuffix', () => {
    expect(name('CON')).toBe('CON_.txt');
    expect(name('com1')).toBe('com1_.txt');
    expect(name('console')).toBe('console.txt');
  });

  it('Name_DecomposedInput_IsNormalizedToNfc', () => {
    expect(name('Cafe\u0301')).toBe('Caf\u00E9.txt');
  });

  it('Name_ZeroWidthJoiner_IsKeptForEmojiAndNonJoinerForScripts', () => {
    const result = name('\u{1F469}\u200D\u{1F4BB} \u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645');
    expect(result).toContain('\u200D');
    expect(result).toContain('\u200C');
    expect(serverAccepts(result)).toBe(true);
  });
});

describe('longTextFile', () => {
  it('File_Text_IsUtf8AndByteForByteTheText', async () => {
    const text = 'İstanbul ıslak \u{1F600} مرحبا\nsecond line';
    const file = longTextFile(text, 'tr', 'Uzun mesaj');
    expect(file.type).toBe('text/plain');
    expect(file.name.endsWith('.txt')).toBe(true);
    expect(file.size).toBe(new TextEncoder().encode(text).length);
    expect(await file.text()).toBe(text);
  });
});

describe('hasFormatting', () => {
  it('HasFormatting_PlainParagraphs_IsFalse', () => {
    expect(hasFormatting([{ type: 'paragraph', children: [{ type: 'text', text: 'a' }] }])).toBe(false);
  });

  it('HasFormatting_ListsQuotesAndMarks_IsTrue', () => {
    expect(hasFormatting([{ type: 'quote', children: [{ type: 'text', text: 'a' }] }])).toBe(true);
    expect(
      hasFormatting([
        { type: 'paragraph', children: [{ type: 'text', text: 'a', marks: [{ type: 'bold' }] }] },
      ]),
    ).toBe(true);
  });
});
