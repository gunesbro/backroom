import { useId, useState } from 'react';
import { ApiError } from '@/shared/http';
import { useLocale, useTranslate } from '@/shared/locale';
import { attachmentMessages, type AttachmentKey } from './attachments-messages';
import { useAttachments } from './attachments-context';
import { sizeParts } from './format';
import { KindTile } from './kind-tile';
import { startDownload } from './save-file';
import type { Attachment } from './types';
import './attachments.css';

const KIND_KEYS: Readonly<Record<string, AttachmentKey>> = {
  document: 'kindDocument',
  image: 'kindImage',
  spreadsheet: 'kindSpreadsheet',
  archive: 'kindArchive',
};

function downloadErrorKey(error: unknown): AttachmentKey {
  if (error instanceof ApiError) {
    if (error.code === 'files.not_found') return 'downloadGone';
    if (error.status === 409) return 'downloadScanning';
  }
  return 'downloadFailed';
}

/**
 * The files of a message (docs/design: Main, the file card): a tile with the extension, the name, the size and an
 * "İndir" button. Never a picture of the file itself (thumbnails come with step 25). A download goes through the API,
 * which checks access again. The author can delete a file. `sending` rows (not sent yet) show the files without buttons.
 */
export function AttachmentList({
  files,
  authorAccountId,
  sending = false,
}: {
  files: readonly Attachment[];
  authorAccountId: string;
  sending?: boolean;
}) {
  const t = useTranslate(attachmentMessages);
  const locale = useLocale();
  const context = useAttachments();
  const labelId = useId();
  const [busy, setBusy] = useState<string>();
  const [asking, setAsking] = useState<string>();
  const [removed, setRemoved] = useState<ReadonlySet<string>>(new Set());
  const [problem, setProblem] = useState<AttachmentKey>();
  const [status, setStatus] = useState('');
  const shown = files.filter((file) => !removed.has(file.fileId));
  if (shown.length === 0) return null;
  const mine = context !== null && authorAccountId !== '' && authorAccountId === context.ownAccountId;

  const download = async (file: Attachment) => {
    if (!context || busy) return;
    setBusy(file.fileId);
    setProblem(undefined);
    setStatus(t('downloading'));
    try {
      startDownload((await context.api.downloadUrl(context.orgId, file.fileId)).url, file.name);
      setStatus('');
    } catch (error) {
      setStatus('');
      setProblem(downloadErrorKey(error));
    } finally {
      setBusy(undefined);
    }
  };

  const remove = async (file: Attachment) => {
    if (!context) return;
    setBusy(file.fileId);
    setProblem(undefined);
    try {
      await context.api.remove(context.orgId, file.fileId);
      setRemoved((current) => new Set(current).add(file.fileId));
      setAsking(undefined);
    } catch (error) {
      // Already gone: the same as deleted.
      if (error instanceof ApiError && error.code === 'files.not_found') {
        setRemoved((current) => new Set(current).add(file.fileId));
        setAsking(undefined);
      } else {
        setProblem('deleteFailed');
      }
    } finally {
      setBusy(undefined);
    }
  };

  return (
    <div className="bm-files">
      <p id={labelId} className="ph-visually-hidden">
        {t('filesLabel')}
      </p>
      <ul className="bm-files__list" aria-labelledby={labelId}>
        {shown.map((file) => {
          const size = sizeParts(file.size, locale);
          const sizeText = t(size.key, { value: size.value });
          const kindText = t(KIND_KEYS[file.kind] ?? 'kindOther');
          return (
            <li key={file.fileId} className="bm-file">
              <KindTile name={file.name} kind={file.kind} />
              <span className="bm-file__text">
                <b className="bm-file__name">{file.name}</b>
                <span className="bm-file__meta ph-muted">
                  <span className="ph-visually-hidden">{kindText}, </span>
                  {sizeText}
                </span>
              </span>
              {context && !sending && asking !== file.fileId && (
                <>
                  <button
                    type="button"
                    className="bm-file__button"
                    aria-label={t('downloadFile', { name: file.name })}
                    disabled={busy !== undefined}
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
                      aria-label={t('deleteFile', { name: file.name })}
                      disabled={busy !== undefined}
                      onClick={() => {
                        setAsking(file.fileId);
                      }}
                    >
                      {t('deleteYes')}
                    </button>
                  )}
                </>
              )}
              {asking === file.fileId && (
                <span
                  className="bm-file__ask"
                  role="group"
                  aria-label={t('deleteConfirm', { name: file.name })}
                >
                  <span>{t('deleteConfirm', { name: file.name })}</span>
                  <button
                    type="button"
                    className="bm-file__button bm-file__button--danger"
                    disabled={busy !== undefined}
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
