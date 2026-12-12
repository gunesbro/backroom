import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import axe from 'axe-core';
import type { LexicalEditor } from 'lexical';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from '../composer';
import { blocksToText, type Block } from '../rich-text/blocks';
import { $readBlocks, $writeBlocks } from '../rich-text/lexical-blocks';
import type { FilesApi } from './types';

vi.mock('@/config', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/config')>();
  return { config: { ...original.config, richTextEnabled: true } };
});

type WithEditor = HTMLElement & { __lexicalEditor?: LexicalEditor };

function fakeFiles() {
  let next = 0;
  return {
    start: vi.fn(() =>
      Promise.resolve({
        fileId: `file-${String(++next)}`,
        uploadUrl: 'https://store.example.test/bucket/key?sig=1',
        method: 'PUT',
        headers: {},
        expiresAt: '2026-12-11T10:15:00Z',
      }),
    ),
    put: vi.fn(() => Promise.resolve()),
    complete: vi.fn((_org: string, fileId: string) =>
      Promise.resolve({ id: fileId, status: 'ready' as const, kind: 'document', size: 5, name: 'x' }),
    ),
    downloadUrl: vi.fn(),
    remove: vi.fn(() => Promise.resolve()),
  } satisfies FilesApi;
}

const para = (text: string, marks?: { type: 'bold' }[]): Block => ({
  type: 'paragraph',
  children: [{ type: 'text', text, ...(marks ? { marks } : {}) }],
});
const list = (...items: string[]): Block => ({
  type: 'bulleted_list',
  children: items.map((text) => ({
    type: 'list_item' as const,
    children: [{ type: 'text' as const, text }],
  })),
});

async function setup(files: FilesApi | null = fakeFiles()) {
  const api = files as ReturnType<typeof fakeFiles>;
  const onSend = vi.fn();
  const view = render(
    <LocaleProvider>
      <Composer
        channelName="general"
        onSend={onSend}
        {...(files ? { attachments: { api: files, orgId: 'org-1', conversationId: 'c-1' } } : {})}
      />
    </LocaleProvider>,
  );
  const input = await screen.findByRole<WithEditor>('textbox', { name: 'Message #general' });
  const editor = input.__lexicalEditor as LexicalEditor;
  const write = (blocks: Block[]) => {
    act(() => {
      editor.update(
        () => {
          $writeBlocks(blocks);
        },
        { discrete: true },
      );
    });
  };
  return { ...view, onSend, input, editor, write, blocks: () => editor.read($readBlocks), api };
}

beforeAll(async () => {
  await import('./../rich-text/rich-field');
});
afterEach(cleanup);

const big = 'y'.repeat(4000);
const offer = () => screen.findByRole('button', { name: 'Attach as .txt file' });

