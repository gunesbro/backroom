/**
 * Hands a signed URL to the browser's download manager under the given name. The URL (valid 60 seconds, answered with
 * `Content-Disposition: attachment`) is used once and dropped: never stored, shown or logged.
 */
export function startDownload(url: string, name: string): void {
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  // No referrer and no opener for the store; a new tab only if the browser ignores the attachment header.
  link.rel = 'noopener noreferrer';
  link.referrerPolicy = 'no-referrer';
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
}
