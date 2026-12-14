import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/http';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from '../composer';
import type { FilesApi, StartedUpload } from './types';

const started = (fileId: string): StartedUpload => ({
  fileId,
  uploadUrl: 'https://store.example.test/bucket/key?sig=1',
  method: 'PUT',
  headers: { 'Content-Type': 'text/plain' },
  expiresAt: '2026-12-11T10:15:00Z',
});

function fakeFiles(overrides: Partial<FilesApi> = {}) {
  let next = 0;
  const base = {
    start: vi.fn(() => Promise.resolve(started(`file-${String(++next)}`))),
    put: vi.fn(() => Promise.resolve()),
    complete: vi.fn((_org: string, fileId: string) =>
      Promise.resolve({ id: fileId, status: 'ready' as const, kind: 'document', size: 5, name: 'x' }),
    ),
    downloadUrl: vi.fn(),
    remove: vi.fn(() => Promise.resolve()),
  } satisfies FilesApi;
  // The mocks stay typed for the calls the tests read; an override replaces one of them.
  return { ...base, ...overrides } as typeof base;
}

const LIMIT = 4000;
const longText = (extra = 1) => `Quarterly plan ${'x'.repeat(LIMIT)}`.slice(0, LIMIT + extra);

function renderComposer(
  api: FilesApi | undefined,
  locale: 'en' | 'tr' = 'en',
  extra: Partial<React.ComponentProps<typeof Composer>> = {},
) {
  const onSend = vi.fn();
  const view = render(
    <LocaleProvider locale={locale}>
      <Composer
        channelName="general"
        onSend={onSend}
        {...(api ? { attachments: { api, orgId: 'org-1', conversationId: 'c-1' } } : {})}
        {...extra}
      />
    </LocaleProvider>,
  );
  return { onSend, ...view };
}

const field = (name = 'Message #general') => screen.getByRole<HTMLTextAreaElement>('textbox', { name });
const type = (value: string, name?: string) => {
  fireEvent.change(field(name), { target: { value } });
};
const offerButton = () => screen.queryByRole('button', { name: 'Attach as .txt file' });

afterEach(cleanup);

