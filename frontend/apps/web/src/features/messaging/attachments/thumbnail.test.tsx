import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { clearThumbnailUrls, RETRY_DELAYS_MS } from './thumbnail-cache';
import { Thumbnail } from './thumbnail';
import type { FilesApi } from './types';

type Ask = NonNullable<FilesApi['thumbnailUrl']>;

const answer = (n: number) => ({
  url: `https://store.example.test/t/f1?sig=${String(n)}`,
  expiresAt: new Date(Date.now() + 60_000).toISOString(),
});

/** An IntersectionObserver the test drives: nothing is near until `show()` is called. */
class FakeObserver {
  // The component keeps one shared observer for the whole page, so the first one made serves every test.
  static instances: FakeObserver[] = [];
  private readonly targets = new Set<Element>();
  constructor(private readonly callback: IntersectionObserverCallback) {
    FakeObserver.instances.push(this);
  }
  observe = (element: Element) => {
    this.targets.add(element);
  };
  unobserve = (element: Element) => {
    this.targets.delete(element);
  };
  disconnect = () => undefined;
  show() {
    this.callback(
      [...this.targets].map((target) => ({ target, isIntersecting: true }) as IntersectionObserverEntry),
      this as unknown as IntersectionObserver,
    );
  }
}

const apiOf = (ask: Ask) => ({ thumbnailUrl: ask }) as unknown as FilesApi;

beforeEach(() => {
  clearThumbnailUrls();
  vi.stubGlobal('IntersectionObserver', FakeObserver);
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const show = () => {
  act(() => {
    for (const observer of FakeObserver.instances) observer.show();
  });
};

describe('Thumbnail', () => {
  it('Thumbnail_BeforeItIsNearTheViewport_AsksForNothingAndShowsTheIcon', () => {
    const ask = vi.fn<Ask>(() => Promise.resolve(answer(1)));

    render(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={64}
        label=""
        fallback={<i>icon</i>}
      />,
    );

    expect(ask).not.toHaveBeenCalled();
    expect(screen.getByText('icon')).toBeInTheDocument();
  });

  it('Thumbnail_WhenNear_ShowsTheLazyPictureWithItsLabelAndNoReferrer', async () => {
    const ask = vi.fn<Ask>(() => Promise.resolve(answer(1)));
    render(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={360}
        label="Preview of a.png"
        fallback={<i>icon</i>}
      />,
    );

    show();

    const image = await screen.findByRole('img', { name: 'Preview of a.png' });
    expect(image).toHaveAttribute('src', answer(1).url);
    expect(image).toHaveAttribute('loading', 'lazy');
    expect(image).toHaveAttribute('referrerpolicy', 'no-referrer');
    expect(ask).toHaveBeenCalledWith('o', 'f1', 360, expect.any(AbortSignal));
  });

  it('Thumbnail_WhenThePictureFails_TriesOneFreshAddressThenKeepsTheIcon', async () => {
    let count = 0;
    const ask = vi.fn<Ask>(() => Promise.resolve(answer(++count)));
    render(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={64}
        label=""
        fallback={<i>icon</i>}
      />,
    );
    show();
    const first = await screen.findByRole('presentation');

    fireEvent.error(first);
    await waitFor(() => {
      expect(screen.getByRole('presentation')).toHaveAttribute('src', answer(2).url);
    });
    fireEvent.error(screen.getByRole('presentation'));

    expect(await screen.findByText('icon')).toBeInTheDocument();
    expect(screen.queryByRole('presentation')).toBeNull();
    expect(ask).toHaveBeenCalledTimes(2);
  });

  it('Thumbnail_WhenTheFileHasNone_KeepsTheIcon', async () => {
    const ask = vi.fn<Ask>(() => Promise.resolve(undefined));
    render(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={64}
        label=""
        fallback={<i>icon</i>}
      />,
    );

    show();

    await waitFor(() => {
      expect(ask).toHaveBeenCalledOnce();
    });
    expect(screen.getByText('icon')).toBeInTheDocument();
  });

  it('Thumbnail_WhenRendersAgain_DoesNotAskAgain', async () => {
    const ask = vi.fn<Ask>(() => Promise.resolve(answer(1)));
    const view = render(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={64}
        label=""
        fallback={<i>icon</i>}
      />,
    );
    show();
    await screen.findByRole('presentation');

    view.rerender(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={64}
        label=""
        fallback={<i>icon</i>}
      />,
    );

    expect(ask).toHaveBeenCalledOnce();
  });

  it('Thumbnail_WhenTheRequestFailsForAWhile_TriesAgainTwiceThenKeepsTheIcon', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const ask = vi.fn<Ask>(() => Promise.reject(new Error('offline')));
    render(
      <Thumbnail
        api={apiOf(ask)}
        accountId="a"
        orgId="o"
        fileId="f1"
        size={64}
        label=""
        fallback={<i>icon</i>}
      />,
    );
    show();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0);
    });
    expect(ask).toHaveBeenCalledTimes(1);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(RETRY_DELAYS_MS[0] ?? 0);
    });
    expect(ask).toHaveBeenCalledTimes(2);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(RETRY_DELAYS_MS[1] ?? 0);
    });
    expect(ask).toHaveBeenCalledTimes(3);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(60_000);
    });
    expect(ask).toHaveBeenCalledTimes(3);
    expect(screen.getByText('icon')).toBeInTheDocument();
    vi.useRealTimers();
  });

  it('Thumbnail_WhenItLeavesBeforeItsTurn_DropsItsQueuedRequest', async () => {
    const holders: (() => void)[] = [];
    const ask = vi.fn<Ask>(
      () =>
        new Promise((resolve) => {
          holders.push(() => {
            resolve(answer(1));
          });
        }),
    );
    const api = apiOf(ask);
    const first = Array.from({ length: 4 }, (_, index) => (
      <Thumbnail
        key={index}
        api={api}
        accountId="a"
        orgId="o"
        fileId={`b${String(index)}`}
        size={64}
        label=""
        fallback={<i>icon</i>}
      />
    ));
    const view = render(
      <>
        {first}
        <Thumbnail
          api={api}
          accountId="a"
          orgId="o"
          fileId="late"
          size={64}
          label=""
          fallback={<i>icon</i>}
        />
      </>,
    );
    show();
    await act(async () => {
      await Promise.resolve();
    });
    expect(ask).toHaveBeenCalledTimes(4);

    view.unmount();
    for (const release of holders.splice(0)) release();
    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
    });

    expect(ask).toHaveBeenCalledTimes(4);
  });
});
