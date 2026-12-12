import {
  Suspense,
  lazy,
  memo,
  useCallback,
  useEffect,
  useId,
  useImperativeHandle,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type FocusEvent,
  type KeyboardEvent,
  type ReactNode,
  type Ref,
} from 'react';
import { defaultRangeExtractor, useVirtualizer, type Range } from '@tanstack/react-virtual';
import { formatMessageDay, formatMessageTime, type Locale } from '@backroom/i18n';
import { Avatar, Icon, MenuButton, SoonButton, type IconName, type MenuEntry } from '@backroom/ui';
import { config } from '@/config';
import { useTranslate } from '@/shared/locale';
import type { Message, ThreadSummary } from './api';
import { messages } from './messages';
import { formatCount } from './reply-count';
import type { PendingMessage } from './pending-messages';
import { isRefusedContent, refusalKey } from './send-errors';
import { QuoteLine } from './message-quote';
import { canForward } from './can-forward';
import { ForwardedContent, type MessageForwarding } from './forwarded-message';
import { PinMark, type MessagePinning } from './message-pins';
import { savedMenuEntries } from './saved/saved-entries';
import { SavedMark } from './saved/saved-mark';
import { savedMessages } from './saved/saved-messages';
import type { MessageSaving } from './saved/types';
import { ReactionChips, ReactionPicker, type MessageReacting } from './message-reactions';
import { MessageBody } from './rich-text/message-blocks';
import { editableBlocks, type Block } from './rich-text/blocks';
import { usePollsOn } from './polls/polls-context';
import { useAttachments } from './attachments/attachments-context';

/** The editor and Lexical load as their own chunk, only when a message is edited. */
const MessageEditor = lazy(() =>
  import('./message-editor').then(({ MessageEditor: editor }) => ({ default: editor })),
);

/** The poll of a `poll` message (Phase 2 step 19) loads as its own chunk, when the first poll is drawn. */
/** The files of a message load as their own chunk, only when a message carries some. */
const AttachmentList = lazy(() =>
  import('./attachments/attachment-list').then(({ AttachmentList: list }) => ({ default: list })),
);
const PollRow = lazy(() => import('./polls/poll-row').then(({ PollRow: row }) => ({ default: row })));

/** What the list can do with the person's own messages (edit and delete, Phase 2 step 9); absent: nothing. */
export type MessageEditing = {
  start: (messageId: string) => void;
  cancel: () => void;
  /** Saves the new content; answers an error text to show, or nothing when it went through. */
  save: (messageId: string, blocks: Block[]) => Promise<string | undefined>;
  /** Asks for confirmation, then deletes the message. */
  remove: (messageId: string) => void;
  /**
   * True once for the editor the person just started: it takes the keyboard focus. An editor that is drawn again
   * (its row scrolled out and back) must not take it.
   */
  takeFocus: (messageId: string) => boolean;
};

/** What the list can do with threads (Phase 2 step 12); absent: no thread action, summary or label. */
export type MessageThreading = {
  /** Opens a message's thread in the side panel (the first reply starts it). */
  open: (message: Message) => void;
  /** Opens the thread of a reply that a reference row ("also send to channel") shows; the row takes the focus back. */
  openThread: (threadId: string, fromMessageId: string, rootMessageId?: string) => void;
};

/** What the owner of the list can ask of it. */
export type MessageListHandle = {
  /**
   * Puts the focus on the row with this key, scrolling to it if it is not drawn. A key that is not in the list puts
   * it on the list's own tab stop instead.
   */
  focusRow: (key: string) => void;
  /** The rows are about to become the newest messages again: the list then follows them from the end. */
  followLatest: () => void;
  /** Goes to a message as the quote's button does (loading a window around it if it is not in the rows). */
  jumpTo: (messageId: string) => void;
  /**
   * Puts the focus on a message's thread summary (the button under the root); the row itself when the message has none
   * (a thread just started) or the summary is not drawn.
   */
  focusThread: (messageId: string) => void;
};

export type Row =
  | {
      key: string;
      message: Message;
      pending?: undefined;
      /** Confirmed but not in a fetched page yet (the pending overlay): it cannot be edited or deleted yet. */
      overlay?: boolean;
    }
  | { key: string; message?: undefined; pending: PendingMessage };

const DAY_MS = 24 * 60 * 60 * 1000;
/** Message times whose day is remembered; the list keeps a few hundred messages at most. */
const MAX_CACHED_DAYS = 2000;
/** Rows are about this tall until measured. */
const ESTIMATED_ROW_HEIGHT = 64;
/** Closer than this to the bottom, the list keeps following new messages. */
const FOLLOW_DISTANCE = 80;
/** Further than this many list heights above the bottom, "Jump to latest" is offered in the normal list too. */
const FAR_FROM_END = 1.5;
/** Earlier messages are asked for once the oldest drawn row is this close to the top of the list. */
const LOAD_EARLIER_WITHIN = 3;
const ROW_KEY_ATTRIBUTE = 'data-row-key';
/** How long the original of a quote stays highlighted after a jump to it. */
const FLASH_MS = 1600;

/**
 * The messages of a channel, oldest first, virtualized (TanStack Virtual): only the rows near the view are in the
 * page. It is a log, so a screen reader announces rows as they are added; the keyboard scrolls it.
 */
