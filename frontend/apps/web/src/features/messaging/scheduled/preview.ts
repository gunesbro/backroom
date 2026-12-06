import { parseBlocks, type ReceivedItem, type ReceivedRun } from '../rich-text/blocks';
import type { ScheduledMessage } from './types';

const runsText = (runs: readonly ReceivedRun[]) =>
  runs.map((run) => (run.type === 'text' ? run.text : '')).join('');

/** The draft's content as one line of plain text for the list (the row cuts it with an ellipsis). */
export function previewOf(item: ScheduledMessage): string {
  const parsed = item.blocks === undefined ? null : parseBlocks(item.blocks);
  if (!parsed) return (item.text ?? '').replace(/\s+/g, ' ').trim();
  const lines: string[] = [];
  for (const block of parsed) {
    if (block.type === 'paragraph' || block.type === 'quote' || block.type === 'code_block') {
      lines.push(runsText(block.children));
    } else {
      for (const entry of block.children as ReceivedItem[]) lines.push(runsText(entry.children));
    }
  }

  return lines.join(' ').replace(/\s+/g, ' ').trim();
}
