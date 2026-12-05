import { act, fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from './composer';

describe('Composer with the rich text flag off', () => {
  it('Send_WhenFlagIsOff_PassesTextOnlyAndNoBlocks', () => {
    const onSend = vi.fn();
    render(
      <LocaleProvider>
        <Composer channelName="general" onSend={onSend} />
      </LocaleProvider>,
    );

    const input = screen.getByRole('textbox', { name: 'Message #general' });
    fireEvent.change(input, { target: { value: 'hello' } });
    fireEvent.keyDown(input, { key: 'Enter' });

    expect(onSend).toHaveBeenCalledExactlyOnceWith('hello');
  });

  it('Typing_WhenTheTextChanges_CallsOnTypingOnlyForRealContent', () => {
    const onTyping = vi.fn();
    render(
      <LocaleProvider>
        <Composer channelName="general" onSend={vi.fn()} onTyping={onTyping} />
      </LocaleProvider>,
    );
    const input = screen.getByRole('textbox', { name: 'Message #general' });

    fireEvent.change(input, { target: { value: '   ' } });
    fireEvent.keyDown(input, { key: 'ArrowLeft' });
    expect(onTyping).not.toHaveBeenCalled();

    fireEvent.change(input, { target: { value: 'h' } });
    expect(onTyping).toHaveBeenCalledTimes(1);

    fireEvent.change(input, { target: { value: '' } });
    expect(onTyping).toHaveBeenCalledTimes(1);
  });
});

describe('Composer typing, input methods', () => {
  it('Typing_DuringAnInputMethodComposition_IsNotReported', () => {
    const onTyping = vi.fn();
    render(
      <LocaleProvider>
        <Composer channelName="general" onSend={vi.fn()} onTyping={onTyping} />
      </LocaleProvider>,
    );
    const input = screen.getByRole('textbox', { name: 'Message #general' });

    fireEvent.compositionStart(input);
    fireEvent.input(input, { target: { value: 'k' }, inputType: 'insertCompositionText', isComposing: true });
    expect(onTyping).not.toHaveBeenCalled();

    fireEvent.compositionEnd(input);
    fireEvent.input(input, { target: { value: 'ka' }, inputType: 'insertText' });
    expect(onTyping).toHaveBeenCalledTimes(1);
  });
});

describe('Composer while a schedule is on its way', () => {
  const setup = () => {
    let finish: (failure?: string) => void = () => undefined;
    const onSchedule = vi.fn(
      () =>
        new Promise<string | undefined>((resolve) => {
          finish = resolve;
        }),
    );
    const onSend = vi.fn();
    render(
      <LocaleProvider>
        <Composer channelName="general" onSend={onSend} schedule={{ onSchedule }} />
      </LocaleProvider>,
    );
    const input = screen.getByRole('textbox', { name: 'Message #general' });
    fireEvent.change(input, { target: { value: 'first' } });
    fireEvent.click(screen.getByRole('button', { name: 'Schedule send' }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Tomorrow 09:00' }));
    return {
      input,
      onSchedule,
      onSend,
      finish: (failure?: string) => {
        finish(failure);
      },
    };
  };

  it('Enter_WhileScheduling_SendsNothingAndSchedulesNothingTwice', async () => {
    const { input, onSchedule, onSend, finish } = setup();
    expect(onSchedule).toHaveBeenCalledOnce();
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    expect(onSend).not.toHaveBeenCalled();
    await act(async () => {
      finish();
      await Promise.resolve();
    });
    expect(onSchedule).toHaveBeenCalledOnce();
  });

  it('Typing_WhileScheduling_IsKeptWhenTheScheduleCompletes', async () => {
    const { input, finish } = setup();
    fireEvent.change(input, { target: { value: 'first and more' } });
    await act(async () => {
      finish();
      await Promise.resolve();
    });
    expect(input).toHaveValue('first and more');
  });

  it('Unchanged_WhenTheScheduleCompletes_ClearsTheField', async () => {
    const { input, finish } = setup();
    await act(async () => {
      finish();
      await Promise.resolve();
    });
    expect(input).toHaveValue('');
  });
});
