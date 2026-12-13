import { ApiError } from '@/shared/http';
import { parseQuotaUsage, type QuotaUsage } from './quota-usage';

/** How a failed upload is told: the key of the text and its values. Never a server text, never a file name from the server. */
export type UploadFailure = {
  key:
    | 'tooLarge'
    | 'nameInvalid'
    | 'rateLimited'
    | 'quotaExceeded'
    | 'quotaExceededUsage'
    | 'expired'
    | 'rejected'
    | 'typeMismatch'
    | 'forbidden'
    | 'unavailable'
    | 'stillChecking'
    | 'uploadFailed';
  seconds?: number;
  /** What the refusal for a full quota said about the usage. */
  usage?: QuotaUsage;
  /** A try again would give the same answer. */
  final: boolean;
};

/** The longest wait shown for a rate limit (a longer `Retry-After` is shown as is, capped so the text stays sensible). */
const MAX_SHOWN_SECONDS = 3600;

export function uploadFailure(error: unknown): UploadFailure {
  if (!(error instanceof ApiError)) return { key: 'uploadFailed', final: false };
  switch (error.code) {
    case 'files.too_large':
      return { key: 'tooLarge', final: true };
    case 'files.name_invalid':
    case 'files.upload_invalid':
      return { key: 'nameInvalid', final: true };
    case 'files.rate_limited':
      return {
        key: 'rateLimited',
        seconds: Math.min(Math.max(error.retryAfterSeconds ?? 60, 1), MAX_SHOWN_SECONDS),
        final: false,
      };
    case 'files.quota_exceeded': {
      // Not final: space can be freed, and trying again starts a new upload.
      const usage = parseQuotaUsage(error.extensions);
      return usage
        ? { key: 'quotaExceededUsage', usage, final: false }
        : { key: 'quotaExceeded', final: false };
    }
    case 'files.rejected':
      return { key: 'rejected', final: true };
    case 'files.type_mismatch':
      return { key: 'typeMismatch', final: true };
    case 'files.conversation_not_found':
      return { key: 'unavailable', final: true };
    // Only a completion answers this: a rejected (infected or unscannable) file is unknown afterwards.
    case 'files.not_found':
      return { key: 'rejected', final: true };
    case 'files.scan_pending':
      return { key: 'stillChecking', final: false };
    case 'client.upload_url':
      return { key: 'uploadFailed', final: true };
    default:
      if (error.status === 403) return { key: 'forbidden', final: true };
      if (error.status === 404 || error.status === 503) return { key: 'unavailable', final: false };
      return { key: 'uploadFailed', final: false };
  }
}
