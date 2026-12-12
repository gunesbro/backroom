import { describe, expect, it } from 'vitest';
import { hasLostStyles, type Block } from '../rich-text/blocks';
import { blocksToFileText, longTextFile, longTextFileName } from './long-text';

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

const run = (
  text: string,
  ...marks: ({ type: 'bold' | 'italic' | 'strike' | 'code' } | { type: 'link'; href: string })[]
) => ({
  type: 'text' as const,
  text,
  ...(marks.length > 0 ? { marks } : {}),
});

describe('blocksToFileText', () => {
  it('FileText_Link_WritesTextAndAddress', () => {
    const blocks: Block[] = [
      {
        type: 'paragraph',
        children: [run('see '), run('the docs', { type: 'link', href: 'https://example.test/docs' })],
      },
    ];
    expect(blocksToFileText(blocks)).toBe('see the docs (https://example.test/docs)');
  });

  it('FileText_LinkWhoseTextIsTheAddress_WritesTheAddressOnce', () => {
    const blocks: Block[] = [
      {
        type: 'paragraph',
        children: [
          run('https://example.test', { type: 'link', href: 'https://example.test/' }),
          run(' '),
          run('a@example.test', { type: 'link', href: 'mailto:a@example.test' }),
          run(' '),
          run('mail me', { type: 'link', href: 'mailto:a@example.test' }),
        ],
      },
    ];
    expect(blocksToFileText(blocks)).toBe(
      'https://example.test a@example.test mail me (mailto:a@example.test)',
    );
  });

  it('FileText_ListsQuotesAndCode_KeepTheirMarkers', () => {
    const blocks: Block[] = [
      {
        type: 'bulleted_list',
        children: [
          { type: 'list_item', children: [run('a')] },
          { type: 'list_item', children: [run('b')] },
        ],
      },
      {
        type: 'numbered_list',
        children: [
          { type: 'list_item', children: [run('x')] },
          { type: 'list_item', children: [run('y')] },
        ],
      },
      { type: 'quote', children: [run('line one\nline two')] },
      { type: 'code_block', children: [run('const a = 1;\n  b();')] },
      {
        type: 'paragraph',
        children: [run('use '), run('npm', { type: 'code' }), run(' now', { type: 'bold' })],
      },
    ];
    expect(blocksToFileText(blocks)).toBe(
      '- a\n- b\n1. x\n2. y\n> line one\n> line two\n```\nconst a = 1;\n  b();\n```\nuse `npm` now',
    );
  });
});

describe('blocksToFileText, links and code', () => {
  const para = (...runs: ReturnType<typeof run>[]): Block => ({ type: 'paragraph', children: runs });
  const link = { type: 'link' as const, href: 'https://example.test/docs' };

  it('FileText_PartlyFormattedLink_WritesTheAddressOnceAfterTheLastPart', () => {
    expect(
      blocksToFileText([
        para(run('read the '), run('docs ', link), run('page', link, { type: 'bold' }), run(' now')),
      ]),
    ).toBe('read the docs page (https://example.test/docs) now');
  });

  it('FileText_TwoNeighbouringLinksWithDifferentAddresses_AreWrittenApart', () => {
    expect(
      blocksToFileText([para(run('a', link), run('b', { type: 'link', href: 'https://example.test/b' }))]),
    ).toBe('a (https://example.test/docs)b (https://example.test/b)');
  });

  it('FileText_TrailingSlash_IsIgnoredOnlyForAnAddressWithoutAPath', () => {
    expect(
      blocksToFileText([para(run('https://example.test', { type: 'link', href: 'https://example.test/' }))]),
    ).toBe('https://example.test');
    expect(
      blocksToFileText([
        para(run('https://example.test/docs', { type: 'link', href: 'https://example.test/docs/' })),
      ]),
    ).toBe('https://example.test/docs (https://example.test/docs/)');
  });

  it('FileText_InlineCodeWithBackticks_UsesALongerFenceAndMergesNeighbours', () => {
    expect(blocksToFileText([para(run('a'), run('b', { type: 'code' }), run('c', { type: 'code' }))])).toBe(
      'a`bc`',
    );
    expect(blocksToFileText([para(run('x``y', { type: 'code' }))])).toBe('```x``y```');
    expect(blocksToFileText([para(run('`z', { type: 'code' }))])).toBe('`` `z ``');
  });

  it('FileText_CodeBlockWithFences_UsesALongerFence', () => {
    expect(blocksToFileText([{ type: 'code_block', children: [run('```js\nx\n```')] }])).toBe(
      '````\n```js\nx\n```\n````',
    );
  });
});

describe('hasLostStyles', () => {
  it('HasLostStyles_PlainLinksListsAndCode_IsFalse', () => {
    expect(
      hasLostStyles([
        { type: 'paragraph', children: [run('a', { type: 'link', href: 'https://example.test/' })] },
        { type: 'bulleted_list', children: [{ type: 'list_item', children: [run('a', { type: 'code' })] }] },
      ]),
    ).toBe(false);
  });

  it('HasLostStyles_BoldItalicStrikeAlsoInLists_IsTrue', () => {
    expect(hasLostStyles([{ type: 'paragraph', children: [run('a', { type: 'bold' })] }])).toBe(true);
    expect(hasLostStyles([{ type: 'quote', children: [run('a', { type: 'strike' })] }])).toBe(true);
    expect(
      hasLostStyles([
        {
          type: 'numbered_list',
          children: [{ type: 'list_item', children: [run('a', { type: 'italic' })] }],
        },
      ]),
    ).toBe(true);
  });
});
