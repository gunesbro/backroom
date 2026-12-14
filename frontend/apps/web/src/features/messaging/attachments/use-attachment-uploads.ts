import { useCallback, useEffect, useLayoutEffect, useMemo, useReducer, useRef } from 'react';
import type { UploadFailure } from './upload-errors';
import { MAX_ATTACHMENTS, MAX_FILE_BYTES, nameLength, uploadName } from './format';
import { forgetOrganizationUsage } from './quota-usage';
import type { Attachment, FilesApi } from './types';

/** The longest a retry waits for the delete of the old file, whose reserved bytes the new start would count. */
const DELETE_WAIT_MS = 3000;

/** What the composer needs to take files: the calls, and where the files are going. Absent: attaching is off. */
export type ComposerAttachments = {
  api: FilesApi;
  orgId: string;
  /** The conversation the upload is for (a thread reply uploads to its parent). */
  conversationId: string;
};

export type UploadItem = {
  key: string;
  name: string;
  size: number;
  status: 'uploading' | 'checking' | 'ready' | 'failed';
  /** 0 to 1 while uploading, when the browser reports it. */
  progress?: number;
  fileId?: string;
  kind?: string;
  failure?: UploadFailure;
};

/** Why a chosen file was not added: shown once, as a status. */
export type AddNotice =
  { key: 'tooLarge' | 'empty'; name: string } | { key: 'tooMany' } | { key: 'nameInvalid' };

/** The newest change of a file's state that a screen reader is told: ready or failed. */
export type Announcement = { ready: boolean; name: string; failure?: UploadFailure | undefined };

type State = {
  items: readonly UploadItem[];
  notice: AddNotice | undefined;
  announcement?: Announcement | undefined;
};

type Action =
  | { type: 'add'; items: readonly UploadItem[]; notice: AddNotice | undefined }
  | { type: 'change'; key: string; change: Partial<UploadItem> }
  | { type: 'remove'; key: string }
  | { type: 'clear' }
  | { type: 'notice'; notice: AddNotice | undefined };

function reduce(state: State, action: Action): State {
  switch (action.type) {
    case 'add':
      return { items: [...state.items, ...action.items], notice: action.notice };
    case 'change': {
      const before = state.items.find((item) => item.key === action.key);
      const status = action.change.status;
      // A retry clears the old news, so a failure that repeats is announced again.
      const told =
        before && before.status !== status && (status === 'ready' || status === 'failed')
          ? { ready: status === 'ready', name: before.name, failure: action.change.failure }
          : status === 'uploading' && before?.status === 'failed'
            ? undefined
            : state.announcement;
      return {
        ...state,
        announcement: told,
        items: state.items.map((item) => (item.key === action.key ? { ...item, ...action.change } : item)),
      };
    }
    case 'remove':
      return { ...state, items: state.items.filter((item) => item.key !== action.key) };
    case 'clear':
      return { items: [], notice: undefined };
    case 'notice':
      return { ...state, notice: action.notice };
  }
}

export type AttachmentUploads = {
  items: readonly UploadItem[];
  notice: AddNotice | undefined;
  /** What changed last, for the polite status. */
  announcement: Announcement | undefined;
  /** The files that can be sent now, in the order they were added. */
  ready: readonly Attachment[];
  /** A file is still on its way (or being checked): sending waits. */
  busy: boolean;
  /** A file failed: sending waits until it is removed or tried again. */
  failed: boolean;
  /** Room for more files. */
  canAdd: boolean;
  /** Starts the uploads; answers the keys of the items that were added (none when every file was refused). */
  add: (files: readonly File[]) => readonly string[];
  remove: (key: string) => void;
  retry: (key: string) => void;
  /** Forgets the files after they were sent (they now belong to the message). */
  clear: () => void;
};

/**
 * The files of the message being written. Each file is uploaded on its own, straight away: start, a PUT to the storage,
 * then the scan, until it is ready (docs/contracts/phase-2.md, flow 6). The upload code loads when the first file is
 * added. Leaving the composer (or removing a file) cancels what is on its way and deletes what was uploaded.
 */
