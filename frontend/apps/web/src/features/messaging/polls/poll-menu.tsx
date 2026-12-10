import { Suspense, lazy, useMemo, useState } from 'react';
import { Icon, MenuButton, type MenuEntry } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import type { NewPoll } from './types';
import { pollMessages } from './polls-messages';

const PollDialog = lazy(() =>
  import('./poll-dialog').then(({ PollDialog: dialog }) => ({ default: dialog })),
);

/** "Anket oluştur" is made here: `create` answers an error text to show in the dialog, or nothing when it worked. */
export type ComposerPolls = {
  create: (clientMessageId: string, poll: NewPoll) => Promise<string | undefined>;
};

/**
 * The composer's "+" menu (docs/design: Poll): one entry for now, "Anket", which opens the dialog (its code loads
 * only then).
 */
export function PollMenu({ polls, className }: { polls: ComposerPolls; className: string }) {
  const t = useTranslate(pollMessages);
  const [open, setOpen] = useState(false);
  const entries = useMemo<MenuEntry[]>(
    () => [
      {
        kind: 'item',
        id: 'poll',
        label: t('menuCreate'),
        onSelect: () => {
          setOpen(true);
        },
      },
    ],
    [t],
  );
  return (
    <>
      <MenuButton
        label={t('menuLabel')}
        button={<Icon name="plus" />}
        buttonClassName={className}
        placement="above"
        entries={entries}
      />
      {open && (
        <Suspense fallback={null}>
          <PollDialog
            create={polls.create}
            onClose={() => {
              setOpen(false);
            }}
          />
        </Suspense>
      )}
    </>
  );
}
