import { useId, useRef, useState, type SubmitEvent } from 'react';
import { Button, Dialog } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { scheduledMessages } from './scheduled-messages';
import { MAX_AHEAD_DAYS, fromLocalInput, timeProblem, toLocalInput, tomorrowNine } from './times';

/**
 * Asks for a time from 1 minute to 120 days ahead, in the person's own zone ("Özel zaman…"; also the new time of a
 * scheduled message). `onSubmit` answers an error text to show here, or nothing when it worked (the dialog then closes).
 */
export function CustomTimeDialog({
  title,
  submitLabel,
  initial,
  onSubmit,
  onClose,
}: {
  title: string;
  submitLabel: string;
  /** The time to start with; tomorrow 09:00 when absent. */
  initial?: Date | undefined;
  onSubmit: (time: Date) => Promise<string | undefined>;
  onClose: () => void;
}) {
  const t = useTranslate(scheduledMessages);
  const tMain = useTranslate(messages);
  const inputId = useId();
  const hintId = useId();
  const errorId = useId();
  const inputRef = useRef<HTMLInputElement>(null);
  // Fixed while the dialog is open: the bounds of the picker, and what "now" means for the first start.
  const [opened] = useState(() => new Date());
  const [value, setValue] = useState(() => toLocalInput(initial ?? tomorrowNine(opened)));
  const [error, setError] = useState<string | undefined>();
  const [busy, setBusy] = useState(false);

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (busy) return;
    const time = fromLocalInput(value);
    // Checked against the clock of the moment the person confirms, as the server does.
    const problem = timeProblem(time, new Date());
    if (problem) {
      setError(t(problem === 'soon' ? 'customSoon' : problem === 'far' ? 'customFar' : 'customInvalid'));
      return;
    }

    setBusy(true);
    setError(undefined);
    void onSubmit(time).then((failure) => {
      setBusy(false);
      if (failure) setError(failure);
      else onClose();
    });
  };

  return (
    <Dialog title={title} closeLabel={tMain('close')} onClose={onClose} initialFocus={inputRef}>
      <form className="ph-dialog__form" onSubmit={submit} noValidate>
        <div className="ph-dialog__body">
          <div className="ph-field">
            <label className="ph-field__label" htmlFor={inputId}>
              {t('customLabel')}
            </label>
            <input
              ref={inputRef}
              id={inputId}
              type="datetime-local"
              value={value}
              min={toLocalInput(opened)}
              max={toLocalInput(new Date(opened.getTime() + MAX_AHEAD_DAYS * 86_400_000))}
              required
              aria-invalid={error ? true : undefined}
              aria-describedby={error ? `${hintId} ${errorId}` : hintId}
              onChange={(event) => {
                setValue(event.target.value);
                setError(undefined);
              }}
            />
            <span id={hintId} className="bm-hint">
              {t('customHint')}
            </span>
            {error && (
              <span id={errorId} className="ph-field__error" role="alert">
                {error}
              </span>
            )}
          </div>
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{tMain('cancel')}</Button>
          <Button type="submit" variant="primary" disabled={busy}>
            {submitLabel}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
