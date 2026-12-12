import type { Locale } from '@backroom/i18n';

/** The most files one message carries, and the largest file (docs/contracts/phase-2.md, flow 6). */
export const MAX_ATTACHMENTS = 10;
export const MAX_FILE_BYTES = 100 * 1024 * 1024;

const KB = 1024;
const MB = KB * 1024;
const GB = MB * 1024;

type SizeKey = 'sizeBytes' | 'sizeKb' | 'sizeMb' | 'sizeGb';

const numberFormats = new Map<string, Intl.NumberFormat>();
function numberFormat(locale: Locale, digits: number): Intl.NumberFormat {
  const key = `${locale}:${String(digits)}`;
  let format = numberFormats.get(key);
  if (!format) {
    format = new Intl.NumberFormat(locale, { maximumFractionDigits: digits });
    numberFormats.set(key, format);
  }
  return format;
}

/** The unit and the formatted number of a size ("2,4" and MB in Turkish, "2.4" in English), always in the given locale. */
export function sizeParts(bytes: number, locale: Locale): { key: SizeKey; value: string } {
  if (bytes < KB) return { key: 'sizeBytes', value: numberFormat(locale, 0).format(bytes) };
  if (bytes < MB)
    return { key: 'sizeKb', value: numberFormat(locale, bytes < 10 * KB ? 1 : 0).format(bytes / KB) };
  if (bytes < GB)
    return { key: 'sizeMb', value: numberFormat(locale, bytes < 10 * MB ? 1 : 0).format(bytes / MB) };
  return { key: 'sizeGb', value: numberFormat(locale, 1).format(bytes / GB) };
}

/**
 * The tile text of a file card ("PDF" in docs/design: Main): the extension in capitals, at most four letters; empty when
 * the name has none. Capitals are made with the English rules, so Turkish `i` never becomes `İ`.
 */
export function extensionLabel(name: string): string {
  const dot = name.lastIndexOf('.');
  if (dot <= 0 || dot === name.length - 1) return '';
  const extension = name.slice(dot + 1);
  if (extension.length > 4 || !/^[\p{L}\p{N}]+$/u.test(extension)) return '';
  return extension.toLocaleUpperCase('en-US');
}

/** The name the server accepts: NFC, trimmed, at most 255 code points (flow 6, step 1). */
export function uploadName(name: string): string {
  return name.normalize('NFC').trim();
}

export function nameLength(name: string): number {
  return Array.from(name).length;
}