export function MessageList({
  channelName,
  label,
  rows,
  hasEarlier,
  loadingEarlier,
  historyNotice,
  onLoadEarlier,
  hasNewer,
  loadingNewer,
  onLoadNewer,
  authorName,
  mentionName,
  ownAccountId,
  ownName,
  locale,
  onRetry,
  onDiscard,
  onJoin,
  editing,
  editingId,
  onReply,
  reacting,
  pinning,
  saving,
  threading,
  forwarding,
  onViewed,
  newFromId,
  onMarkUnread,
  seenLine,
  detached = false,
  onJumpToLatest,
  onJumpUnloaded,
  quotesJumpUnloaded = true,
  ref,
}: {
  channelName: string;
  /** The log's accessible name when it is not the channel's messages (a thread's replies). */
  label?: string | undefined;
  rows: readonly Row[];
  hasEarlier: boolean;
  loadingEarlier: boolean;
  /** Plan limits (step 20): the note shown at the top when the oldest visible message is the boundary of the plan. */
  historyNotice?: ReactNode;
  onLoadEarlier: () => void;
  /** Pages of newer messages were dropped from memory and are loaded again near the end of the list. */
  hasNewer: boolean;
  loadingNewer: boolean;
  onLoadNewer: () => void;
  authorName: (accountId: string) => string;
  /** The name of a mentioned member if the client knows it. */
  mentionName?: ((accountId: string) => string | undefined) | undefined;
  ownAccountId: string | undefined;
  /** The signed-in account's name, shown on its own messages. */
  ownName: string;
  locale: Locale;
  onRetry: (clientMessageId: string) => void;
  onDiscard: (clientMessageId: string) => void;
  /** Joins the channel and then sends the failed message again. */
  onJoin: (clientMessageId: string) => void;
  editing?: MessageEditing | undefined;
  /** The message being edited in place, if any; kept apart from `editing` so the rows stay memoized. */
  editingId?: string | undefined;
  /** Replies to a message (the action bar's button); absent without replying: no button. */
  onReply?: ((message: Message) => void) | undefined;
  /** Reactions (Phase 2 step 10); absent without them: the bar's button stays passive, chips are read only. */
  reacting?: MessageReacting | undefined;
  /** Pinning (Phase 2 step 10); absent without it or without the right: no pin button in the action bar. */
  pinning?: MessagePinning | undefined;
  /** Saving and reminders (Phase 2 step 18); absent without them: the save button stays passive. */
  saving?: MessageSaving | undefined;
  /** Threads (Phase 2 step 12); absent without them or where they are off: no thread button, summary or label. */
  threading?: MessageThreading | undefined;
  /** Forwarding (Phase 2 step 16); absent without it: no "İlet" action. A copy that exists is drawn either way. */
  forwarding?: MessageForwarding | undefined;
  /**
   * Read state (Phase 2 step 11): told the highest and the lowest `seq` among the messages that are on screen (half
   * of the row or more in view), whenever either changes; 0 and 0 when none is. Absent: nothing is observed.
   */
  onViewed?: ((highest: number, lowest: number) => void) | undefined;
  /** The message the "Yeni" line goes above (the first one unread when the conversation was opened). */
  newFromId?: string | undefined;
  /** Marks the conversation unread from a message on (Alt+click, and the message menu); absent without read state. */
  onMarkUnread?: ((message: Message) => void) | undefined;
  /** Who has seen the person's own message (a count, or names): the text under that one message. */
  seenLine?: { messageId: string; text: string } | undefined;
  /**
   * The rows are a window in the history, not the newest messages (after a jump, or after reading far back): the list
   * does not follow new messages, and offers to go back to the newest ones (`onJumpToLatest`).
   */
  detached?: boolean | undefined;
  onJumpToLatest?: (() => void) | undefined;
  /**
   * Goes to a quoted original that is not in the rows (the owner replaces them with a window around it); the list
   * scrolls to it, marks it and moves the focus as for a loaded one once it is in the rows. Absent: such a quote is text.
   */
  onJumpUnloaded?: ((messageId: string) => Promise<boolean>) | undefined;
  /** A quote whose original is not loaded can be used (with replying); else only `jumpTo` brings such a message in. */
  quotesJumpUnloaded?: boolean | undefined;
  ref?: Ref<MessageListHandle>;
}) {
  const t = useTranslate(messages);
  const scrollRef = useRef<HTMLDivElement>(null);
  const following = useRef(true);
  // The view is further than FAR_FROM_END list heights above the bottom. State changes only when it flips, so a scroll
  // frame does not render the rows.
  const [far, setFar] = useState(false);
  const farNow = useRef(false);
  const updateFar = useCallback((element: HTMLElement) => {
    const next =
      element.clientHeight > 0 &&
      element.scrollHeight - element.scrollTop - element.clientHeight > FAR_FROM_END * element.clientHeight;
    if (next === farNow.current) return;
    farNow.current = next;
    setFar(next);
  }, []);
  // A smooth scroll to the end started by "Jump to latest" is under way: the list keeps following until it arrives (or
  // the person takes over with the wheel or a touch), so a message that comes meanwhile is followed too.
  const scrollingToEnd = useRef(false);
  useEffect(() => {
    const element = scrollRef.current;
    if (!element || typeof ResizeObserver === 'undefined') return;
    // A resize moves the threshold (and the end) without a scroll event.
    const observer = new ResizeObserver(() => {
      updateFar(element);
    });
    observer.observe(element);
    return () => {
      observer.disconnect();
    };
  }, [updateFar]);
  // Loading earlier messages waits until the list has been scrolled to its end once.
  const armed = useRef(false);
  // The row a jump scrolls to, until the rows in view (the visible range, not the rows kept drawn for focus or editing)
  // include it or a scroll event reports where the list is: until then the rows in view may be those of the old
  // position (the end, or the top), which must not ask for pages. No timer: on a busy device the scroll lands late, and
  // rows drawn from the old position are still wrong then.
  // A ref, so the effects of the very commit that drew the jump's rows already see it.
  const settleKey = useRef<string>(undefined);
  // The row at the top of the view after the last change, and where it was: rows added or dropped above it move it.
  const previous = useRef<{ rows: readonly Row[]; anchor?: { key: string; start: number } }>({ rows });

  // Roving tabindex: the row that is the list's one tab stop, and the row that holds focus (kept drawn while it does).
  const [activeKey, setActiveKey] = useState<string>();
  const focusedKey = useRef<string>(undefined);
  const pendingFocus = useRef<string>(undefined);
  const focusedIndex = useRef(0);
  const previousRows = useRef<readonly Row[]>(rows);
  const rowsRef = useRef(rows);
  rowsRef.current = rows;
  const editingIdRef = useRef(editingId);
  editingIdRef.current = editingId;
  const rangeExtractor = useCallback((range: Range) => {
    const indexes = defaultRangeExtractor(range);
    // The row that holds focus and the row being edited stay drawn, whatever the scroll position.
    const focused = focusedKey.current;
    const editing = editingIdRef.current;
    const keep = [
      focused === undefined ? -1 : rowsRef.current.findIndex((row) => row.key === focused),
      editing === undefined ? -1 : rowsRef.current.findIndex((row) => row.message?.id === editing),
    ].filter((at) => at >= 0 && !indexes.includes(at));
    return keep.length === 0 ? indexes : [...indexes, ...keep].sort((a, b) => a - b);
  }, []);

  const showsNotice = !hasEarlier && historyNotice !== undefined && historyNotice !== null;
  const [listTop, setListTop] = useState(0);
  const listTopRef = useRef(0);
  // The virtualizer is used only in this component and its functions are not passed to memoized children.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => ESTIMATED_ROW_HEIGHT,
    getItemKey: (index) => rows[index]?.key ?? index,
    overscan: 8,
    rangeExtractor,
    scrollMargin: listTop,
  });
  const total = virtualizer.getTotalSize();
  // An edit started from elsewhere (ArrowUp in the composer) may be for a row far from the view: bring it in.
  useEffect(() => {
    if (editingId === undefined) return;
    const at = rowsRef.current.findIndex((row) => row.message?.id === editingId);
    if (at < 0) return;
    // Going to the row is a move away from the end: the list must not snap back to following new messages.
    following.current = false;
    virtualizer.scrollToIndex(at);
  }, [editingId, virtualizer]);

  /** The row at the top of the view, as the anchor to keep still when rows are added or dropped above it. */
  const anchorAt = useCallback(
    (scrollTop: number) => {
      const visible = virtualizer.measurementsCache.find((item) => item.end > scrollTop);
      const row = visible && rows[visible.index];
      // Without the margin above the rows, so a change of the margin alone moves no anchor.
      return visible && row ? { anchor: { key: row.key, start: visible.start - listTop } } : {};
    },
    [rows, virtualizer, listTop],
  );

  // A detached list never follows; once the newest messages are back after the person asked for them, it does.
  const followNext = useRef(false);
  // "Jump to latest" had the focus: it moves to the newest message, as the button goes away.
  const focusLatest = useRef(false);
  useLayoutEffect(() => {
    const element = scrollRef.current;
    if (!element) return;
    const before = previous.current;
    if (detached) {
      following.current = false;
    } else if (followNext.current) {
      followNext.current = false;
      following.current = true;
      const last = rows.at(-1);
      // Also ends a scroll to an original that is still settling, which would otherwise pull the view back to it.
      if (last) virtualizer.scrollToIndex(rows.length - 1, { align: 'end' });
      if (focusLatest.current && last) {
        focusLatest.current = false;
        const lastElement = element.querySelector<HTMLElement>(
          `[${ROW_KEY_ATTRIBUTE}="${CSS.escape(last.key)}"]`,
        );
        if (lastElement) lastElement.focus({ preventScroll: true });
        else pendingFocus.current = last.key;
      }
    }
    if (following.current) {
      element.scrollTop = element.scrollHeight;
    } else if (before.rows !== rows && before.anchor) {
      // Earlier messages were added above, or the oldest page was dropped below the view: keep what the person is
      // reading where it was, by the move of the row at the top of the view.
      const { key, start } = before.anchor;
      const index = rows.findIndex((row) => row.key === key);
      const measured = virtualizer.measurementsCache[index]?.start;
      const now = measured === undefined ? undefined : measured - listTop;
      if (now !== undefined && now !== start) element.scrollTop += now - start;
    }

    previous.current = { rows, ...anchorAt(element.scrollTop) };
    if (element.scrollHeight <= element.clientHeight) armed.current = true;
    // New messages below a view that stays where it is move it away from the end without a scroll event.
    updateFar(element);
  }, [rows, total, updateFar, virtualizer, anchorAt, detached, listTop]);

  // Whatever sits above the rows (the plan's note, the "loading earlier" line) moves them when it comes, goes or wraps
  // differently: the reader who is not at the top or the end is kept where they were by the same amount, and the
  // virtualizer is told where the rows start (`scrollMargin`), so a scroll to a row lands on it.
  const syncListTop = useCallback(() => {
    const element = scrollRef.current;
    const list = element?.querySelector<HTMLElement>('.bm-rows');
    if (!element || !list) return;
    // Relative to the log (it is the offset parent), so it counts the padding and what sits above the rows.
    const top = list.offsetTop;
    const delta = top - listTopRef.current;
    if (delta === 0) return;
    listTopRef.current = top;
    if (element.scrollTop > 0 && !following.current) element.scrollTop += delta;
    setListTop(top);
  }, []);
  useLayoutEffect(() => {
    syncListTop();
  }, [showsNotice, loadingEarlier, syncListTop]);
  useEffect(() => {
    const note = scrollRef.current?.querySelector('.bm-log__boundary');
    if (!showsNotice || !note || typeof ResizeObserver === 'undefined') return;
    // The note wraps differently when the log is resized.
    const observer = new ResizeObserver(syncListTop);
    observer.observe(note);
    return () => {
      observer.disconnect();
    };
  }, [showsNotice, syncListTop]);

  // Which messages are on screen, for automatic reads (Phase 2 step 11): one observer for the log, which watches the
  // rows that are drawn (they come and go with the scroll). It tells the owner the highest seq in view when that changes.
  const onViewedRef = useRef(onViewed);
  onViewedRef.current = onViewed;
  const observing = onViewed !== undefined;
  useEffect(() => {
    const root = scrollRef.current;
    const list = root?.querySelector('ol');
    if (!observing || !root || !list || typeof IntersectionObserver === 'undefined') return;
    const inView = new Map<Element, number>();
    const watched = new Set<Element>();
    let told = 0;
    let toldLowest = 0;
    const tell = () => {
      const highest = Math.max(0, ...inView.values());
      const lowest = inView.size === 0 ? 0 : Math.min(...inView.values());
      if (highest === told && lowest === toldLowest) return;
      told = highest;
      toldLowest = lowest;
      onViewedRef.current?.(highest, lowest);
    };
    const observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          const seq = Number((entry.target as HTMLElement).dataset['seq']);
          const half = entry.rootBounds ? entry.rootBounds.height / 2 : Number.POSITIVE_INFINITY;
          // A row taller than half the log counts when half the log is filled by it.
          const shown =
            entry.isIntersecting && (entry.intersectionRatio >= 0.5 || entry.intersectionRect.height >= half);
          if (shown && Number.isFinite(seq)) inView.set(entry.target, seq);
          else inView.delete(entry.target);
        }
        tell();
      },
      { root, threshold: [0, 0.25, 0.5, 0.75, 1] },
    );
    const sync = () => {
      for (const row of list.querySelectorAll<HTMLElement>('li[data-seq]')) {
        if (watched.has(row)) continue;
        watched.add(row);
        observer.observe(row);
      }
      for (const row of watched) {
        if (row.isConnected) continue;
        watched.delete(row);
        observer.unobserve(row);
        inView.delete(row);
      }
      tell();
    };
    sync();
    // Only the rows entering and leaving the page matter; scrolling alone changes nothing here.
    const mutations = new MutationObserver(sync);
    mutations.observe(list, { childList: true });
    return () => {
      mutations.disconnect();
      observer.disconnect();
      if (told !== 0) onViewedRef.current?.(0, 0);
    };
  }, [observing]);

  const items = virtualizer.getVirtualItems();
  // Day keys and texts are formatted once per message time and language, not on every scroll; today and yesterday
  // once per render, so the labels move on at midnight.
  const days = useRef<{ locale: Locale; byTime: Map<string, { key: string; text: string }> }>({
    locale,
    byTime: new Map(),
  });
  if (days.current.locale !== locale) days.current = { locale, byTime: new Map() };
  const now = new Date();
  const today = formatMessageDay(now, locale, now).key;
  const yesterday = formatMessageDay(new Date(now.getTime() - DAY_MS), locale, now).key;
  const dayOf = (createdAt: string) => {
    const cache = days.current.byTime;
    let day = cache.get(createdAt);
    if (!day) {
      if (cache.size >= MAX_CACHED_DAYS) cache.clear();
      const { key, text } = formatMessageDay(new Date(createdAt), locale, now);
      day = { key, text };
      cache.set(createdAt, day);
    }

    return day;
  };
  // Without a known (or drawn) active row, the last drawn one is the tab stop.
  const lastDrawn = items.at(-1);
  const tabStopKey =
    activeKey !== undefined && items.some((item) => rows[item.index]?.key === activeKey)
      ? activeKey
      : lastDrawn && rows[lastDrawn.index]?.key;
  const rowElement = (key: string) =>
    scrollRef.current?.querySelector<HTMLElement>(`[${ROW_KEY_ATTRIBUTE}="${CSS.escape(key)}"]`);
  // Moving by key scrolls the target row into the drawn range first; focus follows once it is in the page.
  useLayoutEffect(() => {
    const key = pendingFocus.current;
    const element = key === undefined ? undefined : rowElement(key);
    if (element) {
      pendingFocus.current = undefined;
      element.focus({ preventScroll: true });
    }
  }, [items]);
  const tabStopRef = useRef(tabStopKey);
  tabStopRef.current = tabStopKey;
  useImperativeHandle(
    ref,
    () => ({
      focusRow: (key) => {
        const present = rowsRef.current.some((row) => row.key === key);
        const target = present ? key : tabStopRef.current;
        const at = target === undefined ? -1 : rowsRef.current.findIndex((row) => row.key === target);
        if (target === undefined || at < 0) return;
        const element = rowElement(target);
        if (element) {
          element.focus({ preventScroll: true });
        } else {
          // Not drawn: scroll it in; the focus follows once it is (as for the arrow keys).
          virtualizer.scrollToIndex(at);
          pendingFocus.current = target;
        }
      },
      followLatest: () => {
        followNext.current = true;
      },
      jumpTo: (messageId) => {
        jumpRef.current(messageId, true);
      },
      focusThread: (messageId) => {
        const summary = scrollRef.current?.querySelector<HTMLElement>(
          `[data-thread-for="${CSS.escape(messageId)}"]`,
        );
        if (summary) {
          summary.focus({ preventScroll: true });
          return;
        }
        const at = rowsRef.current.findIndex((item) => item.message?.id === messageId);
        const row = rowsRef.current[at];
        if (!row) return;
        const element = rowElement(row.key);
        if (element) {
          element.focus({ preventScroll: true });
        } else {
          virtualizer.scrollToIndex(at);
          pendingFocus.current = row.key;
        }
      },
    }),
    [virtualizer],
  );
  const jumpRef = useRef<(messageId: string, keyboard: boolean) => void>(() => undefined);
  // The messages that are in the list: a quote can go to its original when it is one of them, or when the owner can
  // bring it in.
  const canJumpUnloaded = onJumpUnloaded !== undefined && quotesJumpUnloaded;
  const loadedIds = useMemo(
    () => new Set(rows.flatMap((row) => (row.message ? [row.message.id] : []))),
    [rows],
  );
  const [flashId, setFlashId] = useState<string>();
  const flashTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  useEffect(
    () => () => {
      clearTimeout(flashTimer.current);
    },
    [],
  );
  const onJumpUnloadedRef = useRef(onJumpUnloaded);
  onJumpUnloadedRef.current = onJumpUnloaded;
  /** The original asked for that is not in the rows yet; the latest request wins. */
  const pendingJump = useRef<{ messageId: string }>(undefined);
  /** Goes to the original of a quote and marks it for a moment; the keyboard's focus follows. */
  const jump = useCallback(
    (messageId: string, keyboard: boolean) => {
      const at = rowsRef.current.findIndex((row) => row.message?.id === messageId);
      const key = rowsRef.current[at]?.key;
      pendingJump.current = undefined;
      if (key === undefined) {
        const load = onJumpUnloadedRef.current;
        if (!load) return;
        // The rows are replaced by a window around the original, so the quote that was used goes away with them:
        // the focus moves to the original however the quote was used.
        const request = { messageId };
        pendingJump.current = request;
        void load(messageId).then((shown) => {
          if (!shown && pendingJump.current === request) pendingJump.current = undefined;
        });
        return;
      }
      // Going to the row is a move away from the end: the list must not snap back to following new messages.
      following.current = false;
      virtualizer.scrollToIndex(at, { align: 'center' });
      settleKey.current = key;
      clearTimeout(flashTimer.current);
      setFlashId(messageId);
      flashTimer.current = setTimeout(() => {
        setFlashId(undefined);
      }, FLASH_MS);
      if (!keyboard) return;
      setActiveKey(key);
      focusedIndex.current = at;
      const element = rowElement(key);
      if (element) element.focus({ preventScroll: true });
      else pendingFocus.current = key;
    },
    [virtualizer],
  );
  useLayoutEffect(() => {
    jumpRef.current = jump;
  }, [jump]);
  // The window around an original asked for has arrived: go to it as to a loaded one, with the focus.
  useLayoutEffect(() => {
    const request = pendingJump.current;
    if (!request || !rows.some((row) => row.message?.id === request.messageId)) return;
    // The row that had the focus (the reply whose quote was used) is gone with the old rows: the focus goes to the
    // original, not to the row now nearest to where that one was.
    focusedKey.current = undefined;
    jump(request.messageId, true);
  }, [rows, jump]);
  const onLogFocus = (event: FocusEvent<HTMLElement>) => {
    const key = event.target.closest(`[${ROW_KEY_ATTRIBUTE}]`)?.getAttribute(ROW_KEY_ATTRIBUTE);
    focusedKey.current = key ?? undefined;
    if (key) {
      setActiveKey(key);
      const at = rows.findIndex((row) => row.key === key);
      if (at >= 0) focusedIndex.current = at;
    }
  };
  const onLogBlur = (event: FocusEvent<HTMLElement>) => {
    // A row removed while it has focus can report a blur; it is the row's loss, not the person's move.
    if (event.relatedTarget === null && !event.target.isConnected) return;
    focusedKey.current = undefined;
  };
  // The focused row left the list (its page was dropped): focus goes to the row now in its place, not to the page.
  useLayoutEffect(() => {
    const key = focusedKey.current;
    const before = previousRows.current;
    previousRows.current = rows;
    if (key === undefined) return;
    const at = rows.findIndex((row) => row.key === key);
    if (at >= 0) {
      focusedIndex.current = at;
      return;
    }

    // The nearest row that is still there: the next one after the old position, else the one before it.
    const survivors = new Set(rows.map((row) => row.key));
    const after = before.slice(focusedIndex.current + 1).find((row) => survivors.has(row.key));
    const earlier = before.slice(0, focusedIndex.current).findLast((row) => survivors.has(row.key));
    const nearestKey = (after ?? earlier)?.key;
    const nearest = rows.findIndex((row) => row.key === nearestKey);
    focusedKey.current = undefined;
    if (nearestKey === undefined || nearest < 0) return;
    focusedIndex.current = nearest;
    setActiveKey(nearestKey);
    virtualizer.scrollToIndex(nearest);
    // Drawn already: focus now (the items may not change); otherwise after the scroll draws it.
    const element = rowElement(nearestKey);
    if (element) element.focus({ preventScroll: true });
    else pendingFocus.current = nearestKey;
  }, [rows, virtualizer]);
  const onRowKeyDown = (event: KeyboardEvent<HTMLElement>) => {
    const key = (event.target as HTMLElement).getAttribute(ROW_KEY_ATTRIBUTE);
    if (key === null || event.altKey || event.ctrlKey || event.metaKey) return;
    const index = rows.findIndex((row) => row.key === key);
    const next =
      event.key === 'ArrowUp' || event.key === 'PageUp'
        ? Math.max(index - 1, 0)
        : event.key === 'ArrowDown' || event.key === 'PageDown'
          ? Math.min(index + 1, rows.length - 1)
          : event.key === 'Home'
            ? 0
            : event.key === 'End'
              ? rows.length - 1
              : undefined;
    const nextKey = next === undefined ? undefined : rows[next]?.key;
    if (next === undefined || nextKey === undefined) return;
    event.preventDefault();
    setActiveKey(nextKey);
    focusedIndex.current = next;
    virtualizer.scrollToIndex(next);
    // Already drawn: focus now; otherwise the effect above does it after the scroll draws the row.
    const element = rowElement(nextKey);
    if (element) element.focus({ preventScroll: true });
    else pendingFocus.current = nextKey;
  };
  // The rows in view: the longest unbroken run of drawn rows. The rows kept drawn outside it (the focused row, the one
  // being edited) say nothing about where the view is, so they never ask for pages.
  const { firstIndex, lastIndex } = viewRange(items);
  /** Pages may load from the rows in view only once they are those around the jump's row (or no jump is pending). */
  const landed = useCallback(() => {
    const key = settleKey.current;
    const at = key === undefined ? -1 : rowsRef.current.findIndex((row) => row.key === key);
    if (at < 0) return true;
    if (firstIndex === undefined || lastIndex === undefined || at < firstIndex || at > lastIndex)
      return false;
    settleKey.current = undefined;
    return true;
  }, [firstIndex, lastIndex]);
  useEffect(() => {
    if (
      armed.current &&
      hasEarlier &&
      !loadingEarlier &&
      firstIndex !== undefined &&
      firstIndex <= LOAD_EARLIER_WITHIN &&
      landed()
    ) {
      onLoadEarlier();
    }
  }, [firstIndex, hasEarlier, loadingEarlier, onLoadEarlier, landed]);
  useEffect(() => {
    if (
      armed.current &&
      hasNewer &&
      !loadingNewer &&
      lastIndex !== undefined &&
      lastIndex >= rows.length - 1 - LOAD_EARLIER_WITHIN &&
      landed()
    ) {
      onLoadNewer();
    }
  }, [lastIndex, rows.length, hasNewer, loadingNewer, onLoadNewer, landed]);

  return (
    <>
      <div
        ref={scrollRef}
        className="bm-log"
        role="feed"
        // The list is virtualized and long: a separate live region announces new messages.
        aria-label={label ?? t('messagesLabel', { name: channelName })}
        aria-busy={loadingEarlier || loadingNewer}
        onKeyDown={onRowKeyDown}
        onFocus={onLogFocus}
        onBlur={onLogBlur}
        onWheel={() => {
          scrollingToEnd.current = false;
        }}
        onTouchStart={() => {
          scrollingToEnd.current = false;
        }}
        onScroll={(event) => {
          const element = event.currentTarget;
          // A scroll event says where the list really is: the drawn rows are right from now on.
          settleKey.current = undefined;
          previous.current = { rows, ...anchorAt(element.scrollTop) };
          const distance = element.scrollHeight - element.scrollTop - element.clientHeight;
          if (scrollingToEnd.current && !detached) {
            following.current = true;
            if (distance < 2) scrollingToEnd.current = false;
          } else {
            following.current = !detached && distance < FOLLOW_DISTANCE;
          }
          if (element.scrollTop > 0 || following.current) armed.current = true;
          updateFar(element);
        }}
      >
        {loadingEarlier && <p className="bm-log__status">{t('loadingEarlier')}</p>}
        {!hasEarlier && historyNotice}
        <ol className="bm-rows" role="none" style={{ height: total }}>
          {items.map((item) => {
            const row = rows[item.index];
            if (!row) return null;
            // A day divider above the first message of each day (docs/design: Main, "Bugün").
            const day = dayOf(createdAtOf(row));
            const previous = rows[item.index - 1];
            const newDay = !previous || dayOf(createdAtOf(previous)).key !== day.key;
            const dayLabel =
              day.key === today ? t('today') : day.key === yesterday ? t('yesterday') : day.text;
            return (
              <li
                key={item.key}
                role="none"
                ref={virtualizer.measureElement}
                data-index={item.index}
                data-seq={row.message?.seq}
                className="bm-row"
                style={{ transform: `translateY(${String(item.start - listTop)}px)` }}
              >
                {newDay && (
                  <p className="bm-day">
                    <span>{dayLabel}</span>
                  </p>
                )}
                {newFromId !== undefined && row.message?.id === newFromId && (
                  <p className="bm-newline">
                    <span>{t('newLine')}</span>
                  </p>
                )}
                <MessageRow
                  row={row}
                  tabStop={row.key === tabStopKey}
                  position={item.index + 1}
                  authorName={authorName}
                  mentionName={mentionName}
                  ownAccountId={ownAccountId}
                  ownName={ownName}
                  locale={locale}
                  onRetry={onRetry}
                  onDiscard={onDiscard}
                  onJoin={onJoin}
                  editing={editing}
                  isEditing={editingId !== undefined && row.message?.id === editingId}
                  onReply={onReply}
                  reacting={reacting}
                  pinning={pinning}
                  saving={saving}
                  threading={threading}
                  forwarding={forwarding}
                  onMarkUnread={onMarkUnread}
                  seenText={
                    seenLine !== undefined && row.message?.id === seenLine.messageId
                      ? seenLine.text
                      : undefined
                  }
                  onJump={jump}
                  quoteReachable={
                    row.message?.replyTo !== undefined &&
                    row.message.replyTo !== null &&
                    (canJumpUnloaded || loadedIds.has(row.message.replyTo.messageId))
                  }
                  flash={flashId !== undefined && row.message?.id === flashId}
                />
              </li>
            );
          })}
        </ol>
      </div>
      {((detached && onJumpToLatest) || far) && (
        // After the log in the page, so Tab reaches it between the messages and the composer; it floats over the
        // log's foot. Its focus goes to the newest message once it has done its work (and is gone).
        <div className="bm-latest">
          <button
            type="button"
            className="bm-latest__button"
            onClick={(event) => {
              const hadFocus = event.currentTarget === document.activeElement;
              if (detached) {
                if (!onJumpToLatest) return;
                followNext.current = true;
                focusLatest.current = hadFocus;
                onJumpToLatest();
                return;
              }
              // Still the newest view: scroll to its end and follow again; the focus goes to the newest message.
              const last = rows.at(-1);
              if (!last) return;
              following.current = true;
              scrollingToEnd.current = true;
              if (hadFocus) {
                const lastElement = rowElement(last.key);
                if (lastElement) lastElement.focus({ preventScroll: true });
                else pendingFocus.current = last.key;
              }
              const reduced =
                typeof window.matchMedia === 'function' &&
                window.matchMedia('(prefers-reduced-motion: reduce)').matches;
              virtualizer.scrollToIndex(rows.length - 1, {
                align: 'end',
                behavior: reduced ? 'auto' : 'smooth',
              });
            }}
          >
            <Icon name="chevronDown" size={16} />
            {t('jumpToLatest')}
          </button>
        </div>
      )}
    </>
  );
}

