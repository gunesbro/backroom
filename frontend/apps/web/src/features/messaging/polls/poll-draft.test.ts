import { describe, expect, it } from 'vitest';
import { validateDraft, type PollDraft } from './poll-draft';

const NOW = new Date('2026-12-06T10:00:00Z');
const draft = (over: Partial<PollDraft> = {}): PollDraft => ({
  question: 'Lunch?',
  options: [
    { id: 1, text: 'Soup' },
    { id: 2, text: 'Pasta' },
  ],
  multiple: false,
  anonymous: false,
  resultsVisibility: 'after_voting',
  endsAt: undefined,
  ...over,
});

describe('validateDraft', () => {
  it('Validate_WhenComplete_BuildsTheBodyWithTrimmedTextAndNoEnd', () => {
    const { body, problems } = validateDraft(
      draft({
        question: '  Lunch?  ',
        options: [
          { id: 1, text: ' Soup ' },
          { id: 2, text: 'Pasta' },
          { id: 3, text: '   ' },
        ],
      }),
      NOW,
    );
    expect(problems.option.size).toBe(0);
    expect(body).toEqual({
      question: 'Lunch?',
      options: ['Soup', 'Pasta'],
      multiple: false,
      anonymous: false,
      resultsVisibility: 'after_voting',
    });
  });

  it('Validate_WhenQuestionIsEmptyOrTooLong_ReportsIt', () => {
    expect(validateDraft(draft({ question: '   ' }), NOW).problems.question).toBe('empty');
    expect(validateDraft(draft({ question: 'x'.repeat(301) }), NOW).problems.question).toBe('long');
    expect(validateDraft(draft({ question: 'x'.repeat(300) }), NOW).problems.question).toBeUndefined();
  });

  it('Validate_WhenFewerThanTwoOptionsHaveText_ReportsIt', () => {
    const { problems, body } = validateDraft(
      draft({
        options: [
          { id: 1, text: 'Soup' },
          { id: 2, text: ' ' },
        ],
      }),
      NOW,
    );
    expect(problems.options).toBe('few');
    expect(body).toBeUndefined();
  });

  it('Validate_WhenOptionIsTooLongOrRepeated_ReportsTheRow', () => {
    const { problems } = validateDraft(
      draft({
        options: [
          { id: 1, text: 'Soup' },
          { id: 2, text: 'SOUP' },
          { id: 3, text: 'y'.repeat(101) },
        ],
      }),
      NOW,
    );
    expect(problems.option.get(2)).toBe('duplicate');
    expect(problems.option.get(3)).toBe('long');
    expect(problems.option.has(1)).toBe(false);
  });

  it('Validate_WhenOptionsDifferOnlyByTheTurkishDottedI_ComparesWithoutLocale', () => {
    // The server compares without a locale: "i" and "İ" are different letters there as well.
    const { problems } = validateDraft(
      draft({
        options: [
          { id: 1, text: 'iş' },
          { id: 2, text: 'İş' },
        ],
      }),
      NOW,
    );
    expect(problems.option.size).toBe(0);
  });

  it('Validate_WhenEndIsOutsideTheRange_ReportsIt', () => {
    const at = (ms: number) => new Date(NOW.getTime() + ms);
    expect(validateDraft(draft({ endsAt: at(4 * 60_000) }), NOW).problems.ends).toBe('soon');
    expect(validateDraft(draft({ endsAt: at(5 * 60_000) }), NOW).problems.ends).toBeUndefined();
    expect(validateDraft(draft({ endsAt: at(91 * 86_400_000) }), NOW).problems.ends).toBe('far');
    expect(validateDraft(draft({ endsAt: new Date(Number.NaN) }), NOW).problems.ends).toBe('invalid');
  });

  it('Validate_WhenEndIsGiven_SendsAnInstantWithZAndNoSeconds', () => {
    const { body } = validateDraft(draft({ endsAt: new Date('2026-12-07T17:00:30Z') }), NOW);
    expect(body?.closesAt).toBe('2026-12-07T17:00:00Z');
  });
});
