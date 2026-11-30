import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import {
  $getRoot,
  $getSelection,
  $isRangeSelection,
  $isTextNode,
  $selectAll,
  type LexicalEditor,
} from 'lexical';
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer, RichFieldPlaceholder } from './composer';
import type { Block } from './rich-text/blocks';
import { $readBlocks, $writeBlocks } from './rich-text/lexical-blocks';

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return { config: { ...original.config, richTextEnabled: true } };
});

type WithEditor = HTMLElement & { __lexicalEditor?: LexicalEditor };

function paragraph(text: string): Block[] {
  return [{ type: 'paragraph', children: [{ type: 'text', text }] }];
}

async function setup(onTyping?: () => void) {
  const onSend = vi.fn<(text: string, blocks?: Block[]) => void>();
  const view = render(
    <LocaleProvider>
      <Composer channelName="general" onSend={onSend} onTyping={onTyping} />
    </LocaleProvider>,
  );
  const input = await screen.findByRole<WithEditor>('textbox', { name: 'Message #general' });
  const editor = input.__lexicalEditor as LexicalEditor;
  const write = (blocks: Block[]) => {
    act(() => {
      editor.update(
        () => {
          $writeBlocks(blocks);
        },
        { discrete: true },
      );
    });
  };
  const blocks = () => editor.read($readBlocks);
  return { ...view, onSend, input, editor, write, blocks };
}

// The composer loads the editor lazily. Loading it once here keeps the cold module load out of the first test's wait,
// which a busy machine could stretch past it.
beforeAll(async () => {
  await import('./rich-text/rich-field');
});

describe('Rich text composer, typing', () => {
  it('Typing_WhenTheTextChanges_IsReportedOnlyForNewNonEmptyText', async () => {
    const onTyping = vi.fn();
    const { write, editor } = await setup(onTyping);

    write(paragraph(''));
    expect(onTyping).not.toHaveBeenCalled();
    write(paragraph('h'));
    expect(onTyping).toHaveBeenCalledTimes(1);
    // A selection change does not change the text.
    act(() => {
      editor.update(() => {
        $selectAll();
      });
    });
    expect(onTyping).toHaveBeenCalledTimes(1);
    write(paragraph('hi'));
    expect(onTyping).toHaveBeenCalledTimes(2);
  });

  it('Typing_WhileAnInputMethodComposes_IsNotReportedUntilItEnds', async () => {
    const onTyping = vi.fn();
    const { write, editor } = await setup(onTyping);
    const composing = vi.spyOn(editor, 'isComposing').mockReturnValue(true);

    write(paragraph('k'));
    expect(onTyping).not.toHaveBeenCalled();

    composing.mockReturnValue(false);
    write(paragraph('ka'));
    expect(onTyping).toHaveBeenCalledTimes(1);
  });
});

