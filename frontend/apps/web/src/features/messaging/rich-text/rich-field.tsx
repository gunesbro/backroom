import { useEffect, useId, useImperativeHandle, useRef, useState, type KeyboardEvent, type Ref } from 'react';
import { $createLinkNode, $isLinkNode, $toggleLink } from '@lexical/link';
import { ListNode, registerList } from '@lexical/list';
import { createEmptyHistoryState, registerHistory } from '@lexical/history';
import {
  BOLD_ITALIC_STAR,
  BOLD_STAR,
  INLINE_CODE,
  ITALIC_STAR,
  ORDERED_LIST,
  QUOTE,
  STRIKETHROUGH,
  UNORDERED_LIST,
  registerMarkdownShortcuts,
} from '@lexical/markdown';
import { registerRichText } from '@lexical/rich-text';
import { $findMatchingParent } from '@lexical/utils';
import {
  $createTextNode,
  $getRoot,
  $getSelection,
  $isRangeSelection,
  CLEAR_HISTORY_COMMAND,
  SKIP_DOM_SELECTION_TAG,
  COMMAND_PRIORITY_HIGH,
  FORMAT_TEXT_COMMAND,
  INSERT_LINE_BREAK_COMMAND,
  INSERT_PARAGRAPH_COMMAND,
  KEY_ARROW_DOWN_COMMAND,
  KEY_ARROW_UP_COMMAND,
  KEY_BACKSPACE_COMMAND,
  KEY_DOWN_COMMAND,
  KEY_ENTER_COMMAND,
  KEY_ESCAPE_COMMAND,
  KEY_TAB_COMMAND,
  PASTE_COMMAND,
  TextNode,
  createEditor,
  type LexicalEditor,
  type TextFormatType,
} from 'lexical';
import { Icon, Toolbar, type IconName } from '@backroom/ui';
import { isComposingKey } from '@/shared/keyboard';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { hrefFromInput, type Block } from './blocks';
import {
  $codeFenceFromText,
  $flattenNestedList,
  $insertLine,
  $isPristine,
  $leaveCodeBlock,
  $pasteLines,
  $toggleBlock,
  $unformatAtLineStart,
  blockKindOf,
  type BlockKind,
} from './editing';
import { $emojiFromText, $textFromEmoji, EmojiNode } from './emoji-node';
import { $readBlocks, $writeBlocks, EDITOR_NODES } from './lexical-blocks';

/** The editor's content in our block schema. */
/** `composing`: an input method's composition is in progress (the text is not final yet). */
export type RichValue = { blocks: Block[]; composing?: boolean };

export type RichFieldHandle = {
  clear: () => void;
  /** Replaces the content (the composer puts a text back that it had set aside); the undo history starts anew. */
  setBlocks: (blocks: readonly Block[]) => void;
  /** Focus the field; `atEnd` puts the caret at the end of the content first (an edit starts there), otherwise it stays where it was. */
  focus: (options?: { atEnd?: boolean }) => void;
};

type ActiveState = {
  bold: boolean;
  italic: boolean;
  strikethrough: boolean;
  code: boolean;
  link: boolean;
  block: BlockKind;
};

const INACTIVE: ActiveState = {
  bold: false,
  italic: false,
  strikethrough: false,
  code: false,
  link: false,
  block: 'paragraph',
};

// Markdown-like shortcuts the design implies: `**bold**`, `*italic*`, `~~strike~~`, `` `code` ``, "- ", "* " and
// "1. " for lists and "> " for a quote. Three backticks open and close a code block as they are typed
// (`$codeFenceFromText`): the library's own shortcut waits for a space or Enter, and Enter sends. Headings and links
// are not part of the schema.
const SHORTCUTS = [
  BOLD_ITALIC_STAR,
  BOLD_STAR,
  ITALIC_STAR,
  STRIKETHROUGH,
  INLINE_CODE,
  UNORDERED_LIST,
  ORDERED_LIST,
  QUOTE,
];

const UNDO_DEPTH = 100;

/** True on phones and tablets, where the on-screen keyboard's Enter cannot be told from a real key. */
function touchFirst(): boolean {
  return (
    typeof window.matchMedia === 'function' &&
    window.matchMedia('(hover: none) and (pointer: coarse)').matches
  );
}

const DISALLOWED_FORMATS: readonly TextFormatType[] = [
  'underline',
  'highlight',
  'subscript',
  'superscript',
  'lowercase',
  'uppercase',
  'capitalize',
];

