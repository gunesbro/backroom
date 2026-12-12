import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const bridge = vi.hoisted(() => ({ desktop: false, invoke: vi.fn(() => Promise.resolve()) }));

vi.mock('@/features/auth', () => ({
  isDesktopApp: () => bridge.desktop,
  tauriInvoke: bridge.invoke,
}));

import { startDownload } from './save-file';

beforeEach(() => {
  bridge.desktop = false;
  bridge.invoke.mockClear();
});
afterEach(() => {
  vi.restoreAllMocks();
});

describe('startDownload', () => {
  it('Download_InTheBrowser_ClicksAnAnchorWithTheNameAndNoReferrer', async () => {
    const clicks: HTMLAnchorElement[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      clicks.push(this);
    });

    await startDownload('https://store.example.test/b/k?sig=1', 'plan.pdf');

    expect(clicks).toHaveLength(1);
    expect(clicks[0]?.href).toBe('https://store.example.test/b/k?sig=1');
    expect(clicks[0]?.download).toBe('plan.pdf');
    expect(clicks[0]?.rel).toBe('noopener noreferrer');
    expect(bridge.invoke).not.toHaveBeenCalled();
  });

  it('Download_InTheDesktopApp_GoesToTheSystemBrowserThroughTheOpenerAndNeverNavigatesTheWindow', async () => {
    bridge.desktop = true;
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click');

    await startDownload('https://store.example.test/b/k?sig=1', 'plan.pdf');

    expect(bridge.invoke).toHaveBeenCalledExactlyOnceWith('plugin:opener|open_url', {
      url: 'https://store.example.test/b/k?sig=1',
    });
    expect(click).not.toHaveBeenCalled();
  });

  it.each([true, false])('Download_OfAnUnsafeAddress_IsRefusedEverywhere_desktop%s', async (desktop) => {
    bridge.desktop = desktop;
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click');

    await expect(startDownload('javascript:alert(1)', 'x')).rejects.toThrow();
    await expect(startDownload('http://store.example.test/k', 'x')).rejects.toThrow();

    expect(bridge.invoke).not.toHaveBeenCalled();
    expect(click).not.toHaveBeenCalled();
  });
});
