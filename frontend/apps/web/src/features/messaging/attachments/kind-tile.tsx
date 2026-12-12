import { extensionLabel } from './format';

/** The square of a file card (docs/design: Main): the extension in capitals, tinted by the kind. Decoration only. */
export function KindTile({ name, kind }: { name: string; kind: string }) {
  return (
    <span className={`bm-file__tile bm-file__tile--${kind}`} aria-hidden="true">
      {extensionLabel(name)}
    </span>
  );
}
