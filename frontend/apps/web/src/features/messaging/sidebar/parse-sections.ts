import type { SidebarSection } from './types';

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

const MAX_STORED_SECTIONS = 52;

/** Sections read back from the device cache (unchecked data): anything that does not have the shape is dropped. */
export function parseSections(value: unknown): SidebarSection[] | undefined {
  if (!Array.isArray(value)) return undefined;
  const sections: SidebarSection[] = [];
  for (const item of value.slice(0, MAX_STORED_SECTIONS) as unknown[]) {
    if (!isRecord(item)) continue;
    const { id, kind, name, position, collapsed, show, sort, maxItems } = item;
    if (typeof id !== 'string' || (kind !== 'custom' && kind !== 'channels' && kind !== 'dms')) continue;
    if (typeof position !== 'number' || !Number.isFinite(position) || typeof collapsed !== 'boolean')
      continue;
    if ((show !== 'all' && show !== 'unread') || (sort !== 'recent' && sort !== 'name')) continue;
    if (maxItems !== null && maxItems !== 5 && maxItems !== 10 && maxItems !== 15 && maxItems !== 20)
      continue;
    sections.push({
      id,
      kind,
      name: typeof name === 'string' ? name : null,
      position,
      collapsed,
      show,
      sort,
      maxItems,
    });
  }

  return sections.length === 0 ? undefined : sections;
}