/** The first and last index of the longest unbroken run of drawn rows (the visible range with its overscan). */
function viewRange(items: readonly { index: number }[]): {
  firstIndex: number | undefined;
  lastIndex: number | undefined;
} {
  let best: { firstIndex: number | undefined; lastIndex: number | undefined } = {
    firstIndex: undefined,
    lastIndex: undefined,
  };
  let bestLength = 0;
  let start = 0;
  for (let at = 0; at < items.length; at += 1) {
    const current = items[at]?.index ?? 0;
    const next = items[at + 1]?.index;
    if (next === current + 1) continue;
    const length = at - start + 1;
    if (length > bestLength) {
      bestLength = length;
      best = { firstIndex: items[start]?.index, lastIndex: current };
    }
    start = at + 1;
  }
  return best;
}

function createdAtOf(row: Row): string {
  return row.pending?.createdAt ?? row.message?.createdAt ?? '';
}

/** The message actions of later phases (docs/design: Main, the bar over a message under the pointer). */
const MESSAGE_ACTIONS: readonly {
  key: 'addReaction' | 'reply' | 'startThread' | 'forward' | 'save' | 'more';
  icon: IconName;
}[] = [
  { key: 'addReaction', icon: 'smile' },
  { key: 'reply', icon: 'reply' },
  { key: 'startThread', icon: 'thread' },
  { key: 'forward', icon: 'forward' },
  { key: 'save', icon: 'bookmark' },
  { key: 'more', icon: 'more' },
];

