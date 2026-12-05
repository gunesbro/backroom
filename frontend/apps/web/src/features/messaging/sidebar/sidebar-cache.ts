import type { QueryClient } from '@tanstack/react-query';
import type { Channel } from '../api';
import { conversationsKey, type ConversationPages } from '../queries';
import { lastSeenSeq } from '../seq-memory';
import { defaultSections, type SidebarPrefs, type SidebarSection } from './types';

/** The person's sections (built-in ones included), under the organization; nothing of it is shared with other people. */
export const sectionsKey = (orgId: string) => ['orgs', orgId, 'sidebar', 'sections'] as const;

/** Sections in the order the sidebar draws them: `(position, id)`, ids compared as plain strings (never by locale). */
export function orderSections(sections: readonly SidebarSection[]): SidebarSection[] {
  return sections.toSorted((a, b) => a.position - b.position || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
}

export function readSections(queryClient: QueryClient, orgId: string): SidebarSection[] {
  return queryClient.getQueryData<SidebarSection[]>(sectionsKey(orgId)) ?? defaultSections();
}

export function writeSections(
  queryClient: QueryClient,
  orgId: string,
  change: (sections: SidebarSection[]) => SidebarSection[],
): void {
  queryClient.setQueryData<SidebarSection[]>(sectionsKey(orgId), (current) =>
    orderSections(change(current ?? defaultSections())),
  );
}

/** Changes one conversation of the sidebar's list in place; the list's other items keep their identity (rows stay memoized). */
export function updateConversation(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  change: (conversation: Channel) => Channel,
): boolean {
  let found = false as boolean;
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    if (!data) return data;
    let changed = false as boolean;
    const pages = data.pages.map((page) => {
      if (!page.conversations.some(({ id }) => id === conversationId)) return page;
      changed = true;
      found = true;
      return {
        ...page,
        conversations: page.conversations.map((item) => (item.id === conversationId ? change(item) : item)),
      };
    });
    return changed ? { ...data, pages } : data;
  });
  return found;
}

function withoutHiddenAt(item: Channel): Channel {
  const rest = { ...item };
  delete rest.hiddenAtSeq;
  return rest;
}

export function prefsOf(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
): SidebarPrefs | undefined {
  return queryClient
    .getQueryData<ConversationPages>(conversationsKey(orgId))
    ?.pages.flatMap((page) => page.conversations)
    .find(({ id }) => id === conversationId)?.prefs;
}

/**
 * Sets a conversation's prefs. A hide remembers the newest message number known at that moment: a message with a higher
 * number shows the conversation again (docs/contracts/phase-2.md, "Prefs"), and a show clears it.
 */
export function setPrefs(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  prefs: SidebarPrefs,
): boolean {
  return updateConversation(queryClient, orgId, conversationId, (item) => {
    const rest = withoutHiddenAt(item);
    if (!prefs.hidden) return { ...rest, prefs };
    const hiddenAtSeq =
      item.prefs?.hidden === true && item.hiddenAtSeq !== undefined
        ? item.hiddenAtSeq
        : (item.lastMessageSeq ?? lastSeenSeq(orgId, conversationId) ?? 0);
    return { ...rest, prefs, hiddenAtSeq };
  });
}

/** A message arrived in a conversation: a hidden one shows again when the message is newer than the one it was hidden at. */
export function noteMessageForHidden(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  seq: number,
): void {
  if (prefsOf(queryClient, orgId, conversationId)?.hidden !== true) return;
  updateConversation(queryClient, orgId, conversationId, (item) => {
    if (item.prefs?.hidden !== true || seq <= (item.hiddenAtSeq ?? 0)) return item;
    const rest = withoutHiddenAt(item);
    return { ...rest, prefs: { ...item.prefs, hidden: false } };
  });
}

/** A section was deleted: its conversations lose their `sectionId` here, as they do on the server and on every device. */
export function releaseSection(queryClient: QueryClient, orgId: string, sectionId: string): void {
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    if (!data) return data;
    let changed = false as boolean;
    const pages = data.pages.map((page) => {
      if (!page.conversations.some((item) => item.prefs?.sectionId === sectionId)) return page;
      changed = true;
      return {
        ...page,
        conversations: page.conversations.map((item) =>
          item.prefs?.sectionId === sectionId ? { ...item, prefs: { ...item.prefs, sectionId: null } } : item,
        ),
      };
    });
    return changed ? { ...data, pages } : data;
  });
}

/** Sections were read: a conversation that names one that does not exist (deleted on another device) loses its `sectionId`. */
export function releaseMissingSections(
  queryClient: QueryClient,
  orgId: string,
  existing: ReadonlySet<string>,
): void {
  const missing = (item: Channel) => item.prefs?.sectionId != null && !existing.has(item.prefs.sectionId);
  queryClient.setQueryData<ConversationPages>(conversationsKey(orgId), (data) => {
    if (!data?.pages.some((page) => page.conversations.some(missing))) return data;
    return {
      ...data,
      pages: data.pages.map((page) => ({
        ...page,
        conversations: page.conversations.map((item) =>
          missing(item) && item.prefs ? { ...item, prefs: { ...item.prefs, sectionId: null } } : item,
        ),
      })),
    };
  });
}

export const samePrefs = (a: SidebarPrefs | undefined, b: SidebarPrefs | undefined) =>
  a === b ||
  (a !== undefined &&
    b !== undefined &&
    a.starred === b.starred &&
    a.muted === b.muted &&
    a.mutedUntil === b.mutedUntil &&
    a.hidden === b.hidden &&
    a.sectionId === b.sectionId);

/**
 * The prefs sync carried for a conversation, put on its list item (the item itself when nothing changed). A conversation
 * that is hidden now remembers the newest message number the sync knew, as a hide made here does.
 */
export function withSyncedPrefs(item: Channel, prefs: SidebarPrefs, lastMessageSeq: number): Channel {
  if (samePrefs(item.prefs, prefs)) return item;
  const rest = withoutHiddenAt(item);
  if (!prefs.hidden) return { ...rest, prefs };
  const keep = item.prefs?.hidden === true ? item.hiddenAtSeq : undefined;
  return { ...rest, prefs, hiddenAtSeq: keep ?? lastMessageSeq };
}

/** The sections a sync carried (the whole list), as the query cache's now. */
export function applySyncedSections(
  queryClient: QueryClient,
  orgId: string,
  sections: readonly SidebarSection[],
): void {
  queryClient.setQueryData<SidebarSection[]>(sectionsKey(orgId), orderSections(sections));
  releaseMissingSections(queryClient, orgId, new Set(sections.map(({ id }) => id)));
}

/** Two sections with the same content (the query cache copies what it stores, so identity says nothing). */
export const sameSection = (a: SidebarSection | undefined, b: SidebarSection): boolean =>
  a !== undefined &&
  a.id === b.id &&
  a.kind === b.kind &&
  a.name === b.name &&
  a.position === b.position &&
  a.collapsed === b.collapsed &&
  a.show === b.show &&
  a.sort === b.sort &&
  a.maxItems === b.maxItems;

/** A live message was posted in a listed conversation: it moves up in "recent activity" order (by the message's time). */
export function noteActivity(
  queryClient: QueryClient,
  orgId: string,
  conversationId: string,
  at: number,
): void {
  updateConversation(queryClient, orgId, conversationId, (item) =>
    item.lastActivityAt !== undefined && item.lastActivityAt >= at ? item : { ...item, lastActivityAt: at },
  );
}
