import { Suspense, lazy, useMemo, useState } from 'react';
import { Icon, MenuButton, type MenuEntry } from '@backroom/ui';
import { useLocale, useTranslate } from '@/shared/locale';
import { scheduledMessages } from './scheduled-messages';
import './scheduled.css';
import { clockTime, mondayNine, sameDay, timeProblem, tomorrowNine } from './times';

const CustomTimeDialog = lazy(() =>
  import('./custom-time-dialog').then(({ CustomTimeDialog: dialog }) => ({ default: dialog })),
);

/** Who is outside working hours and when the last of them starts; the menu offers that time first. */
export type OffHours = { names: readonly string[]; nextStart: Date | undefined };

/**
 * "Gönderimi zamanla" (docs/design: MsgExtras, section 2): a menu next to the send button with the start of the
 * recipient's working day (only in a DM whose people are outside hours), tomorrow 09:00, Monday 09:00 and a custom time.
 * Times are the person's own wall clock (the browser's zone). `schedule` answers an error text, or nothing when it worked.
 */
export function ScheduleMenu({
  disabled,
  busy,
  offHours,
  schedule,
  onOpenChange,
}: {
  disabled: boolean;
  busy: boolean;
  offHours: OffHours | undefined;
  schedule: (time: Date) => Promise<string | undefined>;
  onOpenChange: (open: boolean) => void;
}) {
  const t = useTranslate(scheduledMessages);
  const locale = useLocale();
  // The presets are computed when the menu opens, so "tomorrow" is the day the person sees it.
  const [now, setNow] = useState(() => new Date());
  const [custom, setCustom] = useState(false);

  const entries = useMemo<MenuEntry[]>(() => {
    const choices: MenuEntry[] = [];
    const start = offHours?.nextStart;
    if (offHours && start && timeProblem(start, now) === undefined) {
      const [only] = offHours.names;
      choices.push({
        kind: 'item',
        id: 'off-hours',
        label:
          offHours.names.length === 1 && only !== undefined
            ? t('presetOffHoursOne', { name: only })
            : t('presetOffHoursMany'),
        detail: t('presetYourTime', { time: clockTime(start, locale) }),
        onSelect: () => {
          void schedule(start);
        },
      });
    }
    const tomorrow = tomorrowNine(now);
    choices.push({
      kind: 'item',
      id: 'tomorrow',
      label: t('presetTomorrow'),
      onSelect: () => {
        void schedule(tomorrow);
      },
    });
    const monday = mondayNine(now);
    // On a Sunday the next Monday is tomorrow: one entry says it.
    if (!sameDay(monday, tomorrow)) {
      choices.push({
        kind: 'item',
        id: 'monday',
        label: t('presetMonday'),
        onSelect: () => {
          void schedule(monday);
        },
      });
    }
    choices.push(
      { kind: 'separator', id: 'sep' },
      {
        kind: 'item',
        id: 'custom',
        label: t('presetCustom'),
        onSelect: () => {
          setCustom(true);
        },
      },
    );
    return [{ kind: 'group', id: 'schedule', label: t('schedule'), entries: choices }];
  }, [offHours, now, t, locale, schedule]);

  // The dialog stays mounted whatever the composer is doing: only the button that opens the menu is disabled while
  // a schedule is on its way, so a refusal shows inside the dialog with its value and focus kept.
  return (
    <>
      {disabled || busy ? (
        <button
          type="button"
          className="bm-schedule"
          disabled
          aria-label={t('schedule')}
          title={t('schedule')}
        >
          <Icon name="chevronDown" size={14} />
        </button>
      ) : (
        <MenuButton
          label={t('schedule')}
          button={<Icon name="chevronDown" size={14} />}
          buttonClassName="bm-schedule"
          placement="above"
          entries={entries}
          onOpenChange={(open) => {
            if (open) setNow(new Date());
            onOpenChange(open);
          }}
        />
      )}
      {custom && (
        <Suspense fallback={null}>
          <CustomTimeDialog
            title={t('customTitle')}
            submitLabel={t('submitSchedule')}
            onSubmit={schedule}
            onClose={() => {
              setCustom(false);
            }}
          />
        </Suspense>
      )}
    </>
  );
}
