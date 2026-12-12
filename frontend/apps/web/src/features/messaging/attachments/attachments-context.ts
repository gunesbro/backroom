import { createContext, useContext } from 'react';
import type { FilesApi } from './types';

/** What the files of a message need from the conversation that shows them. Absent: attachments are off. */
export type AttachmentsContextValue = {
  api: FilesApi;
  orgId: string;
  ownAccountId: string | undefined;
};

export const AttachmentsContext = createContext<AttachmentsContextValue | null>(null);

export const useAttachments = (): AttachmentsContextValue | null => useContext(AttachmentsContext);
