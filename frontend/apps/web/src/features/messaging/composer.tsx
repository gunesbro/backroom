import {
  Suspense,
  lazy,
  useEffect,
  useId,
  useImperativeHandle,
  useRef,
  useState,
  type KeyboardEvent,
  type ClipboardEvent,
  type DragEvent,
  type ReactNode,
  type Ref,
  type SubmitEvent,
} from 'react';
import { Icon, SoonButton, Toolbar, type IconName } from '@backroom/ui';
import { isComposingKey } from '@/shared/keyboard';
import { useLocale, useTranslate } from '@/shared/locale';
import { config } from '@/config';
import { messages } from './messages';
import {
  MAX_BLOCKS_JSON_BYTES,
  MAX_LINKS,
  blocksJsonBytes,
  blocksToText,
  distinctWebLinks,
  hasLostStyles,
  type Block,
} from './rich-text/blocks';
import type { RichFieldHandle, RichValue } from './rich-text/rich-field';
import type { ComposerPolls } from './polls/poll-menu';
import { QuotaLine } from './attachments/quota-line';
import { attachmentMessages } from './attachments/attachments-messages';
import type { Attachment } from './attachments/types';
import { useAttachmentUploads, type ComposerAttachments } from './attachments/use-attachment-uploads';
import { ScheduleMenu, type OffHours } from './scheduled/schedule-menu';
import { scheduledMessages } from './scheduled/scheduled-messages';
import { toSendAt } from './scheduled/times';
import { whenText } from './scheduled/when-text';
import { MAX_FILE_BYTES } from './attachments/format';
import { blocksToFileText, longTextFile } from './attachments/long-text';
import { LongTextNote, LongTextOffer } from './attachments/long-text-offer';
import { COUNTER_FROM_REMAINING, MAX_MESSAGE_LENGTH, normalizeMessageText } from './text';

type SoonKey =
  | 'bold'
  | 'italic'
  | 'strikethrough'
  | 'link'
  | 'bulletedList'
  | 'numberedList'
  | 'quote'
  | 'code'
  | 'codeBlock'
  | 'addMenu'
  | 'toggleFormatting'
  | 'emoji'
  | 'mention'
  | 'attachFile';

/** The poll menu and its texts load only with the polls flag on (nothing of them is in the page otherwise). */
const PollMenu = lazy(() => import('./polls/poll-menu').then(({ PollMenu: menu }) => ({ default: menu })));

/** The tray of files (their rows, states and texts) loads only when a file was chosen. */
const AttachmentTray = lazy(() =>
  import('./attachments/attachment-tray').then(({ AttachmentTray: tray }) => ({ default: tray })),
);

/** What the composer set aside when the text became a file: it comes back if the file goes away unsent. */
type SetAside = { key: string; name: string; value: string; blocks: Block[] };

/** The editor and Lexical load as their own chunk, only when the rich text flag is on. */
/** Stands in for the rich text field while it loads: the toolbar row and the input at their final height, so the page does not move when the field arrives. */
export function RichFieldPlaceholder() {
  return (
    <div className="bm-rt-loading" aria-busy="true">
      <div className="bm-format" aria-hidden="true">
        <span className="bm-format__reserve" />
      </div>
      <div className="bm-composer__input bm-rt__input" />
    </div>
  );
}

const RichField = lazy(() =>
  import('./rich-text/rich-field').then(({ RichField: field }) => ({ default: field })),
);

/** The formatting toolbar in groups (docs/design: Main); formatting comes in Phase 2. */
const FORMATS: readonly (readonly { key: SoonKey; icon?: IconName; text?: string }[])[] = [
  [
    { key: 'bold', text: 'B' },
    { key: 'italic', text: 'I' },
    { key: 'strikethrough', text: 'S' },
  ],
  [
    { key: 'link', icon: 'link' },
    { key: 'bulletedList', icon: 'bulletList' },
    { key: 'numberedList', icon: 'numberedList' },
    { key: 'quote', icon: 'quote' },
  ],
  [
    { key: 'code', icon: 'code' },
    { key: 'codeBlock', icon: 'codeBlock' },
  ],
];

