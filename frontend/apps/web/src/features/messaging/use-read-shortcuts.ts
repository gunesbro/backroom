import { useEffect, useRef } from 'react';

/** Where Escape belongs to something else that is open: a dialog, a menu, a list of choices. */
const OWNS_ESCAPE = 'dialog, [role="dialog"], [aria-modal="true"], [role="menu"], [role="listbox"]';

/**
 * Esc marks the open conversation read, Shift+Esc every conversation (docs/contracts/phase-2.md, flow 3). Escape has
 * many other uses (closing a menu, a dialog or a picker, cancelling an edit or a reply), and those come first: the
 * shortcut acts only on an Escape that nothing handled (`defaultPrevented`), that did not come from inside a dialog or
 * a menu, and is not part of composing text with an input method. `markRead` answers whether it did anything, so an
 * Escape with nothing to mark is left alone.
 */
export function useReadShortcuts({
  enabled,
  markRead,
  markAllRead,
}: {
  enabled: boolean;
  markRead: () => boolean;
  markAllRead: () => void;
}): void {
  const latest = useRef({ markRead, markAllRead });
  useEffect(() => {
    latest.current = { markRead, markAllRead };
  });
  useEffect(() => {
    if (!enabled) return;
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.defaultPrevented || event.isComposing) return;
      if (event.ctrlKey || event.altKey || event.metaKey) return;
      if (event.target instanceof Element && event.target.closest(OWNS_ESCAPE)) return;
      if (event.shiftKey) {
        event.preventDefault();
        latest.current.markAllRead();
      } else if (latest.current.markRead()) {
        event.preventDefault();
      }
    };
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [enabled]);
}
