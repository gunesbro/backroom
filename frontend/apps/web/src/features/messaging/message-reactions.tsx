import { memo, useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react';
import { EmojiImage, EmojiPicker } from '@/features/emoji';
import { useTranslate } from '@/shared/locale';
import type { Message, ReactionSummary } from './api';
import { messages } from './messages';

/** What the list can do with reactions (Phase 2 step 10); absent: no "add reaction" button and no pressing a chip. */
export type MessageReacting = {
  /** Reacts with the emoji, or takes the person's own reaction with it back. */
  toggle: (message: Message, emoji: string) => void;
};

/** The server refuses a reaction longer than this many UTF-8 bytes (docs/contracts/phase-2.md, "Reactions"). */
const MAX_REACTION_BYTES = 32;
const encoder = new TextEncoder();

/** Whether the emoji can be a reaction; the picker hides the few sequences that cannot. A module-level function. */
export const fitsReaction = (emoji: string): boolean => encoder.encode(emoji).length <= MAX_REACTION_BYTES;

/** The most names a chip lists. */
const MAX_NAMES = 3;

function Chip({
  message,
  reaction,
  nameOf,
  reacting,
}: {
  message: Message;
  reaction: ReactionSummary;
  nameOf: (accountId: string) => string;
  reacting: MessageReacting | undefined;
}) {
  const t = useTranslate(messages);
  const names = reaction.sample.slice(0, MAX_NAMES).map(nameOf).join(', ');
  const more = reaction.count - Math.min(reaction.sample.length, MAX_NAMES);
  const title =
    names === ''
      ? undefined
      : more > 0
        ? t('reactionNamesMore', { names, count: more })
        : t('reactionNames', { names });
  return (
    <button
      type="button"
      className="bm-reaction"
      // Pressed: the person's own reaction; a press adds it or takes it back.
      aria-pressed={reaction.reactedByMe}
      aria-disabled={reacting ? undefined : true}
      aria-label={t('reactionChip', { emoji: reaction.emoji, count: reaction.count })}
      title={title}
      onClick={
        reacting
          ? () => {
              reacting.toggle(message, reaction.emoji);
            }
          : undefined
      }
    >
      <EmojiImage emoji={reaction.emoji} tooltip={false} />
      <span aria-hidden="true">{reaction.count}</span>
    </button>
  );
}

/**
 * The chips under a message (docs/design: Main, the pills under a message). Nothing is drawn when the server sent no
 * `reactions` (its flag is off) or nobody reacted.
 */
export const ReactionChips = memo(function ReactionChips({
  message,
  nameOf,
  reacting,
}: {
  message: Message;
  /** The name of a reactor if the client knows it. */
  nameOf: (accountId: string) => string;
  reacting: MessageReacting | undefined;
}) {
  const t = useTranslate(messages);
  const reactions = message.reactions;
  if (!reactions || reactions.length === 0) return null;
  return (
    <div className="bm-reactions" role="group" aria-label={t('reactions')}>
      {reactions.map((reaction) => (
        <Chip
          key={reaction.emoji}
          message={message}
          reaction={reaction}
          nameOf={nameOf}
          reacting={reacting}
        />
      ))}
    </div>
  );
});

/**
 * The picker the action bar's "add reaction" button opens, drawn under the bar. It is a sibling of the bar (the bar's
 * own button styles must not reach it) and is built only while open. Focus stays inside it, so the row keeps its bar;
 * Escape closes it and returns to the button; so does a press outside it and the button.
 */
export function ReactionPicker({
  button,
  onPick,
  onClose,
}: {
  button: RefObject<HTMLButtonElement | null>;
  onPick: (emoji: string) => void;
  /** `returnFocus`: closed from the keyboard, so the button takes the focus back. */
  onClose: (returnFocus: boolean) => void;
}) {
  const t = useTranslate(messages);
  const [above, setAbove] = useState(false);
  const panelRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    const outside = (event: PointerEvent) => {
      const target = event.target;
      if (!(target instanceof Node)) return;
      if (panelRef.current?.contains(target) || button.current?.contains(target)) return;
      onClose(false);
    };
    document.addEventListener('pointerdown', outside);
    return () => {
      document.removeEventListener('pointerdown', outside);
    };
  }, [button, onClose]);

  // Measured once when it opens: below the bar, or above it when it does not fit below the window.
  useLayoutEffect(() => {
    const panel = panelRef.current;
    if (panel) setAbove(panel.getBoundingClientRect().bottom > window.innerHeight);
  }, []);

  return (
    <div
      ref={panelRef}
      className={above ? 'bm-react-picker bm-react-picker--above' : 'bm-react-picker'}
      role="dialog"
      aria-label={t('addReaction')}
    >
      <EmojiPicker
        accept={fitsReaction}
        onPick={onPick}
        onClose={() => {
          onClose(true);
        }}
      />
    </div>
  );
}
