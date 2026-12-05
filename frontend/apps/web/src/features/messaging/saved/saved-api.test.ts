import { afterEach, describe, expect, it, vi } from 'vitest';
import { createMessagingApi } from '../api';

afterEach(() => {
  vi.restoreAllMocks();
});

const base = 'https://cell.example.test/api/v1/orgs/o';
const api = () => {
  const saved = createMessagingApi('https://cell.example.test', () => Promise.resolve('token')).saved;
  if (!saved) throw new Error('the cell API has no saved calls');
  return saved;
};

describe('createSavedApi', () => {
  it('List_ForATab_AsksWithTheTabAndCursorAndReadsTheMessages', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      Response.json({
        items: [
          {
            conversationId: 'c1',
            threadId: 't1',
            savedAt: '2026-12-01T10:00:00Z',
            remindAt: '2026-12-09T09:00:00Z',
            message: {
              id: 'm1',
              seq: 3,
              clientMessageId: 'x',
              authorAccountId: 'a1',
              text: 'hello',
              createdAt: '2026-12-01T09:00:00Z',
              saved: { remindAt: '2026-12-09T09:00:00Z' },
            },
          },
        ],
        next: 'n2',
        epoch: 'e1',
      }),
    );

    const page = await api().list('o', 'reminders', 'cursor 1');

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/saved?tab=reminders&limit=50&after=cursor+1`);
    expect(page.next).toBe('n2');
    expect(page.items[0]).toMatchObject({
      conversationId: 'c1',
      threadId: 't1',
      remindAt: '2026-12-09T09:00:00Z',
      message: { id: 'm1', text: 'hello', saved: { remindAt: '2026-12-09T09:00:00Z' } },
    });
  });

  it('Save_WithoutAReminder_SendsAnEmptyBodyThatKeepsIt', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue(Response.json({ messageId: 'm/1' }));

    await api().save('o', 'm/1');

    expect(fetchSpy.mock.calls[0]?.[0]).toBe(`${base}/saved/m%2F1`);
    expect(fetchSpy.mock.calls[0]?.[1]?.method).toBe('PUT');
    expect(fetchSpy.mock.calls[0]?.[1]?.body).toBe('{}');
  });

  it('Save_WithATimeOrNull_SendsItAsIs', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() => Promise.resolve(Response.json({})));

    await api().save('o', 'm1', '2026-12-09T09:00:00Z');
    await api().save('o', 'm1', null);

    expect(fetchSpy.mock.calls.map((call) => call[1]?.body)).toEqual([
      '{"remindAt":"2026-12-09T09:00:00Z"}',
      '{"remindAt":null}',
    ]);
  });

  it('Unsave_SendsDeleteToTheSavedRoute', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() => Promise.resolve(new Response(null, { status: 204 })));

    await api().unsave('o', 'm1');

    expect([fetchSpy.mock.calls[0]?.[0], fetchSpy.mock.calls[0]?.[1]?.method]).toEqual([
      `${base}/saved/m1`,
      'DELETE',
    ]);
  });
});
