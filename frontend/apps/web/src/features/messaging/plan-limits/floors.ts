import type { Message, MessagePage } from '../api';

// The pure part of the plan's history boundary on the client (docs/contracts/phase-2.md, "Sequence numbers", "History
// boundary"): the lowest seq each conversation may show, and cutting messages at it. It imports no query code, so the
// page reader can use it.

/** A message that points at another one: a reply's quote, or a forwarded copy of an original that may be elsewhere. */
export const hasLink = (message: Message): boolean =>
  (message.replyTo !== undefined && message.replyTo !== null && !message.replyTo.deleted) ||
  (message.forward !== undefined && message.forward !== null && !message.forward.deleted);

/**
 * What a sync moved: the conversations whose boundary moved forward, and the time the visible history starts now (ms;
 * undefined when it is not known to be a plain passing of time, e.g. after a plan change: then every original may be hidden).
 */
export type Moved = { moved: ReadonlySet<string>; cutoff?: number | undefined };

/** The conversations that moved, and the one whose messages are looked at. */
export type MovedScope = Moved & { own: string };

/** Originals this much newer than the cutoff still count as possibly hidden (clock skew between devices and server). */
export const CUTOFF_SKEW_MS = 5 * 60_000;

/** Whether a quote may show a message the move hid: it is not held and its conversation moved. */
export function quotePossiblyHidden(
  quote: NonNullable<Message['replyTo']>,
  held: ReadonlySet<string>,
  scope: MovedScope,
): boolean {
  return !quote.deleted && !held.has(quote.messageId) && scope.moved.has(scope.own);
}

/**
 * Whether a copy may show an original the move hid: the original lies in a conversation that moved (or is not linked,
 * a private one, and may be in any), and it was posted before the new cutoff (with a margin for skew) or its time is
 * not known. An original posted after the cutoff cannot have been hidden by a plain passing of time.
 */
export function copyPossiblyHidden(copy: NonNullable<Message['forward']>, scope: MovedScope): boolean {
  if (copy.deleted || copy.hidden === true) return false;
  const original = copy.originalConversationId;
  if (original && !scope.moved.has(original)) return false;
  if (scope.cutoff === undefined) return true;
  const postedAt = copy.createdAt ? Date.parse(copy.createdAt) : Number.NaN;
  return Number.isNaN(postedAt) || postedAt < scope.cutoff + CUTOFF_SKEW_MS;
}

/** Whether a kept message may show something a boundary move hid. Only a read from the server knows. */
export function showsPossiblyHidden(message: Message, held: ReadonlySet<string>, scope: MovedScope): boolean {
  const { replyTo, forward } = message;
  return (
    (replyTo !== undefined && replyTo !== null && quotePossiblyHidden(replyTo, held, scope)) ||
    (forward !== undefined && forward !== null && copyPossiblyHidden(forward, scope))
  );
}

/**
 * The messages with what lies below `seq` taken out, and the quotes of what was taken out shown as deleted (nothing of
 * the author or the text stays, in memory or on disk). `unresolved`: a kept message may still show something that was
 * hidden by the move (see `showsPossiblyHidden`); the holder reads again or forgets it.
 */
export function hideBelow(
  messages: readonly Message[],
  seq: number,
  scope: MovedScope = { moved: new Set(), own: '' },
): { kept: Message[]; dropped: number; unresolved: boolean } {
  const hidden = new Set<string>();
  const held = new Set<string>();
  for (const message of messages) (message.seq < seq ? hidden : held).add(message.id);
  const kept: Message[] = [];
  let unresolved = false;
  for (const message of messages) {
    if (message.seq < seq) continue;
    const quote = message.replyTo;
    if (quote && !quote.deleted && hidden.has(quote.messageId)) {
      kept.push({ ...message, replyTo: { messageId: quote.messageId, deleted: true } });
      continue;
    }

    if (showsPossiblyHidden(message, held, scope)) unresolved = true;
    kept.push(message);
  }

  return { kept, dropped: messages.length - kept.length, unresolved };
}

/** A page of the server's answer without what lies below the floor (a read that was under way when the boundary moved). */
export function cutAtFloor(page: MessagePage, floor: number | undefined): MessagePage {
  if (floor === undefined || floor <= 0 || page.messages.every((message) => message.seq >= floor))
    return page;
  return {
    ...page,
    messages: hideBelow(page.messages, floor).kept,
    next: null,
    historyBoundaryReached: true,
  };
}

// The lowest seq each conversation may show, as the sync last heard it (0: nothing hidden). What is written to the
// device is cut at it, so a write that was under way when the boundary moved cannot bring a hidden message back. A
// conversation without an entry is unknown, and nothing of it is written (fail closed).
const floors = new Map<string, number>();
const MAX_FLOORS = 20_000;
const floorKey = (orgId: string, conversationId: string) => `${orgId}/${conversationId}`;

export function setFloor(orgId: string, conversationId: string, seq: number): void {
  const key = floorKey(orgId, conversationId);
  floors.delete(key);
  floors.set(key, seq);
  if (floors.size > MAX_FLOORS) {
    const oldest = floors.keys().next();
    if (!oldest.done) floors.delete(oldest.value);
  }
}

/** The floor the sync last set, or undefined when it has not (or the entry was dropped). */
export const knownFloor = (orgId: string, conversationId: string): number | undefined =>
  floors.get(floorKey(orgId, conversationId));

export const floorOf = (orgId: string, conversationId: string): number =>
  knownFloor(orgId, conversationId) ?? 0;

/** Forgets the floors of one organization (leaving it), or all of them (sign-out). */
export function forgetFloors(orgId?: string): void {
  if (orgId === undefined) floors.clear();
  else for (const key of [...floors.keys()]) if (key.startsWith(`${orgId}/`)) floors.delete(key);
}
