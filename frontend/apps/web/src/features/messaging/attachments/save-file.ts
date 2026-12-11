/** How long the object URL of a saved file lives: the download starts at once, the URL is only the way there. */
const REVOKE_AFTER_MS = 60_000;

/**
 * Hands bytes to the browser's download manager under the given name. The bytes came from our own API call (the signed
 * storage URL stays inside it and is never shown, stored or logged); the object URL is local to this page.
 */
export function saveBlob(blob: Blob, name: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.rel = 'noopener';
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => {
    URL.revokeObjectURL(url);
  }, REVOKE_AFTER_MS);
}
