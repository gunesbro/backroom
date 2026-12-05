import type { MenuEntry } from '@backroom/ui';
import type { Message } from '../api';
import type { ReminderPreset } from './reminder-times';
import type { SavedMessageKey } from './saved-messages';
import type { MessageSaving } from './types';

type Translate = (key: SavedMessageKey, values?: Readonly<Record<string, string | number>>) => string;

const PRESETS: readonly { preset: ReminderPreset; label: SavedMessageKey }[] = [
  { preset: 'in20Minutes', label: 'remind20Minutes' },
  { preset: 'in1Hour', label: 'remind1Hour' },
  { preset: 'tomorrow', label: 'remindTomorrow' },
  { preset: 'nextWeek', label: 'remindNextWeek' },
];

/**
 * The entries of a message's save menu (docs/design: MsgExtras, "Mesajı hatırlat"): save or remove, then the reminder
 * choices as their own group, and "clear" while a reminder is pending. Built only for the one message under the pointer.
 */
export function savedMenuEntries(message: Message, saving: MessageSaving, t: Translate): MenuEntry[] {
  const saved = message.saved !== undefined;
  const reminder: MenuEntry[] = PRESETS.map(({ preset, label }) => ({
    kind: 'item',
    id: `remind-${preset}`,
    label: t(label),
    onSelect: () => {
      saving.remind(message, preset);
    },
  }));
  reminder.push({
    kind: 'item',
    id: 'remind-custom',
    label: t('remindCustom'),
    onSelect: () => {
      saving.custom(message);
    },
  });
  if (message.saved?.remindAt !== undefined) {
    reminder.push({
      kind: 'item',
      id: 'remind-clear',
      label: t('clearReminder'),
      danger: true,
      onSelect: () => {
        saving.clearReminder(message);
      },
    });
  }

  return [
    {
      kind: 'item',
      id: 'toggle-saved',
      label: t(saved ? 'unsaveMessage' : 'saveMessage'),
      onSelect: () => {
        saving.toggle(message);
      },
    },
    { kind: 'separator', id: 'saved-separator' },
    { kind: 'group', id: 'remind', label: t('remindMe'), entries: reminder },
  ];
}
