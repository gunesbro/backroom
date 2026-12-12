import { useEffect, useId, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import { useLocale, useTranslate } from '@/shared/locale';
import { removeAttachmentFromCache } from '../live-cache';
import { attachmentMessages, type AttachmentKey } from './attachments-messages';
import { useAttachments } from './attachments-context';
import { sizeParts } from './format';
import { forgetOrganizationUsage } from './quota-usage';
import { downloadErrorKey } from './download-errors';
import { KindTile } from './kind-tile';
import { Thumbnail } from './thumbnail';
import { startDownload } from './save-file';
import type { Attachment } from './types';
import './attachments.css';

const KIND_KEYS: Readonly<Record<string, AttachmentKey>> = {
  document: 'kindDocument',
  image: 'kindImage',
  spreadsheet: 'kindSpreadsheet',
  archive: 'kindArchive',
};

/**
 * The files of a message (docs/design: Main, the file card): a tile with the extension, the name, the size and an
 * "İndir" button. Never a picture of the file itself (thumbnails come with step 25). A download goes through the API,
 * which checks access again. The author can delete a file; it leaves the cached message at once (the live event of the
 * same change finds it gone). `sending` rows (not sent yet) show the files without buttons.
 */
export function AttachmentList({
  files,
  messageId,
  authorAccountId,
  sending = false,
}: {
  files: readonly Attachment[];
  /** The message that carries the files; absent on a row that is not sent yet. */
  messageId?: string | undefined;
  authorAccountId: string;
  sending?: boolean;
}) {
  const t = useTranslate(attachmentMessages);
  const locale = useLocale();
  const context = useAttachments();
  const queryClient = useQueryClient();
  const labelId = useId();
  const askId = useId();
  const [busy, setBusy] = useState<string>();
  const [asking, setAsking] = useState<string>();
  const [problem, setProblem] = useState<AttachmentKey>();
  const [status, setStatus] = useState('');
  const listRef = useRef<HTMLUListElement>(null);
  const askRef = useRef<HTMLSpanElement>(null);
  const deleteButtons = useRef(new Map<string, HTMLButtonElement>());
  const downloadButtons = useRef(new Map<string, HTMLButtonElement>());
  // Where the focus goes once the screen has changed: the delete button of a file (the question was cancelled) or the
  // download button of a file (its neighbour was deleted).
  const focusLater = useRef<{ kind: 'delete' | 'download'; fileId: string } | undefined>(undefined);

  // The question opens: the focus goes to its first button. It closes: the focus goes back to where it came from.
  useEffect(() => {
    if (asking !== undefined) askRef.current?.querySelector('button')?.focus();
  }, [asking]);
  useEffect(() => {
    const target = focusLater.current;
    if (!target) return;
    focusLater.current = undefined;
    (target.kind === 'delete' ? deleteButtons : downloadButtons).current.get(target.fileId)?.focus();
  }, [asking, files]);

  if (files.length === 0) return null;
  // Only an image the server has a thumbnail for, and only where the file service can give the address.
  const withPicture = (file: Attachment) =>
    file.hasThumbnail && file.kind === 'image' && !sending && context?.api.thumbnailUrl !== undefined;
  const mine = context !== null && authorAccountId !== '' && authorAccountId === context.ownAccountId;
  const canChange = context !== null && !sending;

  const download = async (file: Attachment) => {
    if (!context || busy) return;
    setBusy(file.fileId);
    setProblem(undefined);
    setStatus(t('downloading'));
    try {
      await startDownload((await context.api.downloadUrl(context.orgId, file.fileId)).url, file.name);
    } catch (error) {
      setProblem(downloadErrorKey(error));
    } finally {
      setStatus('');
      setBusy(undefined);
    }
  };

  /** The file is gone: the focus moves to its neighbour, or to the message when there is none, then the cache drops it. */
  const dropFromMessage = (file: Attachment) => {
    const at = files.findIndex((candidate) => candidate.fileId === file.fileId);
    const next = files[at + 1] ?? files[at - 1];
    setAsking(undefined);
    if (next) focusLater.current = { kind: 'download', fileId: next.fileId };
    else listRef.current?.closest<HTMLElement>('[role="article"]')?.focus({ preventScroll: true });
    if (messageId !== undefined && context) {
      removeAttachmentFromCache(queryClient, context.orgId, messageId, file.fileId);
    }
  };

  const remove = async (file: Attachment) => {
    if (!context || busy) return;
    setBusy(file.fileId);
    setProblem(undefined);
    try {
      await context.api.remove(context.orgId, file.fileId);
      forgetOrganizationUsage(context.orgId);
      dropFromMessage(file);
    } catch (error) {
      // Already gone: the same as deleted.
      if (error instanceof ApiError && error.code === 'files.not_found') dropFromMessage(file);
      else setProblem('deleteFailed');
    } finally {
      setBusy(undefined);
    }
  };

  return (
    <div className="bm-files">
      <p id={labelId} className="ph-visually-hidden">
        {t('filesLabel')}
      </p>
      <ul className="bm-files__list" aria-labelledby={labelId} ref={listRef}>
        {files.map((file) => {
          const size = sizeParts(file.size, locale);
          const sizeText = t(size.key, { value: size.value });
          const kindText = t(KIND_KEYS[file.kind] ?? 'kindOther');
          return (
            <li key={file.fileId} className={withPicture(file) ? 'bm-file bm-file--picture' : 'bm-file'}>
              {withPicture(file) && context && (
                <Thumbnail
                  api={context.api}
                  accountId={context.ownAccountId ?? ''}
                  orgId={context.orgId}
                  fileId={file.fileId}
                  size={360}
                  // The file's name is next to it: the picture adds nothing for a screen reader.
                  label=""
                  fallback={<KindTile name={file.name} kind={file.kind} />}
                />
              )}
              <KindTile name={file.name} kind={file.kind} />
              <span className="bm-file__text">
                <b className="bm-file__name">{file.name}</b>
                <span className="bm-file__meta ph-muted">
                  <span className="ph-visually-hidden">{kindText}, </span>
                  {sizeText}
                </span>
              </span>
              {canChange && asking !== file.fileId && (
                <>
                  <button
                    type="button"
                    className="bm-file__button"
                    ref={(button) => {
                      if (button) downloadButtons.current.set(file.fileId, button);
                      else downloadButtons.current.delete(file.fileId);
                    }}
                    aria-label={t('downloadFile', { name: file.name })}
                    // Not `disabled`: a disabled button drops the keyboard focus it has.
                    aria-disabled={busy !== undefined ? true : undefined}
                    onClick={() => {
                      void download(file);
                    }}
                  >
                    {t('download')}
                  </button>
                  {mine && (
                    <button
                      type="button"
                      className="bm-file__button bm-file__button--quiet"
                      ref={(button) => {
                        if (button) deleteButtons.current.set(file.fileId, button);
                        else deleteButtons.current.delete(file.fileId);
                      }}
                      aria-label={t('deleteFile', { name: file.name })}
                      aria-disabled={busy !== undefined ? true : undefined}
                      onClick={() => {
                        if (busy === undefined) setAsking(file.fileId);
                      }}
                    >
                      {t('deleteYes')}
                    </button>
                  )}
                </>
              )}
              {asking === file.fileId && (
                <span className="bm-file__ask" role="group" aria-labelledby={askId} ref={askRef}>
                  <span id={askId}>{t('deleteConfirm', { name: file.name })}</span>
                  <button
                    type="button"
                    className="bm-file__button bm-file__button--danger"
                    aria-disabled={busy !== undefined ? true : undefined}
                    onClick={() => {
                      void remove(file);
                    }}
                  >
                    {t('deleteYes')}
                  </button>
                  <button
                    type="button"
                    className="bm-file__button"
                    onClick={() => {
                      focusLater.current = { kind: 'delete', fileId: file.fileId };
                      setAsking(undefined);
                    }}
                  >
                    {t('deleteNo')}
                  </button>
                </span>
              )}
            </li>
          );
        })}
      </ul>
      <p className="ph-visually-hidden" role="status">
        {status}
      </p>
      {problem && (
        <p className="bm-files__error" role="alert">
          {t(problem)}
        </p>
      )}
    </div>
  );
}
