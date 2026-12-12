/** The kinds the server sorts files into (docs/contracts/phase-2.md, flow 6, step 3). */
export type FileKind = 'document' | 'image' | 'spreadsheet' | 'archive' | 'other';

/**
 * A file a message carries (`attachments` of a message, "Server details (step 22)"). `name` is for display only.
 * `hasThumbnail` stays false until step 25; originals are never drawn in a list.
 */
export type Attachment = {
  fileId: string;
  name: string;
  size: number;
  kind: FileKind | (string & {});
  hasThumbnail: boolean;
};

/** What `POST .../files/uploads` answers: a presigned PUT that is valid until `expiresAt`. */
export type StartedUpload = {
  fileId: string;
  uploadUrl: string;
  method: string;
  headers: Record<string, string>;
  expiresAt: string;
  /** Only when the organization has a file quota: what counts toward it, this upload included. */
  usage?: { usedBytes: number; quotaBytes: number };
};

/** `scanning` until the malware scan answers; `ready` files can be attached. */
export type CompletedFile = {
  id: string;
  status: 'scanning' | 'ready';
  kind: string;
  size: number;
  name: string;
};

/** The file calls of one cell (flow 6). Signed URLs are used inside these calls only: never stored, cached or logged. */
export type FilesApi = {
  start: (
    orgId: string,
    input: { conversationId: string; name: string; size: number; contentType: string },
    signal?: AbortSignal,
  ) => Promise<StartedUpload>;
  /** Uploads the bytes to the presigned URL of `start` (a `fetch` PUT straight to object storage). */
  put: (
    upload: StartedUpload,
    file: Blob,
    signal?: AbortSignal,
    onProgress?: (fraction: number) => void,
  ) => Promise<void>;
  /** Idempotent: a repeat answers the stored file, so it is also how the scan's outcome is read. */
  complete: (orgId: string, fileId: string, signal?: AbortSignal) => Promise<CompletedFile>;
  /**
   * Asks the API for a 60-second signed URL (`Accept: application/json`; access is checked again). The URL goes to the
   * browser's download at once and is never stored or logged.
   */
  downloadUrl: (
    orgId: string,
    fileId: string,
    signal?: AbortSignal,
  ) => Promise<{ url: string; expiresAt: string }>;
  remove: (orgId: string, fileId: string) => Promise<void>;
  /**
   * The 60-second signed address of the file's thumbnail (`GET .../thumbnails/{size}` with `Accept: application/json`; access is
   * checked again), or undefined when it has none (404). Never the original. Used by the thumbnail cache only.
   */
  thumbnailUrl?: (
    orgId: string,
    fileId: string,
    size: 64 | 360,
    signal?: AbortSignal,
  ) => Promise<{ url: string; expiresAt: string } | undefined>;
};