/** Stands for the name inside the translated text of the reply bar. */
const NAME_MARK = '\u0001';

/** What the composer's owner can ask of it. */
export type ComposerHandle = { focus: () => void };

/** "Gönderimi zamanla" (Phase 2 step 18): how the composer schedules what it holds; absent with the feature off. */
export type ComposerSchedule = {
  /** Schedules the text (and the blocks, with the rich text editor); answers an error text, or nothing when it worked. */
  onSchedule: (text: string, blocks: Block[] | undefined, sendAt: string) => Promise<string | undefined>;
  /** The people outside working hours (a DM): the menu offers the start of their day first. */
  offHours?: OffHours | undefined;
  /** The composer got focus or the menu opened: the cue to read who is outside working hours. */
  onActive?: (() => void) | undefined;
};

/** The message being replied to, as the bar above the composer shows it. */
export type ReplyBar = { name: string; text: string };

/**
 * docs/design: Main, the composer: the formatting toolbar, the text and a bar with the add menu, formatting, emoji,
 * mention and file buttons (all for Phase 2), the keyboard hint and the send button.
 *
 * Enter sends, Shift+Enter makes a new line. The count is of the normalized text, as the server counts it; over the
 * limit nothing is sent (longer text becomes a file attachment in Phase 2).
 */
