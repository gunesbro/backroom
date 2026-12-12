import { describe, expect, it } from 'vitest';
import { extensionLabel, nameLength, sizeParts, uploadName } from './format';

describe('sizeParts', () => {
  it.each([
    [0, 'en', 'sizeBytes', '0'],
    [900, 'en', 'sizeBytes', '900'],
    [1536, 'en', 'sizeKb', '1.5'],
    [250 * 1024, 'en', 'sizeKb', '250'],
    [Math.round(2.4 * 1024 * 1024), 'en', 'sizeMb', '2.4'],
    [Math.round(2.4 * 1024 * 1024), 'tr', 'sizeMb', '2,4'],
    [100 * 1024 * 1024, 'en', 'sizeMb', '100'],
    [3 * 1024 * 1024 * 1024, 'tr', 'sizeGb', '3'],
  ] as const)('SizeParts_Of%sBytesIn%s_Is%s_%s', (bytes, locale, key, value) => {
    expect(sizeParts(bytes, locale)).toEqual({ key, value });
  });
});

describe('extensionLabel', () => {
  it.each([
    ['tasarim-v2.pdf', 'PDF'],
    ['icon-set-v3.bin', 'BIN'],
    ['archive.tar.gz', 'GZ'],
    ['README', ''],
    ['.gitignore', ''],
    ['trailing.', ''],
    ['a.verylongextension', ''],
    ['a.b c', ''],
  ])('ExtensionLabel_Of%s_Is%s', (name, expected) => {
    expect(extensionLabel(name)).toBe(expected);
  });

  it('ExtensionLabel_WhenTheExtensionHasADottedI_UsesTheEnglishCapital', () => {
    // A Turkish-locale upper-casing would make this "İMG" and break the tile.
    expect(extensionLabel('photo.img')).toBe('IMG');
  });
});

describe('uploadName', () => {
  it('UploadName_WithADecomposedName_IsComposedAndTrimmed', () => {
    expect(uploadName('  Café.pdf ')).toBe('Café.pdf');
  });

  it('NameLength_CountsCodePointsNotCodeUnits', () => {
    expect(nameLength('a\u{1F600}b')).toBe(3);
  });
});

describe('sizeParts precise', () => {
  it.each([
    [14.2 * 1024 * 1024, 'en', '14.2'],
    [14.2 * 1024 * 1024, 'tr', '14,2'],
    [1.1 * 1024 * 1024, 'tr', '1,1'],
  ] as const)('SizeParts_PreciseFor%sBytesIn%s_Is%s', (bytes, locale, value) => {
    expect(sizeParts(bytes, locale, true)).toEqual({ key: 'sizeMb', value });
  });

  it('SizeParts_WithoutPrecise_StaysWholeFromTenMegabytes', () => {
    expect(sizeParts(14.2 * 1024 * 1024, 'en').value).toBe('14');
  });
});
