// The page of the long text smoke test (apps/web/e2e): the composer with attachments turned on (its `attachments` prop
// is given, so the flag is not needed) over a fake file service that keeps every file "uploaded" in the page, at the
// bottom of the window (the offer and the note must not move away from under a double click) and with another field
// next to it. What is sent is listed as JSON. Nothing imports this file, so no build contains it.
import { StrictMode, useState } from 'react';
import { createRoot } from 'react-dom/client';
import '@fontsource/ibm-plex-sans/400.css';
import '@backroom/ui';
import { LocaleProvider } from '@/shared/locale-provider';
import { Composer } from '../composer';
import type { Attachment, FilesApi } from '../attachments/types';
import '../messaging.css';

let counter = 0;
const files: FilesApi = {
  start: () => {
    counter += 1;
    return Promise.resolve({
      fileId: `file-${String(counter)}`,
      uploadUrl: 'https://store.example.test/key',
      method: 'PUT',
      headers: {},
      expiresAt: '2099-01-01T00:00:00Z',
    });
  },
  put: () => new Promise((resolve) => setTimeout(resolve, 20)),
  complete: (_org, fileId) =>
    Promise.resolve({ id: fileId, status: 'ready', kind: 'document', size: 1, name: 'x' }),
  downloadUrl: () => Promise.reject(new Error('not used')),
  remove: () => Promise.resolve(),
};

type Sent = { text: string; files: Attachment[] };

// eslint-disable-next-line react-refresh/only-export-components -- a test page: the whole page reloads on a change
function Page() {
  const [sent, setSent] = useState<Sent[]>([]);
  return (
    <LocaleProvider locale="en">
      <main
        style={{
          maxWidth: 640,
          margin: '0 auto',
          minHeight: '100vh',
          display: 'flex',
          flexDirection: 'column',
          justifyContent: 'flex-end',
          background: 'var(--ph-panel)',
        }}
      >
        <ol aria-label="Sent messages">
          {sent.map((message, index) => (
            <li key={index} data-sent={JSON.stringify(message)}>
              {message.text}
            </li>
          ))}
        </ol>
        <input aria-label="Other field" />
        <Composer
          channelName="general"
          attachments={{ api: files, orgId: 'org-1', conversationId: 'c-1' }}
          onSend={(text, _blocks, attached) => {
            setSent((current) => [...current, { text, files: attached ?? [] }]);
          }}
        />
      </main>
    </LocaleProvider>
  );
}

const root = document.getElementById('root');
if (!root) throw new Error('Root element #root is missing.');
createRoot(root).render(
  <StrictMode>
    <Page />
  </StrictMode>,
);