/**
 * Shown over the message under the pointer, with focus inside or tapped; the actions of later phases are passive. It
 * is built only for that one row, so a long list does not carry six buttons per message. Tab from the row reaches the
 * buttons and Escape returns to the row. On the person's own message the "more" button opens a menu with edit and
 * delete (the message is parsed for editing only now, for this one row).
 */
function MessageActions({
  message,
  editing,
  onReply,
  onReact,
  onPin,
  onSave,
  onThread,
  onForward,
  onMarkUnread,
}: {
  message: Message | undefined;
  editing: MessageEditing | undefined;
  /** Replies to this message: the reply button works. */
  onReply: (() => void) | undefined;
  /** Reacts to this message with the emoji picked: the add reaction button works. */
  onReact: ((emoji: string) => void) | undefined;
  /** Pins this message, or takes its pin away (`pinned`: it is pinned now): the pin button is drawn. */
  onPin: { pinned: boolean; toggle: () => void } | undefined;
  /** Saves this message or sets a reminder (the save button opens the menu); absent: the button stays passive. */
  onSave: { message: Message; saving: MessageSaving } | undefined;
  /** Opens this message's thread, or starts one (`exists`: it has one): the thread button works. */
  onThread: { exists: boolean; open: () => void } | undefined;
  /** Forwards this message: the "İlet" button is drawn. */
  onForward: (() => void) | undefined;
  /** Marks the conversation unread from this message on: the menu's first item. */
  onMarkUnread: (() => void) | undefined;
}) {
  const t = useTranslate(messages);
  const tSaved = useTranslate(savedMessages);
  const [picking, setPicking] = useState(false);
  const reactRef = useRef<HTMLButtonElement>(null);
  const closePicker = useCallback((returnFocus: boolean) => {
    setPicking(false);
    if (returnFocus) reactRef.current?.focus();
  }, []);
  const entries: MenuEntry[] = [];
  if (onMarkUnread) {
    entries.push({
      kind: 'item',
      id: 'markUnread',
      label: t('markUnread'),
      shortcut: t('markUnreadShortcut'),
      onSelect: onMarkUnread,
    });
  }

  if (editing && message) {
    // A copy has no content of its own: it follows its original, so only its owner's delete is offered.
    if (
      !message.forward &&
      message.kind !== 'poll' &&
      editableBlocks(message.blocks, message.text) !== null
    ) {
      entries.push({
        kind: 'item',
        id: 'edit',
        label: t('editMessage'),
        onSelect: () => {
          editing.start(message.id);
        },
      });
    }

    entries.push({
      kind: 'item',
      id: 'delete',
      label: t('deleteMessage'),
      danger: true,
      onSelect: () => {
        editing.remove(message.id);
      },
    });
  }

  return (
    <>
      <div className="bm-actions">
        {MESSAGE_ACTIONS.map((action) =>
          action.key === 'addReaction' && onReact ? (
            <button
              key={action.key}
              ref={reactRef}
              type="button"
              aria-label={t('addReaction')}
              title={t('addReaction')}
              aria-haspopup="dialog"
              aria-expanded={picking}
              onClick={() => {
                setPicking((value) => !value);
              }}
            >
              <Icon name={action.icon} size={16} />
            </button>
          ) : action.key === 'more' && entries.length > 0 ? (
            <MenuButton
              key={action.key}
              label={t(action.key)}
              button={<Icon name={action.icon} size={16} />}
              menuClassName="bm-actions__menu"
              placement="auto"
              entries={entries}
            />
          ) : action.key === 'save' && onSave ? (
            <MenuButton
              key={action.key}
              label={tSaved('savedMenu')}
              button={<Icon name={action.icon} size={16} />}
              menuClassName="bm-actions__menu"
              placement="auto"
              entries={savedMenuEntries(onSave.message, onSave.saving, tSaved)}
            />
          ) : action.key === 'startThread' && onThread ? (
            <button
              key={action.key}
              type="button"
              aria-label={t(onThread.exists ? 'openThread' : 'startThread')}
              title={t(onThread.exists ? 'openThread' : 'startThread')}
              onClick={onThread.open}
            >
              <Icon name={action.icon} size={16} />
            </button>
          ) : action.key === 'forward' ? (
            onForward ? (
              <button
                key={action.key}
                type="button"
                aria-label={t('forward')}
                title={t('forward')}
                onClick={onForward}
              >
                <Icon name={action.icon} size={16} />
              </button>
            ) : null
          ) : action.key === 'reply' && onReply ? (
            <button
              key={action.key}
              type="button"
              aria-label={t('reply')}
              title={t('reply')}
              onClick={onReply}
            >
              <Icon name={action.icon} size={16} />
            </button>
          ) : (
            <SoonButton key={action.key} label={t(action.key)} soon={t('soon')}>
              <Icon name={action.icon} size={16} />
            </SoonButton>
          ),
        ).flatMap((button, at) =>
          // The pin button comes right after "save".
          MESSAGE_ACTIONS[at]?.key === 'save' && onPin
            ? [
                button,
                <button
                  key="pin"
                  type="button"
                  aria-label={t(onPin.pinned ? 'unpinMessage' : 'pinMessage')}
                  title={t(onPin.pinned ? 'unpinMessage' : 'pinMessage')}
                  onClick={onPin.toggle}
                >
                  <Icon name="pin" size={16} />
                </button>,
              ]
            : [button],
        )}
      </div>
      {picking && onReact && (
        <ReactionPicker
          button={reactRef}
          onPick={(emoji) => {
            closePicker(true);
            onReact(emoji);
          }}
          onClose={closePicker}
        />
      )}
    </>
  );
}

