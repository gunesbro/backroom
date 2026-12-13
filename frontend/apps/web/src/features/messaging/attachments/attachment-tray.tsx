import { useId } from 'react';
import { Icon } from '@backroom/ui';
import type { Locale } from '@backroom/i18n';
import { useLocale, useTranslate } from '@/shared/locale';
import type { UploadFailure } from './upload-errors';
import { attachmentMessages, type AttachmentKey } from './attachments-messages';
import { sizeParts } from './format';
import { usageParts } from './quota-usage';
import { KindTile } from './kind-tile';
import type { AddNotice, AttachmentUploads, UploadItem } from './use-attachment-uploads';
import './attachments.css';

/**
 * The files of the message being written, above the composer's toolbar: one row each with its state (uploading, checking,
 * ready, failed), a button to cancel or remove it, and a polite status that says when a file is ready or failed. Loaded
 * only once a file was chosen.
 */
export function AttachmentTray({
  uploads,
  scheduleNote,
}: {
  uploads: AttachmentUploads;
  /** The schedule menu is offered: it cannot carry files, so a note says so. */
  scheduleNote: boolean;
}) {
  const t = useTranslate(attachmentMessages);
  const locale = useLocale();
  const labelId = useId();
  const { items } = uploads;
  const { announcement } = uploads;
  const status = uploads.notice
    ? noticeText(uploads.notice, t)
    : announcement
      ? announcement.ready
        ? t('announceReady', { name: announcement.name })
        : `${t('announceFailed', { name: announcement.name })} ${announcement.failure ? failureText(announcement.failure, announcement.name, t, locale) : ''}`.trim()
      : '';
  return (
    <section className="bm-tray" aria-labelledby={labelId}>
      <h3 id={labelId} className="ph-visually-hidden">
        {t('trayLabel')}
      </h3>
      <ul className="bm-tray__list">
        {items.map((item) => (
          <TrayRow key={item.key} item={item} uploads={uploads} locale={locale} />
        ))}
      </ul>
      {scheduleNote && items.length > 0 && <p className="bm-tray__note ph-muted">{t('scheduledNote')}</p>}
      <p className="ph-visually-hidden" role="status">
        {status}
      </p>
      {uploads.notice && (
        <p className="bm-tray__note bm-tray__note--error">{noticeText(uploads.notice, t)}</p>
      )}
    </section>
  );
}

/** The text of a failed upload (the row's and the polite status's alike). */
function failureText(failure: UploadFailure, name: string, t: Translate, locale: Locale): string {
  return t(failure.key, {
    seconds: failure.seconds ?? 0,
    name,
    ...(failure.usage ? usageParts(failure.usage, locale) : {}),
  });
}

type Translate = (key: AttachmentKey, values?: Readonly<Record<string, string | number>>) => string;

function noticeText(notice: AddNotice, t: Translate): string {
  switch (notice.key) {
    case 'tooLarge':
    case 'empty':
      return t(notice.key, { name: notice.name });
    default:
      return t(notice.key);
  }
}

function TrayRow({
  item,
  uploads,
  locale,
}: {
  item: UploadItem;
  uploads: AttachmentUploads;
  locale: 'en' | 'tr';
}) {
  const t = useTranslate(attachmentMessages);
  const size = sizeParts(item.size, locale);
  const working = item.status === 'uploading' || item.status === 'checking';
  const statusText =
    item.status === 'failed' && item.failure
      ? failureText(item.failure, item.name, t, locale)
      : t(
          item.status === 'uploading'
            ? 'statusUploading'
            : item.status === 'checking'
              ? 'statusChecking'
              : 'statusReady',
        );
  return (
    <li className={item.status === 'failed' ? 'bm-file bm-file--failed' : 'bm-file'}>
      <KindTile name={item.name} kind={item.kind ?? 'other'} />
      <span className="bm-file__text">
        <b className="bm-file__name">{item.name}</b>
        <span className="bm-file__meta ph-muted">
          {t(size.key, { value: size.value })} · {statusText}
        </span>
        {working && (
          <progress
            className="bm-file__progress"
            aria-label={item.name}
            {...(item.status === 'uploading' && item.progress !== undefined
              ? { value: Math.round(item.progress * 100), max: 100 }
              : {})}
          />
        )}
      </span>
      {item.status === 'failed' && item.failure?.final !== true && (
        <button
          type="button"
          className="bm-file__button"
          onClick={() => {
            uploads.retry(item.key);
          }}
        >
          {t('retry')}
        </button>
      )}
      <button
        type="button"
        className="bm-file__icon"
        aria-label={t(working ? 'cancelUpload' : 'removeFile', { name: item.name })}
        title={t(working ? 'cancelUpload' : 'removeFile', { name: item.name })}
        onClick={() => {
          uploads.remove(item.key);
        }}
      >
        <Icon name="close" size={14} />
      </button>
    </li>
  );
}