export function useAttachmentUploads(config: ComposerAttachments | undefined): AttachmentUploads {
  const [state, dispatch] = useReducer(reduce, { items: [], notice: undefined });
  const latest = useRef(state);
  // A layout effect: "Try again" can be clicked as soon as the DOM shows it, before passive effects have run, and it must
  // see the failed state then.
  useLayoutEffect(() => {
    latest.current = state;
  });
  const running = useRef(new Map<string, AbortController>());
  const fileIds = useRef(new Map<string, string>());
  const files = useRef(new Map<string, File>());
  const counter = useRef(0);
  const target = useRef(config);
  useLayoutEffect(() => {
    target.current = config;
  });
  // Set at once, so a second add in the same event sees the first one's files.
  const taken = useRef(0);
  useEffect(() => {
    taken.current = state.items.length;
  }, [state.items.length]);

  /** Deletes the unattached file of the item (it would be removed in a day; this frees its space). Never rejects. */
  const discardUploaded = useCallback((key: string): Promise<void> => {
    const fileId = fileIds.current.get(key);
    fileIds.current.delete(key);
    files.current.delete(key);
    const current = target.current;
    if (!fileId || !current) return Promise.resolve();
    return current.api
      .remove(current.orgId, fileId)
      .then(() => {
        forgetOrganizationUsage(current.orgId);
      })
      .catch(() => undefined);
  }, []);

  const start = useCallback((item: UploadItem, file: File) => {
    const current = target.current;
    if (!current) return;
    const controller = new AbortController();
    running.current.set(item.key, controller);
    files.current.set(item.key, file);
    void import('./uploader').then(({ uploadFile }) =>
      uploadFile({
        api: current.api,
        orgId: current.orgId,
        conversationId: current.conversationId,
        file,
        name: item.name,
        signal: controller.signal,
        onStarted: (fileId) => {
          fileIds.current.set(item.key, fileId);
        },
        report: (progress) => {
          if (controller.signal.aborted) return;
          switch (progress.phase) {
            case 'uploading':
              dispatch({
                type: 'change',
                key: item.key,
                change: {
                  status: 'uploading',
                  ...(progress.progress === undefined ? {} : { progress: progress.progress }),
                },
              });
              break;
            case 'checking':
              dispatch({ type: 'change', key: item.key, change: { status: 'checking' } });
              break;
            case 'ready':
              running.current.delete(item.key);
              files.current.delete(item.key);
              dispatch({
                type: 'change',
                key: item.key,
                change: { status: 'ready', fileId: progress.fileId, kind: progress.kind },
              });
              break;
            case 'failed':
              running.current.delete(item.key);
              dispatch({
                type: 'change',
                key: item.key,
                change: { status: 'failed', failure: progress.failure },
              });
              break;
          }
        },
      }),
    );
  }, []);

  const add = useCallback(
    (chosen: readonly File[]): readonly string[] => {
      if (!target.current || chosen.length === 0) return [];
      const added: { item: UploadItem; file: File }[] = [];
      let notice: AddNotice | undefined;
      for (const file of chosen) {
        const name = uploadName(file.name);
        if (taken.current + added.length >= MAX_ATTACHMENTS) {
          notice = { key: 'tooMany' };
          break;
        }
        if (file.size === 0) notice = { key: 'empty', name };
        else if (file.size > MAX_FILE_BYTES) notice = { key: 'tooLarge', name };
        else if (name === '' || nameLength(name) > 255) notice = { key: 'nameInvalid' };
        else {
          counter.current += 1;
          added.push({
            item: { key: `upload-${String(counter.current)}`, name, size: file.size, status: 'uploading' },
            file,
          });
        }
      }
      taken.current += added.length;
      dispatch({ type: 'add', items: added.map(({ item }) => item), notice });
      for (const { item, file } of added) start(item, file);
      return added.map(({ item }) => item.key);
    },
    [start],
  );

  const remove = useCallback(
    (key: string) => {
      running.current.get(key)?.abort();
      running.current.delete(key);
      void discardUploaded(key);
      dispatch({ type: 'remove', key });
    },
    [discardUploaded],
  );

  const retry = useCallback(
    (key: string) => {
      const item = latest.current.items.find((candidate) => candidate.key === key);
      const file = files.current.get(key);
      if (item?.status !== 'failed' || !file) return;
      const waiting = new AbortController();
      running.current.set(key, waiting);
      const deleted = discardUploaded(key);
      dispatch({ type: 'change', key, change: { status: 'uploading' } });
      // The old file may still hold reserved bytes: the new start waits for its delete (a short while at most), or a
      // full quota would refuse it for a reason that is about to be gone. Removing the item meanwhile cancels the retry.
      void Promise.race([deleted, new Promise<void>((resolve) => setTimeout(resolve, DELETE_WAIT_MS))]).then(
        () => {
          if (waiting.signal.aborted) return;
          start(item, file);
        },
      );
    },
    [discardUploaded, start],
  );

  const clear = useCallback(() => {
    // Sent: the files belong to the message now and are not deleted.
    fileIds.current.clear();
    files.current.clear();
    for (const controller of running.current.values()) controller.abort();
    running.current.clear();
    taken.current = 0;
    dispatch({ type: 'clear' });
  }, []);

  // Leaving the composer abandons the unsent files.
  useEffect(() => {
    const controllers = running.current;
    const uploaded = fileIds.current;
    return () => {
      for (const controller of controllers.values()) controller.abort();
      controllers.clear();
      const orgId = target.current?.orgId;
      // Unattached files are deleted: the remembered usage is stale until the next start answer.
      if (uploaded.size > 0 && orgId) forgetOrganizationUsage(orgId);
      for (const key of [...uploaded.keys()]) void discardUploaded(key);
    };
  }, [discardUploaded]);

  return useMemo(() => {
    const ready = state.items.flatMap((item): Attachment[] =>
      item.status === 'ready' && item.fileId
        ? [
            {
              fileId: item.fileId,
              name: item.name,
              size: item.size,
              kind: item.kind ?? 'other',
              hasThumbnail: false,
            },
          ]
        : [],
    );
    return {
      items: state.items,
      notice: state.notice,
      announcement: state.announcement,
      ready,
      busy: state.items.some((item) => item.status === 'uploading' || item.status === 'checking'),
      failed: state.items.some((item) => item.status === 'failed'),
      canAdd: config !== undefined && state.items.length < MAX_ATTACHMENTS,
      add,
      remove,
      retry,
      clear,
    };
  }, [state, config, add, remove, retry, clear]);
}
