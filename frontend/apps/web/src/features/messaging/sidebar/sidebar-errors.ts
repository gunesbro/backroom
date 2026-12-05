import type { Locale } from '@backroom/i18n';
import { ApiError } from '@/shared/http';
import { conversationErrorText } from '../conversation-errors';
import type { MessageKey } from '../messages';
import type { SidebarMessageKey } from './sidebar-messages';

type Translate<K extends string> = (key: K, values?: Readonly<Record<string, string | number>>) => string;

const CODES: Readonly<Record<string, SidebarMessageKey>> = {
  'messaging.section_limit': 'sectionLimit',
  'messaging.section_invalid': 'sectionNameInvalid',
  'messaging.section_not_found': 'sectionGone',
  'messaging.prefs_invalid': 'prefsInvalid',
  'messaging.sidebar_prefs_unavailable': 'unavailable',
};

/** The server has the sidebar feature off: the client falls back to the plain lists. */
export function sidebarUnavailable(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'messaging.sidebar_prefs_unavailable';
}

/**
 * What to tell the person when a sidebar change failed (it was undone). A 429 names how long to wait; anything the
 * contract does not name is the generic text. Never carries what the person typed.
 */
export function sidebarErrorText(
  error: unknown,
  t: Translate<SidebarMessageKey>,
  tMain: Translate<MessageKey>,
  locale: Locale,
): string {
  if (error instanceof ApiError) {
    if (error.code === 'messaging.section_invalid' && error.reason !== 'name') return tMain('generic');
    const key = CODES[error.code];
    if (key) return t(key);
  }

  return conversationErrorText(error, tMain, locale);
}