/** The line under a root: how many replies its thread has and when the latest came; it opens the thread. */
function ThreadSummaryButton({
  message,
  thread,
  threading,
  locale,
}: {
  message: Message;
  thread: ThreadSummary;
  threading: MessageThreading;
  locale: Locale;
}) {
  const t = useTranslate(messages);
  const count =
    thread.replyCount === 1
      ? t('replyCountOne')
      : t('replyCount', { count: formatCount(thread.replyCount, locale) });
  return (
    <button
      type="button"
      className="bm-thread-link"
      data-thread-for={message.id}
      onClick={() => {
        threading.open(message);
      }}
    >
      <b>{count}</b>
      {thread.lastReplyAt && (
        <span className="ph-muted">
          {' '}
          ·{' '}
          {t('threadLastReply', {
            time: formatMessageTime(new Date(thread.lastReplyAt), locale, new Date()),
          })}
        </span>
      )}
    </button>
  );
}

/** The small label of a reference row ("also send to channel"): the reply is in a thread, which the label opens. */
function ThreadLabel({
  messageId,
  threadId,
  rootMessageId,
  threading,
}: {
  messageId: string;
  threadId: string;
  rootMessageId: string | undefined;
  threading: MessageThreading;
}) {
  const t = useTranslate(messages);
  return (
    <button
      type="button"
      className="bm-thread-label"
      onClick={() => {
        threading.openThread(threadId, messageId, rootMessageId);
      }}
    >
      <Icon name="thread" size={12} /> {t('threadBroadcast')}
    </button>
  );
}

