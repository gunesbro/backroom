import type { Message } from './api';

/** The kinds of message the server forwards: a plain message, or the reference row of a reply (it stands for the reply). */
export function canForward(message: Message): boolean {
  return (
    !message.deletedAt &&
    // A copy is forwarded as its original: a reader who cannot read it (no link) would be refused.
    (!message.forward || (!message.forward.deleted && !!message.forward.originalMessageId)) &&
    (message.kind === undefined || message.kind === 'text' || message.kind === 'thread_broadcast')
  );
}
