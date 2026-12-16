import { ApiError } from '@/shared/http';
import type { AttachmentKey } from './attachments-messages';

/** The text of a download that failed: gone, still being checked, or a general failure. */
export function downloadErrorKey(error: unknown): AttachmentKey {
  if (error instanceof ApiError) {
    if (error.code === 'files.not_found') return 'downloadGone';
    if (error.status === 409) return 'downloadScanning';
  }
  return 'downloadFailed';
}
