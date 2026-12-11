import { config } from '@/config';
import type { Message } from '../api';
import type { AttachmentKey } from './attachments-messages';
import type { Attachment } from './types';

type Translate = (key: AttachmentKey, values?: Readonly<Record<string, string | number>>) => string;

/** One line for the files of a message: the first name, and how many more there are. Empty without files. */
export function summarizeFiles(files: readonly Attachment[] | null | undefined, t: Translate): string {
  const first = files?.[0];
  if (first === undefined || !files) return '';
  return files.length === 1 ? first.name : t('fileOnlyMore', { name: first.name, count: files.length - 1 });
}

/**
 * What a message says in a list or a preview: its text, or, when it has none and carries files (and attachments are on),
 * the names of the files, so a message of files only is never an empty line.
 */
export function textOrFiles(
  message: Pick<Message, 'text' | 'attachments'>,
  text: string,
  t: Translate,
): string {
  if (text !== '' || !config.attachmentsEnabled) return text;
  return summarizeFiles(message.attachments, t);
}
