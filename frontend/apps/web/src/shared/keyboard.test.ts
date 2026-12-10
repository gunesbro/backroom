import { describe, expect, it } from 'vitest';
import { isComposingKey } from './keyboard';

// keyCode is deprecated, but WebKit's confirming key is only recognizable by it, so the tests have to set it.
function keyDown(key: string, keyCode: number): KeyboardEvent {
  // eslint-disable-next-line @typescript-eslint/no-deprecated
  return new KeyboardEvent('keydown', { key, keyCode });
}

describe('isComposingKey', () => {
  it('IsComposingKey_WhenComposing_ReturnsTrue', () => {
    expect(isComposingKey(new KeyboardEvent('keydown', { key: 'Enter', isComposing: true }))).toBe(true);
  });

  it('IsComposingKey_WhenWebKitConfirmsAfterCompositionEnd_ReturnsTrue', () => {
    // WebKit: isComposing is already false, keyCode is 229.
    expect(isComposingKey(keyDown('Enter', 229))).toBe(true);
  });

  it('IsComposingKey_WhenPlainEnter_ReturnsFalse', () => {
    expect(isComposingKey(keyDown('Enter', 13))).toBe(false);
  });
});
