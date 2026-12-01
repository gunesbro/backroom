import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { Message, MessagingApi, ReadState } from './api';
import { listEpoch } from './read-state';

/** The first message the person had not read when the conversation was opened (or last marked unread). */
export type FirstUnread = { id: string; createdAt: string };

/**
 * Where the unread messages start: the first loaded message after the position that is not deleted and not the
 * person's own. When the loaded messages do not reach back to the position (more than a page was unread) it is read
 * from the server once, as the first message after the position.
 */
export function useFirstUnread({
  api,
  orgId,
  conversationId,
  baseline,
  confirmed,
  loadedFromStart,
  ownAccountId,
}: {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  baseline: Pick<ReadState, 'lastReadSeq' | 'version' | 'unreadCount'> | undefined;
  /** The loaded messages, oldest first. */
  confirmed: readonly Message[];
  /** There is nothing earlier than the oldest loaded message. */
  loadedFromStart: boolean;
  ownAccountId: string | undefined;
}): { first: FirstUnread | undefined; loaded: boolean } {
  const queryClient = useQueryClient();
  const position = baseline?.lastReadSeq ?? 0;
  const unread = (message: Message) =>
    message.seq > position && !message.deletedAt && message.authorAccountId !== ownAccountId;
  const oldest = confirmed[0];
  const reaches = loadedFromStart || (oldest !== undefined && oldest.seq <= position + 1);
  const inView = baseline && baseline.unreadCount > 0 && reaches ? confirmed.find(unread) : undefined;
  const fetched = useQuery({
    queryKey: ['orgs', orgId, 'conversations', conversationId, 'first-unread', position, baseline?.version],
    queryFn: async ({ signal }): Promise<FirstUnread | null> => {
      const epoch = listEpoch(queryClient, orgId);
      const page = await api.listMessages(
        orgId,
        conversationId,
        epoch === undefined ? { after: position } : { after: position, epoch },
        signal,
      );
      // Newest first: the oldest unread one is the last that is.
      const found = page.messages.findLast(unread);
      return found ? { id: found.id, createdAt: found.createdAt } : null;
    },
    enabled: baseline !== undefined && baseline.unreadCount > 0 && !reaches && confirmed.length > 0,
    staleTime: Infinity,
    retry: false,
  });
  if (inView) return { first: { id: inView.id, createdAt: inView.createdAt }, loaded: true };
  return { first: fetched.data ?? undefined, loaded: false };
}