const THEME = {
  paragraph: 'bm-rt-line',
  text: {
    bold: 'bm-rt-bold',
    italic: 'bm-rt-italic',
    strikethrough: 'bm-rt-strike',
    code: 'bm-inline-code',
  },
  quote: 'bm-quote',
  code: 'bm-code-block',
  link: 'bm-rt-link',
  list: { ul: 'bm-rt-list', ol: 'bm-rt-list', listitem: 'bm-rt-item' },
};

function readActive(editor: LexicalEditor): ActiveState {
  return editor.read(() => {
    const selection = $getSelection();
    if (!$isRangeSelection(selection)) return INACTIVE;
    const block = blockKindOf(selection.anchor.getNode().getTopLevelElement());
    return {
      bold: selection.hasFormat('bold'),
      italic: selection.hasFormat('italic'),
      strikethrough: selection.hasFormat('strikethrough'),
      code: selection.hasFormat('code'),
      link: $findMatchingParent(selection.anchor.getNode(), $isLinkNode) !== null,
      block,
    };
  });
}

function sameActive(a: ActiveState, b: ActiveState): boolean {
  return (
    a.bold === b.bold &&
    a.italic === b.italic &&
    a.strikethrough === b.strikethrough &&
    a.code === b.code &&
    a.link === b.link &&
    a.block === b.block
  );
}

/** The link under the cursor, for the link field to start from. */
function currentHref(editor: LexicalEditor): string {
  return editor.read(() => {
    const selection = $getSelection();
    if (!$isRangeSelection(selection)) return '';
    return $findMatchingParent(selection.anchor.getNode(), $isLinkNode)?.getURL() ?? '';
  });
}

/**
 * The Lexical editor of the composer with its formatting toolbar (docs/design: Main, Thread). It is the only place
 * that imports the editor, so it loads with the composer's own chunk. Content leaves it only as our blocks.
 *
 * - Enter sends. Shift+Enter makes a new line: a paragraph, a list item, a quoted line or a line of a code block, and
 *   on an empty one of those it leaves the block (rich-text/editing.ts). Tab is not captured, so keyboard users can
 *   leave.
 * - The toolbar has one tab stop (arrow keys move inside), buttons show `aria-pressed`.
 */
