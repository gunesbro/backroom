import { useEffect, useMemo, useState } from 'react';
import { useInfiniteQuery } from '@tanstack/react-query';
import type { Locale } from '@backroom/i18n';
import { Alert, Button, Icon, Spinner, Status } from '@backroom/ui';
import { ApiError } from '@/shared/http';
import { useTranslate } from '@/shared/locale';
import type { MessagingApi } from '../api';
import { attachmentMessages } from '../attachments/attachments-messages';
import { downloadErrorKey } from '../attachments/download-errors';
import { sizeParts } from '../attachments/format';
import { KindTile } from '../attachments/kind-tile';
import { startDownload } from '../attachments/save-file';
import { Thumbnail } from '../attachments/thumbnail';
import { conversationMembersKey } from '../queries';
import { messages } from '../messages';
import { ExternalLink } from '../rich-text/message-blocks';
import { safeHref } from '../rich-text/blocks';
import { filesLinksMessages } from './files-links-messages';
import { shortDate } from './format';
import { RowIcon } from './row-icons';
import { SharerPicker, type Sharer } from './sharer-picker';
import { filesTabKey, linkId, linksTabKey, useConversationFiles, useConversationLinks } from './tab-lists';
import type { ConversationFile, FileFilter, FileKindFilter } from './types';
import { VirtualRows } from './virtual-rows';
import '../attachments/attachments.css';
import './files-links.css';

/** Where a "go to message" button leads: the message, and its thread when it is a reply in one. */
export type GoToTarget = {
  messageId: string;
  threadId?: string | undefined;
  rootMessageId?: string | undefined;
};

/** The most pages of the conversation's members read for the "Shared by" list (100 each). */
const MAX_MEMBER_LIST_PAGES = 20;

const FILTERS: readonly {
  kind: FileKindFilter | undefined;
  key: 'filterAll' | 'filterDocuments' | 'filterImages' | 'filterSpreadsheets';
}[] = [
  { kind: undefined, key: 'filterAll' },
  { kind: 'document', key: 'filterDocuments' },
  { kind: 'image', key: 'filterImages' },
  { kind: 'spreadsheet', key: 'filterSpreadsheets' },
];

const isUnavailable = (error: unknown, code: string) => error instanceof ApiError && error.code === code;

export type ContentProps = {
  api: MessagingApi;
  orgId: string;
  conversationId: string;
  ownAccountId: string | undefined;
  nameOf: (accountId: string) => string;
  /** Whether the client knows the name of the person; if not, further pages of members are read for it. */
  isNameKnown: (accountId: string) => boolean;
  onNeedNames: () => void;
  locale: Locale;
  /** A conversation with a fixed set of people (a direct or group message): their ids; absent for a channel. */
  participantIds: readonly string[] | undefined;
  onGoTo: (target: GoToTarget) => void;
};

/**
 * The content of the Files and Links tabs of a conversation (docs/design: SearchFiles, screen 2), drawn in the main
 * area under the tab row. Each list is read page by page as it is scrolled and only the rows in view are drawn. A file
 * row can be downloaded or taken to its message; a link row opens the address (shown whole, never fetched or
 * previewed) or goes to its message. Loaded as its own chunk, when a tab is first opened.
 */
export function FilesLinksContent({ tab, ...props }: ContentProps & { tab: 'files' | 'links' }) {
  return tab === 'files' ? <FilesView {...props} /> : <LinksView {...props} />;
}

/** Asks for the names of the people listed while some are unknown (a few pages of members at most, the caller bounds it). */
function useNamesOf(ids: readonly string[], isNameKnown: (id: string) => boolean, onNeedNames: () => void) {
  const unknown = ids.some((id) => !isNameKnown(id));
  useEffect(() => {
    if (unknown) onNeedNames();
  }, [unknown, onNeedNames, ids.length]);
}

