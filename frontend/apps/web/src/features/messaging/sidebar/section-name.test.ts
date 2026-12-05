import { describe, expect, it } from 'vitest';
import { normalizeSectionName, sectionNameProblem } from './section-name';

describe('sectionNameProblem', () => {
  it('SectionNameProblem_EightyEmoji_IsAccepted', () => {
    expect(sectionNameProblem('🎉'.repeat(80))).toBe(false);
    expect(sectionNameProblem('🎉'.repeat(81))).toBe(true);
  });

  it('SectionNameProblem_FamilyEmojiWithJoiners_CountsAsOneCharacter', () => {
    expect(sectionNameProblem('👨‍👩‍👧‍👦'.repeat(40))).toBe(false);
  });

  it('SectionNameProblem_CombiningSequence_CountsAsOneCharacter', () => {
    // "x" with four combining marks stays one user-perceived character and is under ten code points.
    expect(sectionNameProblem('x\u0301\u0302\u0303\u0304'.repeat(60))).toBe(false);
  });

  it('SectionNameProblem_TooManyMarksOnOneCharacter_IsRefused', () => {
    expect(sectionNameProblem('x' + '\u0301'.repeat(10))).toBe(true);
  });

  it('SectionNameProblem_TooManyCodePointsOnAverage_IsRefused', () => {
    expect(sectionNameProblem('x\u0301\u0302\u0303\u0304'.repeat(70))).toBe(true);
  });

  it('SectionNameProblem_BlankOrPaddedBlank_IsRefused', () => {
    expect(sectionNameProblem('   ')).toBe(true);
    expect(sectionNameProblem('')).toBe(true);
  });

  it('NormalizeSectionName_DecomposedLetters_BecomeNfcAndTrimmed', () => {
    expect(normalizeSectionName('  Cafe\u0301 ')).toBe('Café');
  });
});
