import { describe, expect, it } from 'vitest';
import type { Forward, Message } from './api';
import { canForward } from './can-forward';

const message = (extra: Partial<Message> = {}): Message => ({
  id: 'm-1',
  seq: 1,
  clientMessageId: 'c-1',
  authorAccountId: 'a-1',
  text: 'hello',
  createdAt: '2026-11-22T10:00:00Z',
  ...extra,
});
const forward = (extra: Partial<Forward> = {}): Forward => ({
  source: { kind: 'public_channel', name: 'random' },
  deleted: false,
  originalMessageId: 'o-1',
  originalConversationId: 'c-9',
  ...extra,
});

describe('canForward', () => {
  it.each([undefined, 'text', 'thread_broadcast'])('CanForward_OnAPlainMessageOfKind%s_IsTrue', (kind) => {
    expect(canForward(message({ kind }))).toBe(true);
  });

  it('CanForward_OnAPollOrATombstone_IsFalse', () => {
    expect(canForward(message({ kind: 'poll' }))).toBe(false);
    expect(canForward(message({ deletedAt: '2026-11-22T11:00:00Z' }))).toBe(false);
  });

  it('CanForward_OnACopyTheReaderCanRead_IsTrue', () => {
    expect(canForward(message({ forward: forward() }))).toBe(true);
  });

  it('CanForward_OnACopyWithoutALink_IsFalse', () => {
    // The reader cannot read the original, so the server would refuse with "not found".
    expect(canForward(message({ forward: forward({ originalMessageId: undefined }) }))).toBe(false);
  });

  it('CanForward_OnACopyWhoseOriginalWasDeleted_IsFalse', () => {
    expect(canForward(message({ forward: forward({ deleted: true }) }))).toBe(false);
  });
});
