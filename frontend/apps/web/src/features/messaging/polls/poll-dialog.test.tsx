import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Locale } from '@backroom/i18n';
import { LocaleProvider } from '@/shared/locale-provider';
import { PollDialog } from './poll-dialog';
import type { NewPoll } from './types';

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

function open(
  create = vi.fn<(id: string, poll: NewPoll) => Promise<string | undefined>>(() =>
    Promise.resolve(undefined),
  ),
  locale: Locale = 'en',
) {
  const onClose = vi.fn();
  const view = render(
    <LocaleProvider locale={locale}>
      <PollDialog create={create} onClose={onClose} />
    </LocaleProvider>,
  );
  return { create, onClose, view };
}

const type = (name: string, value: string) => {
  fireEvent.change(screen.getByRole('textbox', { name }), { target: { value } });
};
const fillBasics = () => {
  type('Question', 'Lunch?');
  type('Option 1', 'Soup');
  type('Option 2', 'Pasta');
};
const send = () => {
  fireEvent.click(screen.getByRole('button', { name: 'Send' }));
};

describe('Poll dialog', () => {
  it('Submit_WithAQuestionAndTwoOptions_SendsTheDefaultsAndCloses', async () => {
    vi.setSystemTime(new Date(2026, 11, 6, 10, 0, 0));
    const { create, onClose } = open();
    fillBasics();
    send();
    await waitFor(() => {
      expect(onClose).toHaveBeenCalledTimes(1);
    });
    const [id, body] = create.mock.calls[0] ?? [];
    expect(id).toMatch(/^[0-9a-f-]{36}$/);
    expect(body).toEqual({
      question: 'Lunch?',
      options: ['Soup', 'Pasta'],
      multiple: false,
      anonymous: false,
      resultsVisibility: 'after_voting',
      // The design's default end: tomorrow 17:00 of the person's own clock.
      closesAt: new Date(2026, 11, 7, 17, 0, 0).toISOString().replace('.000Z', 'Z'),
    });
  });

  it('Submit_WithTheSwitchesAndChoices_SendsThem', async () => {
    const { create } = open();
    fillBasics();
    fireEvent.click(screen.getByRole('switch', { name: 'Multiple choice' }));
    fireEvent.click(screen.getByRole('switch', { name: 'Anonymous voting' }));
    fireEvent.change(screen.getByRole('combobox', { name: 'Results' }), {
      target: { value: 'after_closing' },
    });
    fireEvent.change(screen.getByRole('combobox', { name: 'Ends' }), { target: { value: 'none' } });
    send();
    await waitFor(() => {
      expect(create).toHaveBeenCalledTimes(1);
    });
    expect(create.mock.calls[0]?.[1]).toEqual({
      question: 'Lunch?',
      options: ['Soup', 'Pasta'],
      multiple: true,
      anonymous: true,
      resultsVisibility: 'after_closing',
    });
  });

  it('Submit_WithACustomEndOutsideTheRange_ShowsTheProblemAndSendsNothing', () => {
    const { create } = open();
    fillBasics();
    fireEvent.change(screen.getByRole('combobox', { name: 'Ends' }), { target: { value: 'custom' } });
    fireEvent.change(screen.getByLabelText('Ends at'), { target: { value: '2020-01-01T10:00' } });
    send();
    expect(screen.getByText('Choose an end at least 5 minutes from now.')).toBeTruthy();
    expect(create).not.toHaveBeenCalled();
  });

  it('Submit_WithNothingFilled_ShowsTheProblemsAndFocusesTheQuestion', () => {
    const { create } = open();
    send();
    expect(screen.getByText('Write a question.')).toBeTruthy();
    expect(screen.getByText('Write at least 2 options.')).toBeTruthy();
    expect(document.activeElement).toBe(screen.getByRole('textbox', { name: 'Question' }));
    expect(create).not.toHaveBeenCalled();
  });

  it('Submit_WithARepeatedOption_MarksThatRow', () => {
    open();
    type('Question', 'Lunch?');
    type('Option 1', 'Soup');
    type('Option 2', 'soup');
    send();
    expect(screen.getByRole('textbox', { name: 'Option 2' }).getAttribute('aria-invalid')).toBe('true');
    expect(screen.getByText('Two options are the same.')).toBeTruthy();
    expect(document.activeElement).toBe(screen.getByRole('textbox', { name: 'Option 2' }));
  });

  it('Options_AddRemoveAndTheLimits_Work', () => {
    open();
    const add = () => screen.getByRole('button', { name: '+ Add option (up to 10)' });
    for (let i = 0; i < 8; i++) fireEvent.click(add());
    expect(screen.getAllByRole('textbox', { name: /^Option / })).toHaveLength(10);
    expect((add() as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'Remove option 10' }));
    expect(screen.getAllByRole('textbox', { name: /^Option / })).toHaveLength(9);
    for (let i = 0; i < 7; i++)
      fireEvent.click(screen.getAllByRole('button', { name: /^Remove option / })[0] as HTMLElement);
    expect(screen.getAllByRole('textbox', { name: /^Option / })).toHaveLength(2);
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Remove option 1' }).disabled).toBe(true);
  });

  it('Options_MovedWithTheButtonsAndTheKeyboard_ChangeTheOrderTheServerGets', async () => {
    const { create } = open();
    type('Question', 'Lunch?');
    type('Option 1', 'Soup');
    type('Option 2', 'Pasta');
    fireEvent.click(screen.getByRole('button', { name: '+ Add option (up to 10)' }));
    type('Option 3', 'Salad');
    // Pointer: the button moves option 3 up; keyboard: Alt+ArrowUp in its field moves it up again.
    fireEvent.click(screen.getByRole('button', { name: 'Move option 3 up' }));
    expect(screen.getByRole('status').textContent).toBe('Option moved to position 2 (3 options).');
    fireEvent.keyDown(screen.getByRole('textbox', { name: 'Option 2' }), { key: 'ArrowUp', altKey: true });
    expect(screen.getByRole<HTMLInputElement>('textbox', { name: 'Option 1' }).value).toBe('Salad');
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Move option 1 up' }).disabled).toBe(true);
    send();
    await waitFor(() => {
      expect(create).toHaveBeenCalledTimes(1);
    });
    expect(create.mock.calls[0]?.[1].options).toEqual(['Salad', 'Soup', 'Pasta']);
  });

  it('Move_FromTheField_KeepsTheFocusAndTheCaretInThatOptionsFieldAcrossTwoPresses', () => {
    open();
    type('Question', 'Lunch?');
    type('Option 1', 'Soup');
    type('Option 2', 'Pasta');
    fireEvent.click(screen.getByRole('button', { name: '+ Add option (up to 10)' }));
    type('Option 3', 'Salad');
    const salad = screen.getByDisplayValue('Salad');
    salad.focus();
    (salad as HTMLInputElement).setSelectionRange(2, 2);
    fireEvent.keyDown(salad, { key: 'ArrowUp', altKey: true });
    expect(screen.getByDisplayValue('Salad')).toHaveFocus();
    expect(screen.getByDisplayValue<HTMLInputElement>('Salad').selectionStart).toBe(2);
    fireEvent.keyDown(screen.getByDisplayValue('Salad'), { key: 'ArrowUp', altKey: true });
    expect(screen.getByDisplayValue('Salad')).toHaveFocus();
    expect(screen.getByRole('textbox', { name: 'Option 1' })).toHaveValue('Salad');
    // Already first: the key does nothing and the focus stays.
    fireEvent.keyDown(screen.getByDisplayValue('Salad'), { key: 'ArrowUp', altKey: true });
    expect(screen.getByDisplayValue('Salad')).toHaveFocus();
  });

  it('Move_FromAButton_KeepsTheFocusOnThatButtonAndHandsItOverAtTheEnd', () => {
    open();
    fireEvent.click(screen.getByRole('button', { name: '+ Add option (up to 10)' }));
    type('Option 3', 'Salad');
    const down = screen.getByRole('button', { name: 'Move option 1 down' });
    down.focus();
    fireEvent.click(down);
    // The option is now second, and the button that was pressed is the one with the focus.
    expect(screen.getByRole('button', { name: 'Move option 2 down' })).toHaveFocus();
    fireEvent.click(screen.getByRole('button', { name: 'Move option 2 down' }));
    // At the end the pressed direction is disabled: the other one takes the focus.
    expect(screen.getByRole('button', { name: 'Move option 3 up' })).toHaveFocus();
  });

  it('Submit_WhenTheServerRefuses_ShowsItsTextAndKeepsTheSameMessageIdOnRetry', async () => {
    const create = vi
      .fn<(id: string, poll: NewPoll) => Promise<string | undefined>>()
      .mockResolvedValueOnce('The poll’s options are not valid. Check them and try again.')
      .mockResolvedValueOnce(undefined);
    const { onClose } = open(create);
    fillBasics();
    send();
    await screen.findByText('The poll’s options are not valid. Check them and try again.');
    expect(onClose).not.toHaveBeenCalled();
    send();
    await waitFor(() => {
      expect(onClose).toHaveBeenCalledTimes(1);
    });
    expect(create.mock.calls[1]?.[0]).toBe(create.mock.calls[0]?.[0]);
  });

  it('Render_InTurkish_UsesTheDesignsTexts', () => {
    open(undefined, 'tr');
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('Anket oluştur')).toBeTruthy();
    for (const text of [
      'Soru',
      'Seçenekler',
      '+ Seçenek ekle (en fazla 10)',
      'Birden fazla seçim',
      'Anonim oylama',
      'Sonuçlar',
      'Bitiş',
      'Vazgeç',
      'Gönder',
    ]) {
      expect(within(dialog).getAllByText(text).length).toBeGreaterThan(0);
    }
    expect(within(dialog).getByText('Kimin neye oy verdiği kimseye, sana da gösterilmez')).toBeTruthy();
    expect(within(dialog).getByRole('option', { name: 'Oy verince görünsün' })).toBeTruthy();
    expect(within(dialog).getByRole('option', { name: 'Yarın 17:00' })).toBeTruthy();
  });

  it('Axe_ForTheDialogWithErrors_FindsNothing', async () => {
    const { view } = open();
    send();
    const result = await axe.run(view.container.ownerDocument.body, {
      rules: { 'color-contrast': { enabled: false } },
    });
    expect(result.violations).toEqual([]);
  });
});