function FilesView({
  api,
  orgId,
  conversationId,
  ownAccountId,
  nameOf,
  isNameKnown,
  onNeedNames,
  locale,
  participantIds,
  onGoTo,
}: ContentProps) {
  const t = useTranslate(filesLinksMessages);
  const tm = useTranslate(messages);
  const ta = useTranslate(attachmentMessages);
  const [filter, setFilter] = useState<FileFilter>({});
  const query = useConversationFiles(api, orgId, conversationId, filter, true);
  const items = useMemo(() => query.data?.pages.flatMap((page) => page.items) ?? [], [query.data]);
  useNamesOf(
    useMemo(() => items.map((item) => item.sharedBy), [items]),
    isNameKnown,
    onNeedNames,
  );
  const [busy, setBusy] = useState<string>();
  const [problem, setProblem] = useState<string>();
  const files = api.files;
  const filtered = filter.kind !== undefined || filter.sharedBy !== undefined;
  const [pickerOpen, setPickerOpen] = useState(false);
  const people = useConversationPeople(
    pickerOpen,
    locale,
    useMemo(() => [...new Set(items.map((item) => item.sharedBy))], [items]),
    api,
    orgId,
    conversationId,
    participantIds,
    ownAccountId,
    nameOf,
    isNameKnown,
    onNeedNames,
  );

  const download = async (file: ConversationFile) => {
    if (!files || busy) return;
    setBusy(file.fileId);
    setProblem(undefined);
    try {
      await startDownload((await files.downloadUrl(orgId, file.fileId)).url, file.name);
    } catch (error) {
      setProblem(ta(downloadErrorKey(error)));
    } finally {
      setBusy(undefined);
    }
  };

  const unavailable = isUnavailable(query.error, 'files.attachments_unavailable');
  return (
    <>
      <div role="group" aria-label={t('filtersLabel')} className="bm-tabs__filters">
        {FILTERS.map(({ kind, key }) => (
          <button
            key={key}
            type="button"
            className="bm-tabs__chip"
            aria-pressed={filter.kind === kind}
            onClick={() => {
              setFilter({ ...filter, kind });
            }}
          >
            {t(key)}
          </button>
        ))}
        <SharerPicker
          people={people.list}
          loading={people.loading}
          selected={filter.sharedBy}
          selectedName={filter.sharedBy === undefined ? '' : nameOf(filter.sharedBy)}
          onOpenChange={setPickerOpen}
          onSelect={(sharedBy) => {
            setFilter({ ...filter, sharedBy });
          }}
        />
      </div>
      {/* Heard when a download starts; the failure is the alert below. */}
      <p className="ph-visually-hidden" role="status">
        {busy !== undefined ? ta('downloading') : ''}
      </p>
      {query.isPending && query.fetchStatus !== 'idle' && (
        <Status>
          <Spinner />
          {t('filesLoading')}
        </Status>
      )}
      {query.isError && !query.data && (
        <div className="bm-stack">
          <Alert>{unavailable ? t('filesUnavailable') : t('filesLoadFailed')}</Alert>
          {!unavailable && (
            <Button
              onClick={() => {
                void query.refetch();
              }}
            >
              {tm('tryAgain')}
            </Button>
          )}
        </div>
      )}
      {query.data && items.length === 0 && !query.hasNextPage && (
        <p className="ph-muted bm-empty">{filtered ? t('filesEmptyFiltered') : t('filesEmpty')}</p>
      )}
      {problem && <Alert>{problem}</Alert>}
      {query.data && (items.length > 0 || query.hasNextPage) && (
        <VirtualRows
          query={query}
          listKey={filesTabKey(orgId, conversationId, filter)}
          items={items}
          rowKey={(file) => file.fileId}
          loadingText={t('filesLoading')}
          row={(file) => {
            const size = sizeParts(file.size, locale, true);
            const meta = t('fileMeta', {
              name: nameOf(file.sharedBy),
              date: shortDate(file.createdAt, locale),
              size: ta(size.key, { value: size.value }),
            });
            const tile = <KindTile name={file.name} kind={file.kind} />;
            return (
              <>
                {file.hasThumbnail && file.kind === 'image' && files?.thumbnailUrl ? (
                  <Thumbnail
                    api={files}
                    accountId={ownAccountId ?? ''}
                    orgId={orgId}
                    fileId={file.fileId}
                    size={64}
                    label=""
                    fallback={tile}
                  />
                ) : (
                  tile
                )}
                <span className="bm-file__text">
                  <b className="bm-file__name">
                    <bdi>{file.name}</bdi>
                  </b>
                  <span className="bm-file__meta ph-muted">{meta}</span>
                </span>
                <span className="bm-tabs__actions">
                  {files && (
                    <button
                      type="button"
                      className="bm-tabs__action"
                      aria-label={ta('downloadFile', { name: file.name })}
                      title={ta('downloadFile', { name: file.name })}
                      aria-disabled={busy !== undefined ? true : undefined}
                      onClick={() => {
                        void download(file);
                      }}
                    >
                      <RowIcon name="download" />
                    </button>
                  )}
                  <button
                    type="button"
                    className="bm-tabs__action"
                    aria-label={t('goToMessageOfFile', { name: file.name })}
                    title={t('goToMessageOfFile', { name: file.name })}
                    onClick={() => {
                      onGoTo({
                        messageId: file.messageId,
                        threadId: file.threadId,
                        rootMessageId: file.rootMessageId,
                      });
                    }}
                  >
                    <RowIcon name="jump" />
                  </button>
                </span>
              </>
            );
          }}
        />
      )}
    </>
  );
}

/**
 * The people the "Shared by" list offers: the conversation's own members (a channel's member list, read page by page
 * while the list is open; a direct or group message's few people), with the names the shared members cache knows.
 */
