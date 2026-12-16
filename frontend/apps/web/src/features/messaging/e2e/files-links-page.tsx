// The page of the Files and Links smoke test (apps/web/e2e): the tab row, a message view that stays in the page while
// another tab shows (a long scroller and a text field, as the real one has) and the Files tab over a fake
// conversation of 150 images, whose thumbnail addresses come after a delay (a data picture), so the test can look at
// the layout before and after. The calls the tab makes are counted in `window.calls`. Nothing imports this file, so no
// build contains it.
import { StrictMode, useId, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import '@fontsource/ibm-plex-sans/400.css';
import '@backroom/ui';
import { LocaleProvider } from '@/shared/locale-provider';
import type { MessagingApi } from '../api';
import { ConversationTabs } from '../files-links/conversation-tabs';
import { FilesLinksContent } from '../files-links/files-links-content';
import { panelId, tabId, type MainTab } from '../files-links/tab-ids';
import type { ConversationFile } from '../files-links/types';
import '../messaging.css';

declare global {
  interface Window {
    calls: { thumbnails: string[]; pages: number };
  }
}
window.calls = { thumbnails: [], pages: 0 };

const PICTURE =
  "data:image/svg+xml;utf8,<svg xmlns='http://www.w3.org/2000/svg' width='64' height='40'><rect width='64' height='40' fill='%233b5bdb'/></svg>";

const files: ConversationFile[] = Array.from({ length: 150 }, (_, index) => ({
  fileId: `f-${String(index)}`,
  name: `picture-${String(index)}.png`,
  size: 20_000 + index,
  kind: 'image',
  hasThumbnail: true,
  sharedBy: 'a1',
  messageId: `m-${String(index)}`,
  createdAt: '2026-10-21T10:00:00Z',
}));

const api = {
  files: {
    downloadUrl: () => Promise.reject(new Error('not used')),
    thumbnailUrl: (_org: string, fileId: string) => {
      window.calls.thumbnails.push(fileId);
      return new Promise((resolve) => {
        setTimeout(() => {
          resolve({ url: PICTURE, expiresAt: new Date(Date.now() + 60_000).toISOString() });
        }, 1500);
      });
    },
  },
  tabs: {
    listFiles: (_org: string, _id: string, _filter: unknown, before: string | undefined) => {
      window.calls.pages += 1;
      const start = before === undefined ? 0 : Number(before);
      const items = files.slice(start, start + 50);
      return Promise.resolve({ items, next: start + 50 < files.length ? String(start + 50) : null });
    },
    listLinks: () => Promise.resolve({ items: [], next: null }),
  },
  listMembers: () =>
    Promise.resolve({ members: [{ accountId: 'a1', displayName: 'Ayşe', email: null }], next: null }),
  listConversationMembers: () =>
    Promise.resolve({
      members: [{ accountId: 'a1', role: 'member', joinedAt: '2026-01-01T00:00:00Z' }],
      next: null,
    }),
} as unknown as MessagingApi;

const queryClient = new QueryClient();
const TABS: readonly MainTab[] = ['messages', 'files', 'links'];

// A page of the smoke test, not an app module: nothing hot-reloads it.
// eslint-disable-next-line react-refresh/only-export-components
function Page() {
  const base = useId();
  const [tab, setTab] = useState<MainTab>('messages');
  const buttons = useRef(new Map<MainTab, HTMLButtonElement>());
  return (
    <main className="bm-main" style={{ height: '100vh' }}>
      <header className="bm-header">
        <h2 className="bm-header__title">general</h2>
      </header>
      <ConversationTabs base={base} tabs={TABS} selected={tab} onSelect={setTab} buttons={buttons} />
      <div className="bm-stage">
        {tab !== 'messages' && (
          <div
            role="tabpanel"
            id={panelId(base, tab)}
            aria-labelledby={tabId(base, tab)}
            className="bm-tabview"
          >
            <FilesLinksContent
              tab={tab === 'links' ? 'links' : 'files'}
              api={api}
              orgId="org-1"
              conversationId="c-1"
              ownAccountId="a1"
              nameOf={() => 'Ayşe'}
              isNameKnown={() => true}
              onNeedNames={() => undefined}
              locale="en"
              participantIds={undefined}
              onGoTo={() => {
                setTab('messages');
              }}
            />
          </div>
        )}
        <div
          className="bm-view"
          data-away={tab !== 'messages' || undefined}
          inert={tab !== 'messages' || undefined}
          role="tabpanel"
          id={panelId(base, 'messages')}
          aria-labelledby={tabId(base, 'messages')}
        >
          <div role="feed" aria-label="Messages" data-testid="feed" style={{ flex: 1, overflowY: 'auto' }}>
            {Array.from({ length: 200 }, (_, index) => (
              <p key={index} style={{ margin: 0, padding: 12 }}>
                message {index}
              </p>
            ))}
          </div>
          <textarea aria-label="Write a message" />
        </div>
      </div>
    </main>
  );
}

const root = document.getElementById('root');
if (!root) throw new Error('Root element #root is missing.');
createRoot(root).render(
  <StrictMode>
    <LocaleProvider locale="en">
      <QueryClientProvider client={queryClient}>
        <Page />
      </QueryClientProvider>
    </LocaleProvider>
  </StrictMode>,
);
