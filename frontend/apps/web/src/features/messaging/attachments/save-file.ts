import { isDesktopApp, tauriInvoke } from '@/features/auth';
import { LOOPBACK_HTTP_CELLS } from '../api';
import { isUploadUrlAllowed } from './files-api';

/**
 * Hands a signed URL (valid 60 seconds, answered with `Content-Disposition: attachment`) to the system: in the browser an
 * anchor with the `download` attribute, in the desktop app the system browser through the shell's opener plugin, because
 * the app window refuses to navigate away from the app itself (the same way links of a message open). The URL is used
 * once and dropped: never stored, shown or logged. A URL that is not https (or loopback http in development) is refused.
 */
export async function startDownload(url: string, name: string): Promise<void> {
  if (!isUploadUrlAllowed(url, LOOPBACK_HTTP_CELLS)) throw new Error('The download address is not allowed.');
  if (isDesktopApp()) {
    await tauriInvoke('plugin:opener|open_url', { url });
    return;
  }
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  // No referrer and no opener for the store.
  link.rel = 'noopener noreferrer';
  link.referrerPolicy = 'no-referrer';
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
}