const MessageRow = memo(function MessageRow({
  row,
  tabStop,
  position,
  authorName,
  mentionName,
  ownAccountId,
  ownName,
  locale,
  onRetry,
  onDiscard,
  onJoin,
  editing,
  isEditing,
  onReply,
  reacting,
  pinning,
  saving,
  threading,
  forwarding,
  onMarkUnread,
  seenText,
  onJump,
  quoteReachable,
  flash,
}: {
  row: Row;
  /** The list's one tab stop (roving tabindex); the other rows are reached by the arrow keys. */
  tabStop: boolean;
  /** One-based place in the feed (aria-posinset); the size is unknown, as more pages load. */
  position: number;
  authorName: (accountId: string) => string;
  /** The name of a mentioned member if the client knows it. */
  mentionName?: ((accountId: string) => string | undefined) | undefined;
  ownAccountId: string | undefined;
  ownName: string;
  locale: Locale;
  onRetry: (clientMessageId: string) => void;
  onDiscard: (clientMessageId: string) => void;
  onJoin: (clientMessageId: string) => void;
  editing: MessageEditing | undefined;
  /** This row's message is the one being edited. */
  isEditing: boolean;
  onReply: ((message: Message) => void) | undefined;
  reacting: MessageReacting | undefined;
  pinning: MessagePinning | undefined;
  saving: MessageSaving | undefined;
  threading: MessageThreading | undefined;
  forwarding: MessageForwarding | undefined;
  onMarkUnread: ((message: Message) => void) | undefined;
  /** Who has seen this message (the person's own newest one), when it is known. */
  seenText: string | undefined;
  onJump: (messageId: string, keyboard: boolean) => void;
  /** The original of this row's quote is in the list, or can be brought into it. */
  quoteReachable: boolean;
  /** This row is the original the person just jumped to. */
  flash: boolean;
}) {
  const now = new Date();
  // Polls are on (the conversation provides them): a poll message draws as a poll, otherwise as its question.
  const pollsOn = usePollsOn();
  // Attachments are on (the conversation provides them): the files of a message are drawn under its content.
  const attachmentsOn = useAttachments() !== null;
  const [hovered, setHovered] = useState(false);
  const [focused, setFocused] = useState(false);
  const [tapped, setTapped] = useState(false);
  const rowRef = useRef<HTMLDivElement>(null);
  const headId = useId();
  // Stable, so the chips (memoized) are not drawn again with every row.
  const nameOf = useCallback(
    (accountId: string) => (accountId === ownAccountId ? ownName : authorName(accountId)),
    [ownAccountId, ownName, authorName],
  );
  // A press that focuses the row (mouse, finger) is not keyboard focus: it must not pin the action bar open.
  const pressed = useRef(false);
  const t = useTranslate(messages);
  const pending = row.pending;
  const message = row.message;
  const mine = pending !== undefined || message?.authorAccountId === ownAccountId;
  // Own messages carry the account's name, as everyone else sees them (docs/design: Thread).
  const authorId = message?.authorAccountId ?? ownAccountId ?? '';
  const name = mine ? ownName : authorName(authorId);
  const createdAt = pending?.createdAt ?? message?.createdAt ?? '';
  const text = pending?.text ?? message?.text ?? '';
  const deleted = Boolean(message?.deletedAt);
  const editingMessage = editing && message && isEditing ? message : undefined;
  const editingThis = editingMessage !== undefined;
  const quote = pending?.replyTo ?? message?.replyTo ?? undefined;
  const quoteAuthor = quote?.authorAccountId ?? '';
  // Confirmed and not deleted: any message can be replied to (an unsent one has no id yet).
  const replyTarget = onReply && message && !deleted ? message : undefined;
  // Confirmed, not deleted and carrying reactions (the server has them on): any message can be reacted to.
  const reactTarget = message && !deleted && !row.overlay && message.reactions ? message : undefined;
  // Confirmed, not deleted and carrying `pinned` (the server has pins on), for a person who may pin.
  const pinTarget =
    pinning && message && !deleted && !row.overlay && message.pinned !== undefined ? message : undefined;
  // Confirmed and not deleted: any message can be saved, whether the server has saved items on is learned from its answer.
  const saveTarget = saving && message && !deleted && !row.overlay ? message : undefined;
  // Confirmed, not deleted and a plain message (`kind` is sent only with threads on): it can have a thread. A reference
  // row stands for a reply that is in a thread already.
  const threadTarget =
    threading && message && !deleted && !row.overlay && message.kind === 'text' ? message : undefined;
  // Confirmed and not deleted, of a kind the server forwards (the dialog is loaded only with its flag).
  const forwardTarget =
    forwarding?.open && message && !pending && !row.overlay && canForward(message) ? message : undefined;
  const forward = message?.forward ?? undefined;
  // A copy shows its original's files, never when the original is deleted or hidden; they are not the forwarder's to delete.
  const files =
    attachmentsOn && !deleted && !(forward && (forward.deleted || forward.hidden === true))
      ? (pending?.attachments ?? message?.attachments)
      : undefined;
  const openForwarded = forwarding?.goToOriginal;
  // Own, confirmed and not deleted: the only messages that can be edited or deleted here.
  const manageable =
    editing !== undefined &&
    message !== undefined &&
    !row.overlay &&
    !deleted &&
    ownAccountId !== undefined &&
    message.authorAccountId === ownAccountId;
  // The row takes the focus back when its editor closes.
  const wasEditing = useRef(false);
  useEffect(() => {
    if (wasEditing.current && !editingThis) {
      // The editor that had the focus is gone: the row takes it, unless the person has moved on.
      const active = document.activeElement;
      if (active === null || active === document.body || rowRef.current?.contains(active)) {
        rowRef.current?.focus({ preventScroll: true });
      }
    }
    wasEditing.current = editingThis;
  }, [editingThis]);
  // Focus can leave the row with no blur: a focused element inside it that is removed (the item of a menu closed by a
  // press elsewhere, the bar's button when an edit starts) drops the focus to the page, and the row never hears of
  // it. While focus or a tap keeps the bar shown, the next focus move, press or key outside the row checks that the
  // focus is still inside, so a bar cannot stay behind on a row the person has left. Only such a row listens.
  const pinned = focused || tapped;
  useEffect(() => {
    if (!pinned) return;
    const check = (event: Event) => {
      const element = rowRef.current;
      if (!element || (event.target instanceof Node && element.contains(event.target))) return;
      if (element.contains(document.activeElement)) return;
      setFocused(false);
      setTapped(false);
    };
    const options = { capture: true, passive: true };
    document.addEventListener('focusin', check, options);
    document.addEventListener('pointerup', check, options);
    document.addEventListener('keyup', check, options);
    return () => {
      document.removeEventListener('focusin', check, options);
      document.removeEventListener('pointerup', check, options);
      document.removeEventListener('keyup', check, options);
    };
  }, [pinned]);
  if (message && deleted) {
    // A tombstone (ADR 0011): its place stays, with no author, avatar or actions.
    return (
      <div
        ref={rowRef}
        className={
          flash ? 'bm-message bm-message--deleted bm-message--flash' : 'bm-message bm-message--deleted'
        }
        role="article"
        aria-labelledby={headId}
        aria-posinset={position}
        aria-setsize={-1}
        data-row-key={row.key}
        tabIndex={tabStop ? 0 : -1}
      >
        <p className="bm-tombstone" id={headId}>
          {t('messageDeleted')}
        </p>
        {/* Deleting a root keeps its thread: it stays openable. */}
        {message.thread && threading && (
          <ThreadSummaryButton
            message={message}
            thread={message.thread}
            threading={threading}
            locale={locale}
          />
        )}
      </div>
    );
  }

  return (
    <div
      ref={rowRef}
      className={
        (pending?.status === 'failed' ? 'bm-message bm-message--failed' : 'bm-message') +
        (flash ? ' bm-message--flash' : '')
      }
      role="article"
      aria-labelledby={headId}
      aria-posinset={position}
      aria-setsize={-1}
      data-row-key={row.key}
      tabIndex={tabStop ? 0 : -1}
      // The action bar is built only for the row under the pointer, with focus inside, or tapped: not for every row.
      onPointerEnter={(event) => {
        if (event.pointerType === 'mouse') setHovered(true);
      }}
      onPointerLeave={() => {
        setHovered(false);
      }}
      onPointerDownCapture={() => {
        pressed.current = true;
      }}
      onFocus={() => {
        if (!pressed.current) setFocused(true);
        pressed.current = false;
      }}
      onBlur={(event) => {
        if (event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget)) return;
        setFocused(false);
        setTapped(false);
      }}
      onPointerUp={(event) => {
        pressed.current = false;
        // A tap on touch or pen has no hover: it shows the bar, and a second tap on the message hides it.
        if (
          event.pointerType === 'mouse' ||
          (event.target as HTMLElement).closest('.bm-actions, .bm-react-picker, button, a')
        )
          return;
        setTapped((value) => !value);
      }}
      // Alt+click on a message marks the conversation unread from it (docs/contracts/phase-2.md, flow 3).
      onClick={(event) => {
        if (!event.altKey || !onMarkUnread || !message || pending || deleted || row.overlay) return;
        event.preventDefault();
        onMarkUnread(message);
      }}
      onKeyDownCapture={(event) => {
        if (event.key !== 'Escape') return;
        // Closing the bar that a tap opened is this Escape's use: it must not also mark the channel read.
        if (tapped) event.preventDefault();
        setTapped(false);
        // From inside the action bar back to the row; Escape elsewhere is left alone.
        // The open menu closes itself first (and returns to its button); the next Escape returns to the row.
        if (
          (event.target as HTMLElement).closest('.bm-actions') &&
          !(event.target as HTMLElement).closest('[role="menu"]')
        ) {
          event.preventDefault();
          event.stopPropagation();
          rowRef.current?.focus({ preventScroll: true });
        }
      }}
    >
      {(hovered || focused || tapped) && !pending && !editingThis && (
        <MessageActions
          message={manageable ? message : undefined}
          editing={manageable ? editing : undefined}
          onReact={
            reactTarget && reacting
              ? (emoji) => {
                  reacting.toggle(reactTarget, emoji);
                }
              : undefined
          }
          onSave={saveTarget && saving ? { message: saveTarget, saving } : undefined}
          onPin={
            pinTarget && pinning
              ? {
                  pinned: pinTarget.pinned !== null && pinTarget.pinned !== undefined,
                  toggle: () => {
                    pinning.toggle(pinTarget);
                  },
                }
              : undefined
          }
          onThread={
            threadTarget && threading
              ? {
                  exists: threadTarget.thread != null,
                  open: () => {
                    threading.open(threadTarget);
                  },
                }
              : undefined
          }
          onForward={
            forwardTarget && forwarding?.open
              ? () => {
                  forwarding.open?.(forwardTarget);
                }
              : undefined
          }
          onReply={
            replyTarget && onReply
              ? () => {
                  onReply(replyTarget);
                }
              : undefined
          }
          onMarkUnread={
            onMarkUnread && message && !row.overlay
              ? () => {
                  onMarkUnread(message);
                }
              : undefined
          }
        />
      )}
      <Avatar name={name} toneKey={authorId} shape="square" size="lg" />
      <div className="bm-message__body">
        {message?.kind === 'thread_broadcast' && message.broadcastOf && threading && (
          <ThreadLabel
            messageId={message.id}
            threadId={message.broadcastOf.threadId}
            rootMessageId={message.broadcastOf.rootMessageId ?? undefined}
            threading={threading}
          />
        )}
        {quote && (
          <QuoteLine
            quote={quote}
            authorId={quoteAuthor}
            name={quoteAuthor !== '' && quoteAuthor === ownAccountId ? ownName : authorName(quoteAuthor)}
            canJump={quoteReachable}
            onJump={onJump}
          />
        )}
        <p className="bm-message__head" id={headId}>
          <b>{name}</b>{' '}
          <time className="ph-muted" dateTime={createdAt}>
            {formatMessageTime(new Date(createdAt), locale, now)}
          </time>
          {message?.editedAt && !forward && <span className="ph-muted"> · {t('edited')}</span>}
        </p>
        {message?.pinned && <PinMark message={message} nameOf={nameOf} locale={locale} />}
        {message?.saved && <SavedMark message={message} locale={locale} />}
        {/* Plain text, never markup: React escapes it; line breaks are kept by the style. */}
        {editing && editingMessage ? (
          <Suspense fallback={<p className="bm-text bm-text--sending">{text}</p>}>
            <MessageEditor
              initial={editableBlocks(editingMessage.blocks, text) ?? []}
              onSave={(blocks) => editing.save(editingMessage.id, blocks)}
              onCancel={editing.cancel}
              takeFocus={() => editing.takeFocus(editingMessage.id)}
            />
          </Suspense>
        ) : pollsOn && message?.kind === 'poll' && !pending ? (
          <Suspense fallback={<p className="bm-text">{text}</p>}>
            <PollRow message={message} />
          </Suspense>
        ) : message && forward ? (
          <ForwardedContent
            message={message}
            forward={forward}
            nameOf={nameOf}
            mentionName={mentionName}
            locale={locale}
            onGoToOriginal={
              openForwarded
                ? () => {
                    openForwarded(forward, message.id);
                  }
                : undefined
            }
          />
        ) : text === '' && files && files.length > 0 ? null : config.richTextEnabled ? (
          <MessageBody
            blocks={pending?.blocks ?? message?.blocks}
            text={text}
            sending={pending?.status === 'sending'}
            {...(mentionName ? { mentionName } : {})}
          />
        ) : (
          <p className={pending?.status === 'sending' ? 'bm-text bm-text--sending' : 'bm-text'}>{text}</p>
        )}
        {files && files.length > 0 && !editingThis && (
          <Suspense fallback={null}>
            <AttachmentList
              files={files}
              messageId={message?.id}
              authorAccountId={forward ? '' : authorId}
              sending={pending !== undefined}
            />
          </Suspense>
        )}
        {message && !pending && <ReactionChips message={message} nameOf={nameOf} reacting={reacting} />}
        {message?.thread && threading && !pending && (
          <ThreadSummaryButton
            message={message}
            thread={message.thread}
            threading={threading}
            locale={locale}
          />
        )}
        {seenText && <p className="bm-seen">{seenText}</p>}
        {pending?.status === 'sending' && <p className="bm-message__state ph-muted">{t('sending')}</p>}
        {pending?.status === 'failed' && (
          <p className="bm-message__state bm-message__error">
            {isRefusedContent(pending.code)
              ? t(refusalKey(pending.code ?? '', pending.reason))
              : pending.code === 'messaging.thread_invalid'
                ? t('threadInvalid')
                : pending.code === 'messaging.conversation_not_found'
                  ? t('channelGone')
                  : pending.code === 'messaging.not_a_member'
                    ? t('notAMember')
                    : pending.code === 'messaging.conversation_archived'
                      ? t('sendArchived')
                      : pending.code === 'messaging.rate_limited'
                        ? t('rateLimited')
                        : t('sendFailed')}{' '}
            {pending.code === 'messaging.not_a_member' && (
              <button
                type="button"
                className="ph-link"
                onClick={() => {
                  onJoin(pending.clientMessageId);
                }}
              >
                {t('join')}
              </button>
            )}{' '}
            {!isRefusedContent(pending.code) && (
              <button
                type="button"
                className="ph-link"
                onClick={() => {
                  onRetry(pending.clientMessageId);
                }}
              >
                {t('retry')}
              </button>
            )}{' '}
            <button
              type="button"
              className="ph-link"
              onClick={() => {
                onDiscard(pending.clientMessageId);
              }}
            >
              {t('discard')}
            </button>
          </p>
        )}
      </div>
    </div>
  );
});