export function Composer({
  channelName,
  onSend,
  focusOnMount = false,
  onEditLast,
  reply,
  onCancelReply,
  onTyping,
  compact = false,
  label,
  placeholder,
  extra,
  schedule,
  polls,
  attachments,
  ref,
}: {
  channelName: string;
  /**
   * The smaller composer of a thread: the formatting toolbar starts closed and the "Aa" button opens and closes it
   * (docs/contracts/phase-2.md, "Rich text").
   */
  compact?: boolean;
  /** The field's accessible name and placeholder, when they are not the channel's. */
  label?: string | undefined;
  placeholder?: string | undefined;
  /** Something between the field and the bar of tools (the thread's "send to the channel too" box). */
  extra?: ReactNode;
  /** The schedule menu next to the send button (docs/design: MsgExtras). */
  schedule?: ComposerSchedule | undefined;
  /** The "+" menu's "Anket" entry (Phase 2 step 19); without it the button is a passive one. */
  polls?: ComposerPolls | undefined;
  /**
   * The attach button, drag and drop and paste (Phase 2 step 22): where the files go. Without it the button is a passive
   * one. A message may be only files (then its text is empty).
   */
  attachments?: ComposerAttachments | undefined;
  /** Takes keyboard focus when it appears: it replaces the control that had it (the bar that offers to join). */
  focusOnMount?: boolean;
  /** Gets the normalized text and, with the rich text editor, the blocks, and the ready files when there are any. */
  onSend: (text: string, blocks?: Block[], attachments?: Attachment[]) => void;
  /** ArrowUp in the empty rich text field: edit the person's newest message (absent without message editing). */
  onEditLast?: (() => void) | undefined;
  /** The message the next one replies to: a bar above the field says so (docs/design: Main, `.rbar`). */
  reply?: ReplyBar | undefined;
  /** The close button and Escape in the field end the reply. */
  onCancelReply?: (() => void) | undefined;
  /**
   * The text changed to something non-empty (not by an input method's composition steps, not by a key that changes
   * nothing). The owner throttles; this fires on every such change.
   */
  onTyping?: (() => void) | undefined;
  ref?: Ref<ComposerHandle>;
}) {
  const t = useTranslate(messages);
  const ts = useTranslate(scheduledMessages);
  const ta = useTranslate(attachmentMessages);
  const uploads = useAttachmentUploads(attachments);
  const fileInput = useRef<HTMLInputElement>(null);
  const [dropping, setDropping] = useState(false);
  const dragDepth = useRef(0);
  const locale = useLocale();
  const counterId = useId();
  const hintId = useId();
  const replyId = useId();
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const formRef = useRef<HTMLFormElement>(null);
  const richRef = useRef<RichFieldHandle>(null);
  useImperativeHandle(ref, () => ({
    focus: () => {
      if (config.richTextEnabled) richRef.current?.focus();
      else inputRef.current?.focus();
    },
  }));
  const rich = config.richTextEnabled;
  const [formatOpen, setFormatOpen] = useState(!compact);
  const [value, setValue] = useState('');
  const [blocks, setBlocks] = useState<Block[]>([]);
  // The rich field reports selection changes too: only a change of the text counts as typing.
  const lastText = useRef('');

  // The count is of the text the server derives from the blocks, so the composer's count is the server's.
  const text = rich ? blocksToText(blocks) : normalizeMessageText(value);
  const remaining = MAX_MESSAGE_LENGTH - text.length;
  const tooLarge = rich && blocksJsonBytes(blocks) > MAX_BLOCKS_JSON_BYTES;
  const links = rich ? distinctWebLinks(blocks) : 0;
  const tooManyLinks = links > MAX_LINKS;
  const over = remaining < 0 || tooLarge || tooManyLinks;
  const files = uploads.ready;
  // Files alone are a message; sending waits for every file to be ready, and for failed ones to be removed or tried again.
  const canSend = (text.length > 0 || files.length > 0) && !over && !uploads.busy && !uploads.failed;

  // Long text (Phase 2 step 25): over the limit the person may send the text as a .txt file. The text is set aside, not
  // dropped: it comes back with "Put the text back", when the file is removed, or when the file cannot be added.
  const [setAside, setSetAside] = useState<SetAside | undefined>();
  const [restoredAs, setRestoredAs] = useState<string | undefined>();
  const offered =
    attachments !== undefined &&
    setAside === undefined &&
    text.length > MAX_MESSAGE_LENGTH &&
    text.length * 3 <= MAX_FILE_BYTES &&
    uploads.canAdd;

  useEffect(() => {
    if (!focusOnMount) return;
    if (config.richTextEnabled) richRef.current?.focus();
    else inputRef.current?.focus();
  }, [focusOnMount]);

  // What the field holds goes away after a send or a schedule.
  const clear = () => {
    if (rich) {
      richRef.current?.clear();
      setBlocks([]);
      lastText.current = '';
      richRef.current?.focus();
      return;
    }
    setValue('');
    // Sending with the button must not take the keyboard away from the field.
    inputRef.current?.focus();
  };

  // The content as it is now, for a schedule that finishes later: it clears the field only if nothing was typed meanwhile.
  const latestText = useRef(text);
  const latestContent = useRef({ value, blocks });
  useEffect(() => {
    latestText.current = text;
    latestContent.current = { value, blocks };
  });
  // Set at once (not by a render): a second Enter or click right after the first must not send or schedule again.
  const scheduleRunning = useRef(false);

  const submit = () => {
    if (!canSend || scheduleRunning.current) return;
    setScheduleNote(undefined);
    // The file is sent: what was set aside is in it now.
    settingAside.current = false;
    setSetAside(undefined);
    setRestoredAs(undefined);
    if (files.length > 0) onSend(text, rich ? blocks : undefined, [...files]);
    else if (rich) onSend(text, blocks);
    else onSend(text);
    uploads.clear();
    clear();
  };

  // The outcome of the last schedule: what it did, or why it did not (the text stays in the field then).
  const [scheduleNote, setScheduleNote] = useState<{ text: string; failed: boolean } | undefined>();
  const [scheduling, setScheduling] = useState(false);
  const scheduleAt = async (time: Date): Promise<string | undefined> => {
    if (!schedule || !canSend || scheduleRunning.current) return undefined;
    scheduleRunning.current = true;
    setScheduling(true);
    const failure = await schedule.onSchedule(text, rich ? blocks : undefined, toSendAt(time));
    scheduleRunning.current = false;
    setScheduling(false);
    if (failure) {
      setScheduleNote({ text: failure, failed: true });
      return failure;
    }

    setScheduleNote({
      text: ts('scheduledAt', { when: whenText(time, locale, new Date(), ts) }),
      failed: false,
    });
    // What was typed while the schedule was on its way stays: only the text that was scheduled goes away.
    if (latestText.current === text) clear();
    return undefined;
  };

  // Files come in by the button, a drop on the composer or a paste (a screenshot or a copied file).
  const carriesFiles = (transfer: DataTransfer | null) => transfer?.types.includes('Files') === true;
  const dragEnter = (event: DragEvent) => {
    if (!attachments || !carriesFiles(event.dataTransfer)) return;
    dragDepth.current += 1;
    setDropping(true);
  };
  const dragOver = (event: DragEvent) => {
    if (attachments && carriesFiles(event.dataTransfer)) event.preventDefault();
  };
  const dragLeave = (event: DragEvent) => {
    if (!attachments || !carriesFiles(event.dataTransfer)) return;
    dragDepth.current = Math.max(0, dragDepth.current - 1);
    if (dragDepth.current === 0) setDropping(false);
  };
  const drop = (event: DragEvent) => {
    if (!attachments || !carriesFiles(event.dataTransfer)) return;
    event.preventDefault();
    dragDepth.current = 0;
    setDropping(false);
    uploads.add([...event.dataTransfer.files]);
  };
  const paste = (event: ClipboardEvent) => {
    const pasted = event.clipboardData.files;
    // Text that comes with the file (copied from a page or a document) stays text.
    if (!attachments || pasted.length === 0 || event.clipboardData.types.includes('text/plain')) return;
    event.preventDefault();
    uploads.add([...pasted]);
  };

  // The offer was accepted: the text becomes a file (named after its first words) and the field is emptied for a short message.
  // Set at once: a second click before the next render must not attach the text again.
  const settingAside = useRef(false);
  const sendAsFile = () => {
    if (settingAside.current) return;
    const content = latestContent.current;
    // The name comes from the visible text (no markers, no link addresses); the file keeps the richer text.
    const file = longTextFile(
      rich ? blocksToFileText(content.blocks) : text,
      locale,
      ta('longTextDefaultName'),
      text,
    );
    const [key] = uploads.add([file]);
    // Refused (no room left): the text stays where it is, the tray says why.
    if (key === undefined) return;
    settingAside.current = true;
    setSetAside({ key, name: file.name, value: content.value, blocks: content.blocks });
    setRestoredAs(undefined);
    clear();
  };

  // Puts the caret back only where it was: not when the person went to another field meanwhile.
  const focusHere = (focus: () => void) => {
    const active = document.activeElement;
    if (!active || active === document.body || formRef.current?.contains(active)) focus();
  };

  // The text comes back in front of whatever was typed meanwhile (the short message), so nothing is lost either way.
  const putTextBack = (aside: SetAside) => {
    const now = latestContent.current;
    settingAside.current = false;
    setSetAside(undefined);
    if (rich) {
      const next = [...aside.blocks, ...now.blocks];
      richRef.current?.setBlocks(next);
      setBlocks(next);
      lastText.current = blocksToText(next);
      setRestoredAs(lastText.current);
      focusHere(() => richRef.current?.focus({ atEnd: true }));
    } else {
      const rest = normalizeMessageText(now.value);
      const next = rest === '' ? aside.value : `${aside.value}\n\n${rest}`;
      setValue(next);
      setRestoredAs(normalizeMessageText(next));
      focusHere(() => inputRef.current?.focus());
    }
  };
  const putBackRef = useRef(putTextBack);
  useEffect(() => {
    putBackRef.current = putTextBack;
  });
  // The file went away without being sent (removed or cancelled in the tray): the text it held comes back.
  const fileGone = setAside !== undefined && !uploads.items.some((item) => item.key === setAside.key);
  useEffect(() => {
    if (fileGone) putBackRef.current(setAside);
  }, [fileGone, setAside]);

  // One polite status, whose words change only when the situation does (never with the keystrokes).
  const longTextStatus = setAside
    ? ta('longTextConverted', { name: setAside.name })
    : restoredAs !== undefined && restoredAs === text
      ? ta('longTextRestored')
      : offered
        ? ta('longTextOffer')
        : '';

  const keyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    // Enter that confirms an input method's composition is not a send.
    if (event.key === 'Enter' && !event.shiftKey && !isComposingKey(event.nativeEvent)) {
      event.preventDefault();
      submit();
    } else if (event.key === 'Escape' && reply && onCancelReply) {
      event.preventDefault();
      onCancelReply();
    }
  };

  const showCounter = remaining <= COUNTER_FROM_REMAINING || tooLarge || tooManyLinks;
  // The reply bar is part of the field's description, so focusing the field says whom it replies to.
  const describedBy = [reply ? replyId : '', hintId, showCounter ? counterId : ''].filter(Boolean).join(' ');
  // The bar's words come as one text with the name in it: the name is set in bold, wherever the language puts it.
  const replyParts = reply ? t('replyingTo', { name: NAME_MARK }).split(NAME_MARK) : [];
  const soon = t('soon');
  const passive = (key: SoonKey, content: ReactNode, className?: string) => (
    <SoonButton key={key} label={t(key)} soon={soon} className={className}>
      {content}
    </SoonButton>
  );
  return (
    <form
      ref={formRef}
      className={[
        compact ? 'bm-composer bm-composer--compact' : 'bm-composer',
        dropping ? 'bm-composer--dropping' : '',
      ]
        .filter(Boolean)
        .join(' ')}
      onDragEnter={dragEnter}
      onDragOver={dragOver}
      onDragLeave={dragLeave}
      onDrop={drop}
      onPaste={paste}
      onSubmit={(event: SubmitEvent<HTMLFormElement>) => {
        event.preventDefault();
        submit();
      }}
      onFocus={schedule?.onActive}
    >
      {reply && (
        <div className="bm-replybar">
          <Icon name="reply" size={14} />
          {/* The field is described by this text only, not by the close button. */}
          <span id={replyId} className="bm-replybar__what">
            <span>
              {replyParts[0]}
              <b>{reply.name}</b>
              {replyParts[1]}
            </span>
            {/* No excerpt while the original is not in the view (a jump's window in the history). */}
            {reply.text !== '' && <span className="bm-replybar__text">· {reply.text}</span>}
          </span>
          <button
            type="button"
            aria-label={t('cancelReply')}
            title={t('cancelReply')}
            onClick={onCancelReply}
          >
            <Icon name="close" size={14} />
          </button>
        </div>
      )}
      {rich ? (
        <Suspense fallback={<RichFieldPlaceholder />}>
          <RichField
            ref={richRef}
            label={label ?? t('composerLabel', { name: channelName })}
            placeholder={placeholder ?? t('composerPlaceholder', { name: channelName })}
            describedBy={describedBy}
            invalid={over}
            toolbar={formatOpen}
            onChange={(next: RichValue) => {
              setBlocks(next.blocks);
              const nextText = blocksToText(next.blocks);
              if (nextText !== lastText.current && nextText.trim() !== '' && next.composing !== true)
                onTyping?.();
              lastText.current = nextText;
            }}
            onSubmit={submit}
            {...(onEditLast ? { onArrowUpWhenEmpty: onEditLast } : {})}
            {...(reply && onCancelReply ? { onCancel: onCancelReply } : {})}
          />
        </Suspense>
      ) : (
        <>
          {formatOpen && (
            <Toolbar label={t('formatting')} className="bm-format">
              {FORMATS.map((group, index) => (
                <span key={group[0]?.key} className="bm-format__group">
                  {index > 0 && <span className="bm-format__sep" aria-hidden="true" />}
                  {group.map((item) =>
                    passive(
                      item.key,
                      item.icon ? (
                        <Icon name={item.icon} size={16} />
                      ) : (
                        <span className={`bm-format__${item.key}`} aria-hidden="true">
                          {item.text}
                        </span>
                      ),
                    ),
                  )}
                </span>
              ))}
            </Toolbar>
          )}
          <textarea
            ref={inputRef}
            className="bm-composer__input"
            aria-label={label ?? t('composerLabel', { name: channelName })}
            aria-describedby={describedBy}
            aria-invalid={over ? true : undefined}
            placeholder={placeholder ?? t('composerPlaceholder', { name: channelName })}
            rows={1}
            value={value}
            onChange={(event) => {
              setValue(event.target.value);
              const input = event.nativeEvent as InputEvent;
              if (
                event.target.value.trim() !== '' &&
                !input.isComposing &&
                input.inputType !== 'insertCompositionText'
              )
                onTyping?.();
            }}
            onKeyDown={keyDown}
          />
        </>
      )}
      {extra}
      {dropping && (
        <p className="bm-composer__drop" aria-hidden="true">
          {ta('dropHint')}
        </p>
      )}
      {(uploads.items.length > 0 || uploads.notice) && (
        <Suspense fallback={null}>
          <AttachmentTray uploads={uploads} scheduleNote={schedule !== undefined} />
        </Suspense>
      )}
      {offered && <LongTextOffer lostStyles={rich && hasLostStyles(blocks)} onAccept={sendAsFile} />}
      {setAside && (
        <LongTextNote
          name={setAside.name}
          onUndo={() => {
            uploads.remove(setAside.key);
          }}
        />
      )}
      {attachments && (
        <p className="ph-visually-hidden" role="status">
          {longTextStatus}
        </p>
      )}
      {scheduleNote && (
        <p
          className={scheduleNote.failed ? 'bm-composer__note bm-composer__note--error' : 'bm-composer__note'}
          role={scheduleNote.failed ? 'alert' : 'status'}
        >
          {scheduleNote.text}
        </p>
      )}
      <div className="bm-composer__bar">
        <Toolbar label={t('messageTools')} className="bm-composer__tools">
          {polls ? (
            <Suspense fallback={passive('addMenu', <Icon name="plus" />, 'bm-composer__plus')}>
              <PollMenu polls={polls} className="bm-composer__plus" />
            </Suspense>
          ) : (
            passive('addMenu', <Icon name="plus" />, 'bm-composer__plus')
          )}
          {compact ? (
            <button
              type="button"
              className="bm-composer__toggle"
              aria-label={t('toggleFormatting')}
              title={t('toggleFormatting')}
              aria-pressed={formatOpen}
              onClick={() => {
                setFormatOpen((open) => !open);
              }}
            >
              <span className="bm-composer__aa" aria-hidden="true">
                Aa
              </span>
            </button>
          ) : (
            passive(
              'toggleFormatting',
              <span className="bm-composer__aa" aria-hidden="true">
                Aa
              </span>,
            )
          )}
          {passive('emoji', <Icon name="smile" />)}
          {passive('mention', <Icon name="mention" />)}
          {attachments ? (
            <>
              <button
                type="button"
                className="bm-composer__toggle"
                aria-label={ta('attachFile')}
                title={`${ta('attachFile')} · ${ta('limitHint')}`}
                onClick={() => {
                  fileInput.current?.click();
                }}
              >
                <Icon name="attach" />
              </button>
              <input
                ref={fileInput}
                type="file"
                multiple
                hidden
                tabIndex={-1}
                aria-hidden="true"
                onChange={(event) => {
                  uploads.add([...(event.target.files ?? [])]);
                  // The same file can be chosen again after it was removed.
                  event.target.value = '';
                }}
              />
            </>
          ) : (
            passive('attachFile', <Icon name="attach" />)
          )}
        </Toolbar>
        <div className="bm-composer__meta">
          {showCounter ? (
            <p
              id={counterId}
              className={over ? 'bm-counter bm-counter--over' : 'bm-counter'}
              role={over ? 'status' : undefined}
            >
              {tooManyLinks
                ? t('linksLimit', { count: links })
                : tooLarge
                  ? t('formattingTooLarge')
                  : over
                    ? t('charactersOver', { count: -remaining })
                    : t('charactersLeft', { count: remaining })}
            </p>
          ) : null}
          <p id={hintId} className="bm-composer__hint">
            {t('composerHint')}
          </p>
          {attachments && config.planLimitsEnabled && <QuotaLine orgId={attachments.orgId} />}
        </div>
        {schedule && (
          <ScheduleMenu
            disabled={!canSend || uploads.items.length > 0}
            busy={scheduling}
            offHours={schedule.offHours}
            schedule={scheduleAt}
            onOpenChange={(open) => {
              if (open) schedule.onActive?.();
            }}
          />
        )}
        <button
          type="submit"
          className="bm-send"
          aria-label={t('send')}
          title={t('send')}
          disabled={!canSend || scheduling}
        >
          <Icon name="send" size={17} />
        </button>
      </div>
    </form>
  );
}