function useConversationPeople(
  wanted: boolean,
  locale: Locale,
  /** People found in the loaded rows: they are offered even after they left the conversation. */
  sharerIds: readonly string[],
  api: MessagingApi,
  orgId: string,
  conversationId: string,
  participantIds: readonly string[] | undefined,
  ownAccountId: string | undefined,
  nameOf: (accountId: string) => string,
  isNameKnown: (accountId: string) => boolean,
  onNeedNames: () => void,
): { list: readonly Sharer[]; loading: boolean } {
  const query = useInfiniteQuery({
    queryKey: conversationMembersKey(orgId, conversationId),
    queryFn: ({ pageParam, signal }) => api.listConversationMembers(orgId, conversationId, pageParam, signal),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    // A bounded cache: beyond this the earliest pages are dropped.
    maxPages: MAX_MEMBER_LIST_PAGES,
    // Read when the list is opened; a few messages' worth of people need no request.
    enabled: participantIds === undefined && wanted,
  });
  const { hasNextPage, isFetchingNextPage, fetchNextPage, data } = query;
  const pages = data?.pages.length ?? 0;
  // Every page is read (up to the bound), so the search covers the whole member list.
  useEffect(() => {
    if (hasNextPage && !isFetchingNextPage && pages > 0 && pages < MAX_MEMBER_LIST_PAGES) {
      void fetchNextPage();
    }
  }, [hasNextPage, isFetchingNextPage, pages, fetchNextPage]);
  const ids = useMemo(() => {
    const found =
      participantIds ?? data?.pages.flatMap((page) => page.members.map((member) => member.accountId)) ?? [];
    return [...new Set([...found, ...(ownAccountId === undefined ? [] : [ownAccountId]), ...sharerIds])];
  }, [participantIds, data, ownAccountId, sharerIds]);
  useNamesOf(ids, isNameKnown, onNeedNames);
  const list = useMemo(
    () =>
      ids
        .map((accountId) => ({ accountId, name: nameOf(accountId) }))
        .sort((a, b) => a.name.localeCompare(b.name, locale, { sensitivity: 'base' })),
    [ids, nameOf, locale],
  );
  return { list, loading: participantIds === undefined && wanted && (query.isPending || hasNextPage) };
}

function LinksView({
  api,
  orgId,
  conversationId,
  nameOf,
  isNameKnown,
  onNeedNames,
  locale,
  onGoTo,
}: ContentProps) {
  const t = useTranslate(filesLinksMessages);
  const tm = useTranslate(messages);
  const query = useConversationLinks(api, orgId, conversationId, true);
  const items = useMemo(() => query.data?.pages.flatMap((page) => page.items) ?? [], [query.data]);
  useNamesOf(
    useMemo(() => items.map((item) => item.sharedBy), [items]),
    isNameKnown,
    onNeedNames,
  );
  const unavailable = isUnavailable(query.error, 'messaging.links_unavailable');
  return (
    <>
      {query.isPending && query.fetchStatus !== 'idle' && (
        <Status>
          <Spinner />
          {t('linksLoading')}
        </Status>
      )}
      {query.isError && !query.data && (
        <div className="bm-stack">
          <Alert>{unavailable ? t('linksUnavailable') : t('linksLoadFailed')}</Alert>
          {!unavailable && (
            <Button
              onClick={() => {
                void query.refetch();
              }}
            >
              {tm('tryAgain')}
            </Button>
          )}
        </div>
      )}
      {query.data && items.length === 0 && !query.hasNextPage && (
        <p className="ph-muted bm-empty">{t('linksEmpty')}</p>
      )}
      {query.data && (items.length > 0 || query.hasNextPage) && (
        <VirtualRows
          query={query}
          listKey={linksTabKey(orgId, conversationId)}
          items={items}
          rowKey={linkId}
          loadingText={t('linksLoading')}
          row={(link) => {
            // An address that is not safe to link is shown as text, never as a link.
            const href = safeHref(link.url);
            return (
              <>
                <span className="bm-file__tile" aria-hidden="true">
                  <Icon name="link" size={16} />
                </span>
                <span className="bm-file__text">
                  <b className="bm-file__name">
                    {href ? <ExternalLink href={href}>{link.url}</ExternalLink> : <bdi>{link.url}</bdi>}
                  </b>
                  <span className="bm-file__meta ph-muted">
                    {t('linkMeta', {
                      label: t('linkLabel'),
                      host: link.host,
                      name: nameOf(link.sharedBy),
                      date: shortDate(link.createdAt, locale),
                    })}
                  </span>
                </span>
                <span className="bm-tabs__actions">
                  <button
                    type="button"
                    className="bm-tabs__action"
                    aria-label={t('goToMessageOfLink', { host: link.host })}
                    title={t('goToMessageOfLink', { host: link.host })}
                    onClick={() => {
                      onGoTo({ messageId: link.messageId });
                    }}
                  >
                    <RowIcon name="jump" />
                  </button>
                </span>
              </>
            );
          }}
        />
      )}
    </>
  );
}