describe('Rich text composer', () => {
  it('Composer_WhenEmpty_DisablesSendAndExposesTextboxAndToolbar', async () => {
    await setup();
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    const textbox = screen.getByRole('textbox', { name: 'Message #general' });
    expect(textbox).toHaveAttribute('aria-multiline', 'true');
    const toolbar = screen.getByRole('toolbar', { name: 'Formatting' });
    const stops = within(toolbar)
      .getAllByRole('button')
      .filter((button) => button.tabIndex === 0);
    expect(stops).toHaveLength(1);
  });

  // The page must not jump when the lazily loaded field arrives: the placeholder already holds the toolbar's row.
  it('RichFieldPlaceholder_WhileTheFieldLoads_ReservesTheToolbarRowAndTheInput', () => {
    const { container } = render(<RichFieldPlaceholder />);
    const loading = container.querySelector('.bm-rt-loading');
    expect(loading).toHaveAttribute('aria-busy', 'true');
    expect(loading?.querySelector('.bm-format[aria-hidden="true"] .bm-format__reserve')).not.toBeNull();
    expect(loading?.querySelector('.bm-composer__input')).not.toBeNull();
  });

  // Lexical never makes its root editable by itself; without the attribute the field takes no focus and no caret
  // in a browser, while the tests above still pass because they drive the editor directly.
  it('Composer_WhenRendered_IsAnEditableFieldThatTakesFocus', async () => {
    const { input } = await setup();
    expect(input).toHaveAttribute('contenteditable', 'true');
    act(() => {
      input.focus();
    });
    expect(input).toHaveFocus();
  });

  it('Composer_WhenEnterPressed_SendsTextAndBlocksAndClears', async () => {
    const { onSend, input, write, blocks } = await setup();
    write(paragraph('Hello İstanbul'));
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Send' })).toBeEnabled();
    });

    fireEvent.keyDown(input, { key: 'Enter' });

    expect(onSend).toHaveBeenCalledExactlyOnceWith('Hello İstanbul', paragraph('Hello İstanbul'));
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    });
    expect(blocks()).toEqual([]);
  });

  it('Composer_WhenShiftEnterPressed_DoesNotSend', async () => {
    const { onSend, input, write } = await setup();
    write(paragraph('draft'));

    fireEvent.keyDown(input, { key: 'Enter', shiftKey: true });

    expect(onSend).not.toHaveBeenCalled();
  });

  it('Composer_WhenEnterWhileEmpty_SendsNothing', async () => {
    const { onSend, input } = await setup();
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onSend).not.toHaveBeenCalled();
  });

  it('Composer_WhenEnterDuringComposition_DoesNotSend', async () => {
    const { onSend, input, write } = await setup();
    write(paragraph('draft'));
    fireEvent.keyDown(input, { key: 'Enter', isComposing: true });
    expect(onSend).not.toHaveBeenCalled();
  });

  it('Composer_WhenWebKitConfirmsCompositionWithEnter_DoesNotSend', async () => {
    const { onSend, input, write } = await setup();
    write(paragraph('draft'));
    // WebKit delivers compositionend first, so isComposing is false and only keyCode 229 marks the key.
    fireEvent.keyDown(input, { key: 'Enter', keyCode: 229 });
    expect(onSend).not.toHaveBeenCalled();
  });

  it('Composer_WhenOver4000Characters_DisablesSendAndShowsCount', async () => {
    const { onSend, input, write } = await setup();
    write(paragraph('a'.repeat(4001)));

    await waitFor(() => {
      expect(screen.getByText(/1 characters over the limit/)).toBeInTheDocument();
    });
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    expect(input).toHaveAttribute('aria-invalid', 'true');
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onSend).not.toHaveBeenCalled();
  });

  it('Composer_WhenExactly4000Characters_Sends', async () => {
    const { onSend, input, write } = await setup();
    write(paragraph('a'.repeat(4000)));
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Send' })).toBeEnabled();
    });
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onSend).toHaveBeenCalledOnce();
  });

  it('Composer_WhenBoldPressedWithSelection_MarksTheText', async () => {
    const { editor, write, blocks } = await setup();
    write(paragraph('bold me'));
    act(() => {
      editor.update(
        () => {
          $selectAll();
        },
        { discrete: true },
      );
    });

    fireEvent.click(screen.getByRole('button', { name: 'Bold' }));

    expect(blocks()).toEqual([
      { type: 'paragraph', children: [{ type: 'text', text: 'bold me', marks: [{ type: 'bold' }] }] },
    ]);
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Bold' })).toHaveAttribute('aria-pressed', 'true');
    });
  });

  it('Composer_WhenListAndQuoteAndCodeBlockPressed_ChangesTheBlock', async () => {
    const { editor, write, blocks } = await setup();
    const select = () => {
      act(() => {
        editor.update(
          () => {
            $selectAll();
          },
          { discrete: true },
        );
      });
    };
    write(paragraph('item'));
    select();
    fireEvent.click(screen.getByRole('button', { name: 'Bulleted list' }));
    expect(blocks().map((block) => block.type)).toEqual(['bulleted_list']);
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Bulleted list' })).toHaveAttribute('aria-pressed', 'true');
    });

    fireEvent.click(screen.getByRole('button', { name: 'Bulleted list' }));
    expect(blocks().map((block) => block.type)).toEqual(['paragraph']);

    select();
    fireEvent.click(screen.getByRole('button', { name: 'Quote' }));
    expect(blocks().map((block) => block.type)).toEqual(['quote']);

    select();
    fireEvent.click(screen.getByRole('button', { name: 'Code block' }));
    expect(blocks().map((block) => block.type)).toEqual(['code_block']);
  });

  it('Composer_WhenLinkAddressIsJavascript_RefusesIt', async () => {
    const { editor, write, blocks } = await setup();
    write(paragraph('link me'));
    act(() => {
      editor.update(
        () => {
          $selectAll();
        },
        { discrete: true },
      );
    });
    fireEvent.click(screen.getByRole('button', { name: 'Link' }));
    const address = screen.getByRole('textbox', { name: 'Link address' });

    fireEvent.change(address, { target: { value: 'javascript:alert(1)' } });
    fireEvent.keyDown(address, { key: 'Enter' });

    expect(screen.getByRole('alert')).toHaveTextContent('Enter a valid web or email address');
    expect(JSON.stringify(blocks())).not.toContain('marks');

    fireEvent.change(address, { target: { value: 'example.com' } });
    fireEvent.keyDown(address, { key: 'Enter' });

    expect(blocks()).toEqual([
      {
        type: 'paragraph',
        children: [
          { type: 'text', text: 'link me', marks: [{ type: 'link', href: 'https://example.com/' }] },
        ],
      },
    ]);
  });

  it('Composer_WhenCtrlKPressed_OpensTheLinkField', async () => {
    const { input } = await setup();
    fireEvent.keyDown(input, { key: 'k', ctrlKey: true });
    expect(await screen.findByRole('textbox', { name: 'Link address' })).toBeInTheDocument();
  });

  it('Composer_WhenUnderlineOrHighlightIsApplied_ClearsItSoTheEditorShowsWhatIsSent', async () => {
    const { editor, write, blocks } = await setup();
    write(paragraph('plain'));
    act(() => {
      editor.update(
        () => {
          $selectAll();
          const selection = $getSelection();
          if ($isRangeSelection(selection)) {
            selection.formatText('underline');
            selection.formatText('highlight');
            for (const node of selection.getNodes()) {
              if ($isTextNode(node)) node.setStyle('color: red');
            }
          }
        },
        { discrete: true },
      );
    });

    expect(blocks()).toEqual(paragraph('plain'));
    expect(
      editor.read(() => {
        const text = $getRoot().getFirstDescendant();
        return $isTextNode(text)
          ? [text.hasFormat('underline'), text.hasFormat('highlight'), text.getStyle()]
          : [];
      }),
    ).toEqual([false, false, '']);
  });

  it('Composer_WhenRendered_TheTextboxHasAPlaceholderForAssistiveTechnology', async () => {
    const { input } = await setup();
    expect(input).toHaveAttribute('aria-placeholder', 'Message #general');
  });

  it('Composer_WhenTabPressed_DoesNotCaptureTheKey', async () => {
    const { input, write } = await setup();
    write(paragraph('x'));
    const notPrevented = fireEvent.keyDown(input, { key: 'Tab' });
    expect(notPrevented).toBe(true);
  });

  it('Composer_WhenRendered_HasNoAccessibilityViolations', async () => {
    const { container, write } = await setup();
    write(paragraph('hello'));
    const results = await axe.run(container, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } },
    });
    expect(results.violations.map((violation) => `${violation.id}: ${violation.help}`)).toEqual([]);
  });
});

describe('Rich text composer limits', () => {
  it('Composer_WhenMoreThan50DistinctLinks_DisablesSendAndSaysWhy', async () => {
    const { write } = await setup();
    const children = Array.from({ length: 51 }, (_, index) => ({
      type: 'text' as const,
      text: `l${String(index)} `,
      marks: [{ type: 'link' as const, href: `https://example.com/${String(index)}` }],
    }));

    write([{ type: 'paragraph', children }]);

    await waitFor(() => {
      expect(screen.getByText(/51 different links/)).toBeTruthy();
    });
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
  });
});
