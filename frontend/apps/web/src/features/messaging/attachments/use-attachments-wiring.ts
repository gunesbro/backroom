import { useMemo } from 'react';
import { config } from '@/config';
import type { MessagingApi } from '../api';
import type { AttachmentsContextValue } from './attachments-context';
import type { ComposerAttachments } from './use-attachment-uploads';

/** What the files of a message need: nothing when attachments are off or the client has no file calls. */
export function useAttachmentsContextValue(
  api: MessagingApi,
  orgId: string,
  ownAccountId: string | undefined,
): AttachmentsContextValue | null {
  const files = api.files;
  return useMemo(
    () => (config.attachmentsEnabled && files ? { api: files, orgId, ownAccountId } : null),
    [files, orgId, ownAccountId],
  );
}

/** What a composer needs to take files for a conversation: nothing when attachments are off. */
export function useComposerAttachments(
  api: MessagingApi,
  orgId: string,
  conversationId: string,
): ComposerAttachments | undefined {
  const files = api.files;
  return useMemo(
    () => (config.attachmentsEnabled && files ? { api: files, orgId, conversationId } : undefined),
    [files, orgId, conversationId],
  );
}