describe('Rich composer long text', () => {
  it('SendAsFile_RichText_UploadsTheServersPlainTextOfTheBlocks', async () => {
    const { write, api, onSend } = await setup();
    const blocks = [para('Heading line'), list('one', 'two'), para(big)];
    write(blocks);
    fireEvent.click(await offer());

    await waitFor(() => {
      expect(api.put).toHaveBeenCalled();
    });
    const sent = (api.put.mock.calls[0] as unknown as [unknown, Blob])[1];
    expect(await sent.text()).toBe(`Heading line\n- one\n- two\n${big}`);
    expect(blocksToText(blocks)).not.toBe(await sent.text());
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    expect(onSend).toHaveBeenCalledTimes(1);
    const [text, sentBlocks, files] = onSend.mock.calls[0] as [string, Block[], unknown[]];
    expect(text).toBe('');
    expect(sentBlocks).toEqual([]);
    expect(files).toHaveLength(1);
  });

  it('Offer_WithFormatting_SaysTheFileKeepsPlainTextOnly', async () => {
    const { write } = await setup();
    write([para('bold start', [{ type: 'bold' }]), para(big)]);
    await offer();
    expect(
      screen.getByRole('group', { name: /bold, italic and strikethrough are not kept/ }),
    ).toBeInTheDocument();
  });

  it('SendAsFile_LinksQuotesAndCode_AreWrittenInTheFile', async () => {
    const { write, api } = await setup();
    write([
      {
        type: 'paragraph',
        children: [
          { type: 'text', text: 'docs', marks: [{ type: 'link', href: 'https://example.test/docs' }] },
          { type: 'text', text: ' ' },
          {
            type: 'text',
            text: 'https://example.test',
            marks: [{ type: 'link', href: 'https://example.test/' }],
          },
        ],
      },
      { type: 'quote', children: [{ type: 'text', text: 'quoted' }] },
      { type: 'code_block', children: [{ type: 'text', text: 'x = 1' }] },
      para(big),
    ]);
    fireEvent.click(await offer());
    await waitFor(() => {
      expect(api.put).toHaveBeenCalled();
    });
    const sent = (api.put.mock.calls[0] as unknown as [unknown, Blob])[1];
    expect(await sent.text()).toBe(
      `docs (https://example.test/docs) https://example.test\n> quoted\n\`\`\`\nx = 1\n\`\`\`\n${big}`,
    );
    // Nothing the file cannot keep: the offer does not warn about styles.
    expect(screen.queryByText(/are not kept/)).toBeNull();
  });

  it('SendAsFile_NameComesFromTheVisibleText_NotFromMarkersOrLinkAddresses', async () => {
    const { write, api } = await setup();
    write([
      {
        type: 'paragraph',
        children: [
          {
            type: 'text',
            text: 'Read',
            marks: [{ type: 'link', href: 'https://example.test/?token=SECRET' }],
          },
          { type: 'text', text: ' this first' },
        ],
      },
      list('item'),
      para(big),
    ]);
    fireEvent.click(await offer());
    await waitFor(() => {
      expect(api.start).toHaveBeenCalled();
    });
    const [, input] = api.start.mock.calls[0] as unknown as [string, { name: string }];
    expect(input.name).toBe('Read this first item.txt');
  });

  it('Offer_WithPlainParagraphs_DoesNotMentionFormatting', async () => {
    const { write } = await setup();
    write([para(`${big}z`)]);
    await offer();
    expect(screen.queryByText(/bold, italic and strikethrough are not kept/)).toBeNull();
  });

  it('Undo_RichText_PutsTheBlocksBackWithTheirFormatting', async () => {
    const { write, blocks } = await setup();
    const original = [para('bold start', [{ type: 'bold' }]), list('a', 'b'), para(big)];
    write(original);
    fireEvent.click(await offer());
    await screen.findByText(/Ready/);
    expect(blocks()).toEqual([]);

    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));
    await waitFor(() => {
      expect(blocks()).toEqual(original);
    });
    expect(await offer()).toBeInTheDocument();
  });

  it('Undo_AfterAShortMessage_KeepsBothBlocksLists', async () => {
    const { write, blocks } = await setup();
    const original = [para(`${big}!`)];
    write(original);
    fireEvent.click(await offer());
    await screen.findByText(/Ready/);
    write([para('short note')]);
    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));
    await waitFor(() => {
      expect(blocks()).toEqual([...original, para('short note')]);
    });
  });

  it('Offer_WithoutAttachments_IsNotShown', async () => {
    const { write } = await setup(null);
    write([para(`${big}!`)]);
    await waitFor(() => {
      expect(screen.getByText(/characters over the limit/)).toBeInTheDocument();
    });
    expect(screen.queryByRole('button', { name: 'Attach as .txt file' })).toBeNull();
  });

  it('Offer_RichComposer_HasNoAxeViolations', async () => {
    const { write, container } = await setup();
    write([para('bold start', [{ type: 'bold' }]), para(big)]);
    await offer();
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);
  });
});