describe('Composer long text', () => {
  it('Offer_AtTheLimit_IsNotShownAndOneOverIsShownAtOnce', () => {
    renderComposer(fakeFiles());
    type(longText(0));
    expect(offerButton()).toBeNull();
    type(longText(1));
    expect(offerButton()).toBeInTheDocument();
  });

  it('Offer_OneOverTheLimit_IsShown', async () => {
    renderComposer(fakeFiles());
    type(longText());
    expect(await screen.findByRole('button', { name: 'Attach as .txt file' })).toBeInTheDocument();
    expect(screen.getByRole('group', { name: /over 4,000 characters/ })).toBeInTheDocument();
  });

  it('Offer_CountsTheNormalizedText_NotTheRawOne', () => {
    renderComposer(fakeFiles());
    // Trailing blanks and CRLF are not counted the way the limit counts them.
    type(`${'a'.repeat(LIMIT - 1)}\r\n      `);
    expect(offerButton()).toBeNull();
  });

  it('Offer_WithoutAttachments_IsNotShownAndTodaysBehaviourStays', () => {
    renderComposer(undefined);
    type(longText());
    expect(offerButton()).toBeNull();
    expect(screen.getByText(/1 characters over the limit/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
  });

  it('Offer_IsAnnouncedOnceNotOnEveryKeystroke', async () => {
    renderComposer(fakeFiles());
    type(longText());
    await screen.findByRole('button', { name: 'Attach as .txt file' });
    const statuses = () =>
      screen.getAllByRole('status').filter((node) => /over 4,000 characters/.test(node.textContent));
    expect(statuses()).toHaveLength(1);
    const before = statuses()[0]?.textContent;
    type(`${longText()}more`);
    type(`${longText()}more and more`);
    expect(statuses()[0]?.textContent).toBe(before);
  });

  it('SendAsFile_UploadsTheTextAsATxtFileNamedAfterItsFirstWords', async () => {
    const api = fakeFiles();
    renderComposer(api);
    const text = longText();
    type(text);
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));

    await waitFor(() => {
      expect(api.start).toHaveBeenCalledTimes(1);
    });
    const [, input] = api.start.mock.calls[0] as unknown as [string, Record<string, unknown>];
    expect(input).toMatchObject({
      conversationId: 'c-1',
      contentType: 'text/plain',
      size: new TextEncoder().encode(text).length,
    });
    // The cut falls inside the long word: the name ends on the words before it.
    expect(input.name).toBe('Quarterly plan.txt');
    const putFile = (api.put.mock.calls[0] as unknown as [unknown, Blob])[1];
    expect(await putFile.text()).toBe(text);

    // The field is empty for a short message and keeps the keyboard.
    expect(field().value).toBe('');
    expect(field()).toHaveFocus();
    expect(await screen.findByRole('button', { name: 'Put the text back' })).toBeInTheDocument();
    expect(offerButton()).toBeNull();
  });

  it('SendAsFile_WithAShortMessage_SendsTheMessageAndTheFile', async () => {
    const api = fakeFiles();
    const { onSend } = renderComposer(api);
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    type('The report, as promised');
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));

    expect(onSend).toHaveBeenCalledTimes(1);
    const [text, , files] = onSend.mock.calls[0] as [string, unknown, { name: string }[]];
    expect(text).toBe('The report, as promised');
    expect(files).toHaveLength(1);
    expect(files[0]?.name.endsWith('.txt')).toBe(true);
    // Sent: nothing is put back afterwards.
    expect(screen.queryByRole('button', { name: 'Put the text back' })).toBeNull();
    expect(field().value).toBe('');
  });

  it('SendAsFile_WithoutAMessage_SendsTheFileAlone', async () => {
    const api = fakeFiles();
    const { onSend } = renderComposer(api);
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    expect(onSend).toHaveBeenCalledTimes(1);
    expect((onSend.mock.calls[0] as [string])[0]).toBe('');
  });

  it('Undo_PutsTheExactTextBackAndDeletesTheUploadedFile', async () => {
    const api = fakeFiles();
    renderComposer(api);
    const text = `  ${longText(50)}`;
    type(text);
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));

    await waitFor(() => {
      expect(field().value).toBe(text);
    });
    expect(field()).toHaveFocus();
    expect(api.remove).toHaveBeenCalledWith('org-1', 'file-1');
    expect(screen.queryByRole('button', { name: 'Put the text back' })).toBeNull();
    // Over the limit again, so the offer is back, and the status says the text is back.
    expect(await screen.findByRole('button', { name: 'Attach as .txt file' })).toBeInTheDocument();
    expect(
      screen
        .getAllByRole('status')
        .some((node) => node.textContent === 'The text is back in the message box.'),
    ).toBe(true);
  });

  it('Undo_AnnouncesThatTheTextIsBack', async () => {
    renderComposer(fakeFiles());
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));
    await waitFor(() => {
      expect(field().value).not.toBe('');
    });
    expect(field().value.length).toBeGreaterThan(LIMIT);
    expect(screen.getAllByRole('status').map((node) => node.textContent)).toContain(
      'The text is back in the message box.',
    );
    // Typing on makes the offer the news again.
    type(`${field().value}!`);
    expect(screen.getAllByRole('status').map((node) => node.textContent)).not.toContain(
      'The text is back in the message box.',
    );
  });

  it('Undo_AfterAShortMessageWasTyped_KeepsBothTheTextAndTheMessage', async () => {
    renderComposer(fakeFiles());
    const text = longText(20);
    type(text);
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    type('short note');
    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));
    await waitFor(() => {
      expect(field().value).toBe(`${text}\n\nshort note`);
    });
  });

  it('RemovingTheFileInTheTray_PutsTheTextBack', async () => {
    const api = fakeFiles();
    renderComposer(api);
    const text = longText(10);
    type(text);
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: /^Remove / }));
    await waitFor(() => {
      expect(field().value).toBe(text);
    });
    expect(api.remove).toHaveBeenCalledTimes(1);
  });

  it('CancellingTheUpload_PutsTheTextBack', async () => {
    const api = fakeFiles({ put: vi.fn(() => new Promise<void>(() => undefined)) });
    renderComposer(api);
    const text = longText(10);
    type(text);
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    fireEvent.click(await screen.findByRole('button', { name: /^Cancel upload of / }));
    await waitFor(() => {
      expect(field().value).toBe(text);
    });
  });

  it('QuotaRefusal_KeepsTheTextSetAsideUntilTheFileIsRemoved', async () => {
    const api = fakeFiles({ start: vi.fn(() => Promise.reject(new ApiError(409, 'files.quota_exceeded'))) });
    renderComposer(api);
    const text = longText(10);
    type(text);
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));

    expect((await screen.findAllByText(/no storage space left/))[0]).toBeInTheDocument();
    expect(field().value).toBe('');
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled();
    // Both ways out keep the text: "Put the text back" ...
    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));
    await waitFor(() => {
      expect(field().value).toBe(text);
    });
  });

  it('FailedUpload_CanBeTriedAgainWithoutLosingTheSetAsideText', async () => {
    const put = vi
      .fn<FilesApi['put']>()
      .mockRejectedValueOnce(new ApiError(0, 'network'))
      .mockResolvedValue(undefined);
    const api = fakeFiles({ put });
    const { onSend } = renderComposer(api);
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Try again' }));
    await screen.findByText(/Ready/, undefined, { timeout: 5000 });
    expect(screen.getByRole('button', { name: 'Put the text back' })).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    expect(onSend).toHaveBeenCalledTimes(1);
  });

  it('Offer_WhenTheTrayIsFull_IsNotShownAndTheTextStays', async () => {
    const api = fakeFiles();
    renderComposer(api);
    const text = longText();
    type(text);
    // Ten files are in the tray: there is no room for the text file, so there is no offer at all.
    const input = document.querySelector<HTMLInputElement>('input[type="file"]');
    const files = Array.from(
      { length: 10 },
      (_, index) => new File(['x'], `f${String(index)}.txt`, { type: 'text/plain' }),
    );
    fireEvent.change(input as HTMLInputElement, { target: { files } });
    await waitFor(() => {
      expect(offerButton()).toBeNull();
    });
    expect(field().value).toBe(text);
  });

  it('SendAsFile_DoubleClick_AttachesTheTextOnce', async () => {
    const api = fakeFiles();
    renderComposer(api);
    type(longText());
    const button = await screen.findByRole('button', { name: 'Attach as .txt file' });
    act(() => {
      button.click();
      button.click();
    });
    await screen.findByText(/Ready/);
    expect(api.start).toHaveBeenCalledTimes(1);
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
  });

  it('PutBackButton_PointerClickRightAfterItAppeared_IsIgnoredButAKeyboardClickWorks', async () => {
    const api = fakeFiles();
    renderComposer(api);
    type(longText());
    // The offer itself settles first: a pointer click (detail 1) later is meant.
    await new Promise((resolve) => setTimeout(resolve, 650));
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }), { detail: 1 });
    const undo = await screen.findByRole('button', { name: 'Put the text back' });
    // The second click of a double click lands on the new button.
    fireEvent.click(undo, { detail: 2 });
    expect(field().value).toBe('');
    expect(screen.getByRole('button', { name: 'Put the text back' })).toBeInTheDocument();
    // A keyboard or assistive technology click has no click count.
    fireEvent.click(undo, { detail: 0 });
    await waitFor(() => {
      expect(field().value.length).toBeGreaterThan(LIMIT);
    });
  });

  it('SendAsFile_AfterUndo_CanBeDoneAgain', async () => {
    const api = fakeFiles();
    renderComposer(api);
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    fireEvent.click(screen.getByRole('button', { name: 'Put the text back' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await waitFor(() => {
      expect(api.start).toHaveBeenCalledTimes(2);
    });
  });

  it('Unmount_AfterTheTextBecameAFile_DeletesTheUpload', async () => {
    const api = fakeFiles();
    const { unmount } = renderComposer(api);
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    unmount();
    await waitFor(() => {
      expect(api.remove).toHaveBeenCalledWith('org-1', 'file-1');
    });
  });

  it('Unmount_RightAfterTheClick_LeavesNoUploadRunning', async () => {
    let signal: AbortSignal | undefined;
    const api = fakeFiles({
      put: vi.fn((_upload: StartedUpload, _file: Blob, abort?: AbortSignal) => {
        signal = abort;
        return new Promise<void>(() => undefined);
      }),
    });
    const { unmount } = renderComposer(api);
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await waitFor(() => {
      expect(signal).toBeDefined();
    });
    unmount();
    expect(signal?.aborted).toBe(true);
  });

  it('PuttingTheTextBack_WhenFocusIsInAnotherField_DoesNotTakeTheFocus', async () => {
    const api = fakeFiles();
    render(
      <LocaleProvider>
        <input aria-label="elsewhere" />
        <Composer
          channelName="general"
          onSend={vi.fn()}
          attachments={{ api, orgId: 'org-1', conversationId: 'c-1' }}
        />
      </LocaleProvider>,
    );
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    const other = screen.getByRole('textbox', { name: 'elsewhere' });
    other.focus();
    fireEvent.click(screen.getByRole('button', { name: /^Remove / }));
    await waitFor(() => {
      expect(field().value.length).toBeGreaterThan(LIMIT);
    });
    expect(other).toHaveFocus();
  });

  it('Offer_AfterConversion_IsNotMadeAgainForANewLongText', async () => {
    renderComposer(fakeFiles());
    type(longText());
    fireEvent.click(await screen.findByRole('button', { name: 'Attach as .txt file' }));
    await screen.findByText(/Ready/);
    type(longText(30));
    expect(offerButton()).toBeNull();
    expect(screen.getByText(/characters over the limit/)).toBeInTheDocument();
  });

  it('Texts_InTurkish_UseTheSenForm', async () => {
    renderComposer(fakeFiles(), 'tr');
    type(longText(), '#general kanalına mesaj yaz');
    fireEvent.click(await screen.findByRole('button', { name: '.txt dosyası olarak ekle' }));
    expect(await screen.findByRole('button', { name: 'Metni geri koy' })).toBeInTheDocument();
    expect(screen.getAllByText(/İstersen kısa bir mesaj yazıp gönderebilirsin/).length).toBeGreaterThan(0);
  });

  it('Turkish_FileName_KeepsDottedAndDotlessI', async () => {
    const api = fakeFiles();
    renderComposer(api, 'tr');
    type(`İstanbul ıslak IŞIK ${'y'.repeat(LIMIT)}`, '#general kanalına mesaj yaz');
    fireEvent.click(await screen.findByRole('button', { name: '.txt dosyası olarak ekle' }));
    await waitFor(() => {
      expect(api.start).toHaveBeenCalled();
    });
    const [, input] = api.start.mock.calls[0] as unknown as [string, { name: string }];
    expect(input.name).toBe('İstanbul ıslak IŞIK.txt');
  });

  it('Offer_IsReachableByKeyboardAndHasNoAxeViolations', async () => {
    const { container } = renderComposer(fakeFiles());
    type(longText());
    const button = await screen.findByRole('button', { name: 'Attach as .txt file' });
    button.focus();
    expect(button).toHaveFocus();
    expect(button.tabIndex).toBe(0);
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);

    fireEvent.click(button);
    await screen.findByText(/Ready/);
    const after = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(after.violations).toEqual([]);
  });
});
