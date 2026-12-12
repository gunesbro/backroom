import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cleanup, render, screen, within } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import type { Message, MessagingApi } from '../api';
import { PinsPanel } from '../pins-panel';
import { SavedView } from '../saved/saved-view';
import type { SavedApi } from '../saved/types';
import { translate } from '@backroom/i18n';
import { attachmentMessages, type AttachmentKey } from './attachments-messages';
import { summarizeFiles, textOrFiles } from './file-summary';
import type { Attachment } from './types';

const flags = vi.hoisted(() => ({ attachments: true }));

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return {
    config: {
      ...original.config,
      savedEnabled: true,
      get attachmentsEnabled() {
        return flags.attachments;
      },
    },
  };
});

const file = (name: string): Attachment => ({
  fileId: `f-${name}`,
  name,
  size: 10,
  kind: 'document',
  hasThumbnail: false,
});
const en = (key: AttachmentKey, values?: Record<string, string | number>) =>
  translate(attachmentMessages, 'en', key, values);

const filesOnly = (files: Attachment[], extra: Partial<Message> = {}): Message => ({
  id: 'm-1',
  seq: 1,
  clientMessageId: 'c-1',
  authorAccountId: 'a-veli',
  text: '',
  createdAt: '2026-12-01T09:00:00Z',
  attachments: files,
  pinned: { accountId: 'a-veli', at: '2026-12-01T09:30:00Z' } as never,
  ...extra,
});

beforeAll(() => {
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 100 },
    offsetWidth: { configurable: true, get: () => 600 },
    clientWidth: { configurable: true, get: () => 600 },
    clientHeight: { configurable: true, get: () => 400 },
  });
});
beforeEach(() => {
  flags.attachments = true;
});
afterEach(cleanup);

describe('summarizeFiles and textOrFiles', () => {
  it('Summary_OfOneFile_IsItsName', () => {
    expect(summarizeFiles([file('a.pdf')], en)).toBe('a.pdf');
  });

  it('Summary_OfSeveralFiles_NamesTheFirstAndCountsTheRest', () => {
    expect(summarizeFiles([file('a.pdf'), file('b.png'), file('c.zip')], en)).toBe('a.pdf and 2 more');
    expect(translate(attachmentMessages, 'tr', 'fileOnlyMore', { name: 'a.pdf', count: 2 })).toBe(
      'a.pdf ve 2 dosya daha',
    );
  });

  it('Summary_OfNoFiles_IsEmpty', () => {
    expect(summarizeFiles([], en)).toBe('');
    expect(summarizeFiles(undefined, en)).toBe('');
  });

  it('TextOrFiles_WhenTheMessageHasText_KeepsTheText', () => {
    expect(textOrFiles({ text: 'hi', attachments: [file('a.pdf')] }, 'hi', en)).toBe('hi');
  });

  it('TextOrFiles_WhenFlagIsOff_StaysEmpty', () => {
    flags.attachments = false;
    expect(textOrFiles({ text: '', attachments: [file('a.pdf')] }, '', en)).toBe('');
  });
});

describe('Lists show the files of a message that has no text', () => {
  it('SavedView_ShowsTheFileNameInsteadOfAnEmptyLine', async () => {
    const saved = {
      list: vi.fn(() =>
        Promise.resolve({
          items: [
            {
              conversationId: 'c-general',
              savedAt: '2026-12-01T10:00:00Z',
              message: filesOnly([file('plan.pdf'), file('b.png')], { saved: {} }),
            },
          ],
          next: null,
          epoch: 'e1',
        }),
      ),
      save: vi.fn(),
      unsave: vi.fn(),
    } as unknown as SavedApi;
    render(
      <LocaleProvider locale="en">
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <SavedView
            api={{ saved } as unknown as MessagingApi}
            orgId="org-1"
            conversation={() => ({ id: 'c-general', name: 'general', createdAt: '2026-11-20T09:00:00Z' })}
            titleOf={(conversation) => conversation.name}
            authorName={() => 'Veli Yilmaz'}
            locale="en"
            onOpen={vi.fn()}
          />
        </QueryClientProvider>
      </LocaleProvider>,
    );

    expect(await screen.findByTitle('Go to message')).toHaveTextContent('plan.pdf and 1 more');
  });

  it('PinsPanel_ShowsTheFileNameInsteadOfAnEmptyLine', async () => {
    const listPins = vi.fn(() => Promise.resolve({ messages: [filesOnly([file('plan.pdf')])], next: null }));
    render(
      <LocaleProvider locale="tr">
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <PinsPanel
            api={{ listPins } as unknown as MessagingApi}
            orgId="org-1"
            conversationId="c-general"
            nameOf={() => 'Veli Yilmaz'}
            locale="tr"
            onGoTo={vi.fn()}
            onUnpin={undefined}
            onClose={vi.fn()}
          />
        </QueryClientProvider>
      </LocaleProvider>,
    );

    const items = await screen.findAllByRole('listitem');
    expect(within(items[0] as HTMLElement).getByText('plan.pdf')).toBeInTheDocument();
  });
});