export function RichField({
  label,
  placeholder,
  describedBy,
  invalid,
  onChange,
  onSubmit,
  initialBlocks,
  onCancel,
  onArrowUpWhenEmpty,
  toolbar = true,
  ref,
}: {
  label: string;
  /** The formatting toolbar is drawn; the keyboard shortcuts work either way. */
  toolbar?: boolean;
  placeholder: string;
  describedBy: string;
  invalid: boolean;
  onChange: (value: RichValue) => void;
  onSubmit: () => void;
  /**
   * The content to start with (editing a message). It is read once, when the editor is made; the field then reports
   * its own canonical form through `onChange` once, so an unchanged edit can be told from a changed one.
   */
  initialBlocks?: readonly Block[];
  /** Escape pressed in the editor (editing a message); without it Escape is left alone. */
  onCancel?: () => void;
  /** ArrowUp pressed in an empty editor (the composer: edit the newest own message). */
  onArrowUpWhenEmpty?: () => void;
  ref?: Ref<RichFieldHandle>;
}) {
  const t = useTranslate(messages);
  const rootRef = useRef<HTMLDivElement>(null);
  const editorRef = useRef<LexicalEditor | null>(null);
  const linkInputRef = useRef<HTMLInputElement>(null);
  const linkId = useId();
  const [active, setActive] = useState<ActiveState>(INACTIVE);
  const [empty, setEmpty] = useState(true);
  const [linkOpen, setLinkOpen] = useState(false);
  const [linkValue, setLinkValue] = useState('');
  const [linkInvalid, setLinkInvalid] = useState(false);
  // Callbacks change on every render of the parent; the editor is created once.
  const callbacks = useRef({ onChange, onSubmit, onCancel, onArrowUpWhenEmpty });
  useEffect(() => {
    callbacks.current = { onChange, onSubmit, onCancel, onArrowUpWhenEmpty };
  });
  const initial = useRef(initialBlocks);

  useImperativeHandle(ref, () => ({
    clear: () => {
      const editor = editorRef.current;
      if (!editor) return;
      editor.update(() => {
        $writeBlocks([]);
      });
      editor.dispatchCommand(CLEAR_HISTORY_COMMAND, undefined);
    },
    setBlocks: (blocks) => {
      const editor = editorRef.current;
      if (!editor) return;
      // With the focus elsewhere (the person may be typing in another field) the DOM selection stays where it is, so the
      // write cannot pull the focus into the editor; the caller focuses the field when it should. With the focus in
      // the editor the caret goes to the end of the new content.
      const inside = editor.getRootElement()?.contains(document.activeElement) === true;
      editor.update(
        () => {
          $writeBlocks(blocks);
          if (inside) $getRoot().selectEnd();
        },
        inside ? {} : { tag: SKIP_DOM_SELECTION_TAG },
      );
      editor.dispatchCommand(CLEAR_HISTORY_COMMAND, undefined);
    },
    focus: (options) => {
      const editor = editorRef.current;
      if (!editor) return;
      // The element takes the focus first, and Lexical puts the caret at the end after it: an editor with nothing in
      // it has no selection that would bring the focus along, and the other way round the caret would be left at the
      // start of the content by the element's own focus.
      const root = editor.getRootElement();
      if (root && !root.contains(document.activeElement)) root.focus({ preventScroll: true });
      // Whatever selection the element's own focus left (the browser puts it at the start of the content, and when
      // Lexical reads it varies) must not decide where an edit starts: the caret goes to the end explicitly.
      if (options?.atEnd) {
        editor.update(
          () => {
            const content = $getRoot();
            if (content.getChildrenSize() > 0) content.selectEnd();
          },
          { discrete: true },
        );
      }
      editor.focus(undefined, { defaultSelection: 'rootEnd' });
    },
  }));

  const openLink = () => {
    const editor = editorRef.current;
    if (!editor) return;
    setLinkValue(currentHref(editor));
    setLinkInvalid(false);
    setLinkOpen(true);
  };

  useEffect(() => {
    if (linkOpen) linkInputRef.current?.focus();
  }, [linkOpen]);

  useEffect(() => {
    const element = rootRef.current;
    if (!element) return;
    const editor = createEditor({
      namespace: 'composer',
      nodes: [...EDITOR_NODES],
      theme: THEME,
      onError: (error) => {
        throw error;
      },
    });
    editorRef.current = editor;
    editor.setRootElement(element);
    // Lexical leaves making its root editable to the host (its React component sets the attribute); without it the
    // field takes no focus and shows no caret.
    element.setAttribute('contenteditable', editor.isEditable() ? 'true' : 'false');
    editor.update(
      () => {
        $writeBlocks(initial.current ?? []);
      },
      { discrete: true },
    );
    if (initial.current) {
      const canonical = editor.getEditorState().read($readBlocks);
      setEmpty(editor.getEditorState().read($isPristine));
      callbacks.current.onChange({ blocks: canonical });
    }
    const insertLine = () => {
      $insertLine();
      return true;
    };
    const unregister = [
      editor.registerEditableListener((editable) => {
        element.setAttribute('contenteditable', editable ? 'true' : 'false');
      }),
      registerRichText(editor),
      registerList(editor),
      // Undo is bounded: 100 steps.
      registerHistory(editor, createEmptyHistoryState(), 300, undefined, undefined, UNDO_DEPTH),
      // What cannot be sent is not shown: only bold, italic, strike and code survive (Ctrl+U, pasted styles).
      editor.registerNodeTransform(TextNode, (node) => {
        for (const format of DISALLOWED_FORMATS) {
          if (node.hasFormat(format)) node.toggleFormat(format);
        }
        if (node.getStyle() !== '') node.setStyle('');
      }),
      // Emoji are drawn as images, however they got here: typed, pasted or picked.
      editor.registerNodeTransform(TextNode, $emojiFromText),
      editor.registerNodeTransform(EmojiNode, $textFromEmoji),
      editor.registerNodeTransform(TextNode, $codeFenceFromText),
      editor.registerNodeTransform(ListNode, $flattenNestedList),
      registerMarkdownShortcuts(editor, SHORTCUTS),
      editor.registerCommand(
        KEY_ENTER_COMMAND,
        (event) => {
          // The input method owns a key that confirms its composition: swallow it, as the editor itself does on
          // WebKit, so it neither sends nor reaches the default handler, which would add an empty line.
          if (event && isComposingKey(event)) return true;
          // Only a real Enter key sends, and only where a keyboard is the main input: without a key event (a
          // virtual keyboard, an input method) and on touch devices Enter makes a line, and the button sends.
          if (event && !event.shiftKey && !touchFirst()) {
            event.preventDefault();
            callbacks.current.onSubmit();
            return true;
          }
          event?.preventDefault();
          $insertLine();
          return true;
        },
        COMMAND_PRIORITY_HIGH,
      ),
      // Virtual keyboards ask for a paragraph or a line break through input events, with no key: the same line rules.
      editor.registerCommand(INSERT_PARAGRAPH_COMMAND, insertLine, COMMAND_PRIORITY_HIGH),
      editor.registerCommand(INSERT_LINE_BREAK_COMMAND, insertLine, COMMAND_PRIORITY_HIGH),
      editor.registerCommand(
        PASTE_COMMAND,
        (event) => {
          const text = 'clipboardData' in event ? event.clipboardData?.getData('text/plain') : undefined;
          if (!text || !$pasteLines(text)) return false;
          event.preventDefault();
          return true;
        },
        COMMAND_PRIORITY_HIGH,
      ),
      // The editor must not trap the keyboard: Tab leaves it (the browser moves the focus), nothing is indented.
      editor.registerCommand(KEY_TAB_COMMAND, () => true, COMMAND_PRIORITY_HIGH),
      editor.registerCommand(
        KEY_BACKSPACE_COMMAND,
        (event) => {
          if (!$unformatAtLineStart()) return false;
          event.preventDefault();
          return true;
        },
        COMMAND_PRIORITY_HIGH,
      ),
      ...([KEY_ARROW_DOWN_COMMAND, KEY_ARROW_UP_COMMAND] as const).map((command) =>
        editor.registerCommand(
          command,
          (event) => {
            // Only the plain key: with a modifier it selects, jumps or belongs to the system.
            if (event.shiftKey || event.ctrlKey || event.altKey || event.metaKey) return false;
            if (command === KEY_ARROW_UP_COMMAND && callbacks.current.onArrowUpWhenEmpty && $isPristine()) {
              event.preventDefault();
              callbacks.current.onArrowUpWhenEmpty();
              return true;
            }
            if (!$leaveCodeBlock(command === KEY_ARROW_DOWN_COMMAND ? 'down' : 'up')) return false;
            event.preventDefault();
            return true;
          },
          COMMAND_PRIORITY_HIGH,
        ),
      ),
      editor.registerCommand(
        KEY_ESCAPE_COMMAND,
        (event) => {
          const cancel = callbacks.current.onCancel;
          if (!cancel) return false;
          event.preventDefault();
          cancel();
          return true;
        },
        COMMAND_PRIORITY_HIGH,
      ),
      editor.registerCommand(
        KEY_DOWN_COMMAND,
        (event) => {
          if (
            (event.ctrlKey || event.metaKey) &&
            !event.shiftKey &&
            !event.altKey &&
            event.key.toLowerCase() === 'k'
          ) {
            event.preventDefault();
            setLinkValue(currentHref(editor));
            setLinkInvalid(false);
            setLinkOpen(true);
            return true;
          }
          return false;
        },
        COMMAND_PRIORITY_HIGH,
      ),
      editor.registerUpdateListener(({ editorState, dirtyElements, dirtyLeaves }) => {
        const next = readActive(editor);
        setActive((current) => (sameActive(current, next) ? current : next));
        if (dirtyElements.size === 0 && dirtyLeaves.size === 0) return; // only the selection moved
        const blocks = editorState.read($readBlocks);
        // An empty quote, list or code block is no content yet, but the placeholder would sit beside its marker.
        setEmpty(editorState.read($isPristine));
        callbacks.current.onChange({ blocks, composing: editor.isComposing() });
      }),
    ];
    return () => {
      for (const off of unregister) off();
      editor.setRootElement(null);
      editorRef.current = null;
    };
  }, []);

  const run = (action: (editor: LexicalEditor) => void) => {
    const editor = editorRef.current;
    if (!editor) return;
    action(editor);
    editor.focus();
  };
  const format = (type: TextFormatType) => {
    run((editor) => editor.dispatchCommand(FORMAT_TEXT_COMMAND, type));
  };
  const block = (kind: Exclude<BlockKind, 'paragraph'>) => {
    run((editor) => {
      editor.update(() => {
        $toggleBlock(kind);
      });
    });
  };

  const applyLink = () => {
    const href = hrefFromInput(linkValue);
    if (!href) {
      setLinkInvalid(true);
      return;
    }
    const editor = editorRef.current;
    if (!editor) return;
    editor.update(() => {
      const selection = $getSelection();
      if (!$isRangeSelection(selection)) return;
      if (selection.isCollapsed() && !$findMatchingParent(selection.anchor.getNode(), $isLinkNode)) {
        // Nothing selected: the address itself becomes the link text.
        const link = $createLinkNode(href);
        link.append($createTextNode(href));
        selection.insertNodes([link]);
      } else {
        $toggleLink(href);
      }
    });
    closeLink();
  };
  const removeLink = () => {
    editorRef.current?.update(() => {
      $toggleLink(null);
    });
    closeLink();
  };
  const closeLink = () => {
    setLinkOpen(false);
    editorRef.current?.focus();
  };
  const linkKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === 'Enter' && !isComposingKey(event.nativeEvent)) {
      // Never submit the composer from here.
      event.preventDefault();
      applyLink();
    } else if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      closeLink();
    }
  };

  const button = (
    key: string,
    name: string,
    content: React.ReactNode,
    pressed: boolean,
    onClick: () => void,
    shortcut?: string,
  ) => (
    <button
      key={key}
      type="button"
      aria-label={name}
      title={shortcut ? `${name} (${shortcut})` : name}
      aria-pressed={pressed}
      // Keep the focus (and so the selection) in the editor while a button is pressed.
      onMouseDown={(event) => {
        event.preventDefault();
      }}
      onClick={onClick}
    >
      {content}
    </button>
  );
  const icon = (name: IconName) => <Icon name={name} size={16} />;
  const letter = (key: string, text: string) => (
    <span className={`bm-format__${key}`} aria-hidden="true">
      {text}
    </span>
  );

  return (
    <>
      {toolbar && (
        <Toolbar label={t('formatting')} className="bm-format">
          <span className="bm-format__group">
            {button(
              'bold',
              t('bold'),
              letter('bold', 'B'),
              active.bold,
              () => {
                format('bold');
              },
              'Ctrl+B',
            )}
            {button(
              'italic',
              t('italic'),
              letter('italic', 'I'),
              active.italic,
              () => {
                format('italic');
              },
              'Ctrl+I',
            )}
            {button(
              'strikethrough',
              t('strikethrough'),
              letter('strikethrough', 'S'),
              active.strikethrough,
              () => {
                format('strikethrough');
              },
            )}
          </span>
          <span className="bm-format__group">
            <span className="bm-format__sep" aria-hidden="true" />
            {button('link', t('link'), icon('link'), active.link, openLink, 'Ctrl+K')}
            {button('bulletedList', t('bulletedList'), icon('bulletList'), active.block === 'bullet', () => {
              block('bullet');
            })}
            {button(
              'numberedList',
              t('numberedList'),
              icon('numberedList'),
              active.block === 'number',
              () => {
                block('number');
              },
            )}
            {button('quote', t('quote'), icon('quote'), active.block === 'quote', () => {
              block('quote');
            })}
          </span>
          <span className="bm-format__group">
            <span className="bm-format__sep" aria-hidden="true" />
            {button('code', t('code'), icon('code'), active.code, () => {
              format('code');
            })}
            {button('codeBlock', t('codeBlock'), icon('codeBlock'), active.block === 'code', () => {
              block('code');
            })}
          </span>
        </Toolbar>
      )}
      {linkOpen && (
        <div className="bm-link-field" role="group" aria-label={t('link')}>
          <input
            ref={linkInputRef}
            type="text"
            inputMode="url"
            autoComplete="off"
            spellCheck={false}
            aria-label={t('linkAddress')}
            aria-invalid={linkInvalid ? true : undefined}
            aria-describedby={linkInvalid ? `${linkId}-error` : undefined}
            placeholder="https://"
            value={linkValue}
            onChange={(event) => {
              setLinkValue(event.target.value);
              setLinkInvalid(false);
            }}
            onKeyDown={linkKeyDown}
          />
          <button type="button" onClick={applyLink}>
            {t('linkApply')}
          </button>
          {active.link && (
            <button type="button" onClick={removeLink}>
              {t('linkRemove')}
            </button>
          )}
          <button type="button" onClick={closeLink}>
            {t('cancel')}
          </button>
          {linkInvalid && (
            <p id={`${linkId}-error`} className="bm-link-field__error" role="alert">
              {t('linkInvalid')}
            </p>
          )}
        </div>
      )}
      <div className="bm-rt">
        {empty && (
          <span className="bm-rt__placeholder" aria-hidden="true">
            {placeholder}
          </span>
        )}
        <div
          ref={rootRef}
          className="bm-composer__input bm-rt__input"
          role="textbox"
          aria-multiline="true"
          aria-placeholder={placeholder}
          aria-label={label}
          aria-describedby={describedBy}
          aria-invalid={invalid ? true : undefined}
        />
      </div>
    </>
  );
}
