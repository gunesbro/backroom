import { useId, useRef, useState, type SubmitEvent } from 'react';
import { Button, Dialog } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { customReminder, customReminderLatest, dateInputValue } from './reminder-times';
import { savedMessages } from './saved-messages';

/**
 * The dialog of "Özel zaman…": a date and a time in the browser's time zone, from 1 minute to a year ahead. The server
 * is sent the time as an ISO 8601 time with a zone; a time outside the range is refused here, with its reason.
 */
export function ReminderDialog({
  now,
  initial,
  onSubmit,
  onClose,
}: {
  /** The moment the dialog opened: the range is counted from it. */
  now: Date;
  /** The current reminder, to start from; none: the next full hour. */
  initial?: Date | undefined;
  onSubmit: (remindAt: string) => void;
  onClose: () => void;
}) {
  const t = useTranslate(savedMessages);
  const tMain = useTranslate(messages);
  const dateId = useId();
  const timeId = useId();
  const errorId = useId();
  const dateRef = useRef<HTMLInputElement>(null);
  const start = initial ?? new Date(now.getFullYear(), now.getMonth(), now.getDate(), now.getHours() + 1, 0);
  const [date, setDate] = useState(dateInputValue(start));
  const [time, setTime] = useState(
    `${String(start.getHours()).padStart(2, '0')}:${String(start.getMinutes()).padStart(2, '0')}`,
  );
  const [error, setError] = useState<'missing' | 'tooSoon' | 'tooFar' | undefined>();

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    const result = customReminder(date, time, new Date());
    if (!result.ok) {
      setError(result.reason);
      return;
    }

    onSubmit(result.remindAt);
  };

  const invalid = error !== undefined;
  return (
    <Dialog title={t('remindMe')} closeLabel={tMain('close')} onClose={onClose} initialFocus={dateRef}>
      <form className="ph-dialog__form" onSubmit={submit} noValidate>
        <div className="ph-dialog__body">
          <div className="ph-field">
            <label className="ph-field__label" htmlFor={dateId}>
              {t('reminderDate')}
            </label>
            <input
              ref={dateRef}
              id={dateId}
              className="ph-input"
              type="date"
              value={date}
              min={dateInputValue(now)}
              max={dateInputValue(customReminderLatest(now))}
              aria-invalid={invalid ? true : undefined}
              aria-describedby={invalid ? errorId : undefined}
              onChange={(event) => {
                setDate(event.target.value);
                setError(undefined);
              }}
            />
          </div>
          <div className="ph-field">
            <label className="ph-field__label" htmlFor={timeId}>
              {t('reminderTime')}
            </label>
            <input
              id={timeId}
              className="ph-input"
              type="time"
              value={time}
              aria-invalid={invalid ? true : undefined}
              aria-describedby={invalid ? errorId : undefined}
              onChange={(event) => {
                setTime(event.target.value);
                setError(undefined);
              }}
            />
            {error !== undefined && (
              <span id={errorId} className="ph-field__error" role="alert">
                {t(
                  error === 'missing'
                    ? 'reminderMissing'
                    : error === 'tooSoon'
                      ? 'reminderTooSoon'
                      : 'reminderTooFar',
                )}
              </span>
            )}
          </div>
          <p className="ph-muted">{t('remindNote')}</p>
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{tMain('cancel')}</Button>
          <Button type="submit" variant="primary">
            {t('setReminder')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
