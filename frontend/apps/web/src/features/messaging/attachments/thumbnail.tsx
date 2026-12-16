import { useEffect, useRef, useState, type ReactNode } from 'react';
import { peekThumbnailUrl, RETRY_DELAYS_MS, thumbnailUrl, type ThumbnailSize } from './thumbnail-cache';
import { useNearViewport } from './use-near-viewport';
import type { FilesApi } from './types';
import './attachments.css';

/**
 * The thumbnail of an image file (64 pixels in lists, 360 in messages), never the original. It sits in a box of a fixed
 * size, so nothing moves when the picture arrives. The signed address is asked for only once the box is near the edge
 * of its scrolling area, and the request is dropped if the box is gone before its turn (scrolled past and recycled).
 * A temporary failure is tried again twice; if the picture fails to load (the address lapsed) one fresh address is
 * tried; then `fallback` (the file's icon) stays. `label` is the picture's alternative text: empty when the row next to
 * it already names the file.
 */
export function Thumbnail({
  api,
  accountId,
  orgId,
  fileId,
  size,
  label,
  fallback,
}: {
  api: FilesApi;
  /** Whose signed addresses these are: they are kept apart by account. */
  accountId: string;
  orgId: string;
  fileId: string;
  size: ThumbnailSize;
  label: string;
  fallback: ReactNode;
}) {
  const box = useRef<HTMLSpanElement>(null);
  const near = useNearViewport(box);
  const [url, setUrl] = useState(() => peekThumbnailUrl(accountId, orgId, fileId, size));
  const [failed, setFailed] = useState(false);
  // Counts the retries after temporary failures; bumping `attempt` asks again.
  const [attempt, setAttempt] = useState(0);
  const retried = useRef(false);
  useEffect(() => {
    if (!near || url !== undefined || failed) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    thumbnailUrl(api, accountId, orgId, fileId, size, { signal: controller.signal }).then(
      (answer) => {
        if (answer === undefined) setFailed(true);
        else setUrl(answer);
      },
      () => {
        if (controller.signal.aborted) return;
        const delay = RETRY_DELAYS_MS[attempt];
        if (delay === undefined) {
          setFailed(true);
          return;
        }
        timer = setTimeout(() => {
          setAttempt(attempt + 1);
        }, delay);
      },
    );
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [near, url, failed, attempt, api, accountId, orgId, fileId, size]);

  const onError = () => {
    if (retried.current) {
      setFailed(true);
      return;
    }
    retried.current = true;
    thumbnailUrl(api, accountId, orgId, fileId, size, { fresh: true }).then(
      (answer) => {
        if (answer === undefined) setFailed(true);
        else setUrl(answer);
      },
      () => {
        setFailed(true);
      },
    );
  };

  return (
    <span ref={box} className={`bm-thumb bm-thumb--${String(size)}`}>
      {url !== undefined && !failed ? (
        <img
          className="bm-thumb__image"
          src={url}
          alt={label}
          loading="lazy"
          decoding="async"
          referrerPolicy="no-referrer"
          draggable={false}
          onError={onError}
        />
      ) : (
        fallback
      )}
    </span>
  );
}
