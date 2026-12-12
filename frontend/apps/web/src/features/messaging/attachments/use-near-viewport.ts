import { useEffect, useState, type RefObject } from 'react';

/** A picture is asked for when it comes within this distance of the edge of the scrolling area it is in. */
const MARGIN = '120px';

type Watch = (visible: boolean) => void;
// One observer per scrolling area (a nested list is its own root, so the margin applies to it, not to the page).
const observers = new WeakMap<Element, IntersectionObserver>();
let pageObserver: IntersectionObserver | undefined;
const watches = new WeakMap<Element, Watch>();

function makeObserver(root: Element | null): IntersectionObserver {
  return new IntersectionObserver(
    (changes) => {
      for (const change of changes) watches.get(change.target)?.(change.isIntersecting);
    },
    { root, rootMargin: MARGIN },
  );
}

function observerFor(root: Element | null): IntersectionObserver {
  if (root === null) {
    pageObserver ??= makeObserver(null);
    return pageObserver;
  }
  let observer = observers.get(root);
  if (!observer) {
    observer = makeObserver(root);
    observers.set(root, observer);
  }
  return observer;
}

/** The nearest ancestor that scrolls vertically, or null for the page. */
export function scrollParent(element: Element): Element | null {
  for (let parent = element.parentElement; parent; parent = parent.parentElement) {
    const { overflowY } = getComputedStyle(parent);
    if (overflowY === 'auto' || overflowY === 'scroll' || overflowY === 'overlay') return parent;
  }
  return null;
}

/**
 * True once the element has come near the edge of its scrolling area (and stays true): the thumbnail's address is
 * asked for then, not before. Without `IntersectionObserver` (a test, an old engine) the element counts as near at once.
 */
export function useNearViewport(ref: RefObject<Element | null>): boolean {
  const [near, setNear] = useState(typeof IntersectionObserver === 'undefined');
  useEffect(() => {
    const element = ref.current;
    if (near || !element) return;
    const watch = observerFor(scrollParent(element));
    watches.set(element, (visible) => {
      if (!visible) return;
      setNear(true);
      watch.unobserve(element);
      watches.delete(element);
    });
    watch.observe(element);
    return () => {
      watch.unobserve(element);
      watches.delete(element);
    };
  }, [ref, near]);
  return near;
}
