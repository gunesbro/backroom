import { useId, useLayoutEffect, useRef, useState, type SubmitEvent } from 'react';
import { Button, Dialog } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { fromLocalInput, toLocalInput } from '../scheduled/times';
import {
  MAX_END_AHEAD_DAYS,
  MAX_OPTIONS,
  MIN_OPTIONS,
  validateDraft,
  type DraftProblems,
  type OptionRow,
} from './poll-draft';
import { pollMessages, type PollMessageKey } from './polls-messages';
import type { NewPoll, ResultsVisibility } from './types';
import './polls.css';

type Ends = 'none' | 'hour' | 'tomorrow' | 'week' | 'custom';

const ENDS: readonly { value: Ends; key: PollMessageKey }[] = [
  { value: 'tomorrow', key: 'endsTomorrow' },
  { value: 'hour', key: 'endsHour' },
  { value: 'week', key: 'endsWeek' },
  { value: 'none', key: 'endsNone' },
  { value: 'custom', key: 'endsCustom' },
];

const VISIBILITY: readonly { value: ResultsVisibility; key: PollMessageKey }[] = [
  { value: 'after_voting', key: 'resultsAfterVoting' },
  { value: 'always', key: 'resultsAlways' },
  { value: 'after_closing', key: 'resultsAfterClosing' },
];

/** 17:00 tomorrow in the browser's zone, built from calendar fields so a clock change never shifts it. */
function tomorrowFive(now: Date): Date {
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1, 17, 0, 0, 0);
}

function endTime(ends: Ends, custom: string, now: Date): Date | undefined {
  switch (ends) {
    case 'none':
      return undefined;
    case 'hour':
      return new Date(now.getTime() + 3_600_000);
    case 'week':
      return new Date(now.getFullYear(), now.getMonth(), now.getDate() + 7, now.getHours(), now.getMinutes());
    case 'tomorrow':
      return tomorrowFive(now);
    case 'custom':
      return fromLocalInput(custom);
  }
}

const blankRows = (): OptionRow[] => [
  { id: 1, text: '' },
  { id: 2, text: '' },
];

/**
 * "Anket oluştur" (docs/design: Poll): the question, 2 to 10 options (added, removed and moved with buttons and the
 * keyboard), the switches, who sees results and when it ends. Checked here with the server's limits; `create`
 * answers an error text to show in the dialog (the server's refusal), or nothing when it worked.
 */
export function PollDialog({
  create,
  onClose,
}: {
  create: (clientMessageId: string, poll: NewPoll) => Promise<string | undefined>;
  onClose: () => void;
}) {
  const t = useTranslate(pollMessages);
  const tMain = useTranslate(messages);
  const ids = { question: useId(), questionError: useId(), custom: useId(), customHint: useId() };
  const questionRef = useRef<HTMLInputElement>(null);
  const optionRefs = useRef(new Map<number, HTMLInputElement>());
  const moveRefs = useRef(new Map<string, HTMLButtonElement>());
  const nextId = useRef(3);
  // One id for the message of this dialog: a send that failed on the way can be repeated without a second poll.
  const [clientMessageId] = useState(() => crypto.randomUUID());
  const [question, setQuestion] = useState('');
  const [rows, setRows] = useState<OptionRow[]>(blankRows);
  const [multiple, setMultiple] = useState(false);
  const [anonymous, setAnonymous] = useState(false);
  const [visibility, setVisibility] = useState<ResultsVisibility>('after_voting');
  const [ends, setEnds] = useState<Ends>('tomorrow');
  const [custom, setCustom] = useState('');
  const [problems, setProblems] = useState<DraftProblems | undefined>();
  const [failure, setFailure] = useState<string | undefined>();
  const [moved, setMoved] = useState('');
  const [busy, setBusy] = useState(false);
  // The bounds of the custom picker are fixed while the dialog is open.
  const [opened] = useState(() => new Date());

  // Where the focus goes once the moved row is in place: the field it was moved from (with its caret), or the button
  // that was pressed (the other direction's at an end, where the pressed one is disabled now).
  const refocus = useRef<
    { id: number; from: 'field' | 'up' | 'down'; start: number | null; end: number | null } | undefined
  >(undefined);
  useLayoutEffect(() => {
    const target = refocus.current;
    if (!target) return;
    refocus.current = undefined;
    if (target.from === 'field') {
      const input = optionRefs.current.get(target.id);
      input?.focus();
      if (input && target.start !== null && target.end !== null)
        input.setSelectionRange(target.start, target.end);
      return;
    }

    const pressed = moveRefs.current.get(`${String(target.id)}:${target.from}`);
    const other = moveRefs.current.get(`${String(target.id)}:${target.from === 'up' ? 'down' : 'up'}`);
    (pressed && !pressed.disabled ? pressed : other)?.focus();
  }, [rows]);

  const move = (index: number, by: -1 | 1, from: 'up' | 'down' | HTMLInputElement) => {
    const to = index + by;
    const row = rows[index];
    if (!row || to < 0 || to >= rows.length) return;
    const next = [...rows];
    next.splice(index, 1);
    next.splice(to, 0, row);
    refocus.current =
      typeof from === 'string'
        ? { id: row.id, from, start: null, end: null }
        : { id: row.id, from: 'field', start: from.selectionStart, end: from.selectionEnd };
    setRows(next);
    setMoved(t('moved', { position: to + 1, count: next.length }));
  };

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (busy) return;
    const { problems: found, body } = validateDraft(
      {
        question,
        options: rows,
        multiple,
        anonymous,
        resultsVisibility: visibility,
        endsAt: endTime(ends, custom, new Date()),
      },
      new Date(),
    );
    setFailure(undefined);
    if (!body) {
      setProblems(found);
      // The first field that needs the person's attention takes the focus.
      const firstBad = rows.find((row) => found.option.has(row.id));
      if (found.question) questionRef.current?.focus();
      else if (firstBad) optionRefs.current.get(firstBad.id)?.focus();
      else if (found.options) {
        const blank = rows.find((row) => row.text.trim() === '');
        optionRefs.current.get((blank ?? rows[0])?.id ?? 0)?.focus();
      }
      return;
    }

    setProblems(undefined);
    setBusy(true);
    void create(clientMessageId, body).then((error) => {
      setBusy(false);
      if (error) setFailure(error);
      else onClose();
    });
  };

  const optionText = (row: OptionRow): string | undefined => {
    const problem = problems?.option.get(row.id);
    return problem === 'long'
      ? t('errorOptionLong')
      : problem === 'duplicate'
        ? t('errorOptionDuplicate')
        : undefined;
  };
  const questionError = problems?.question
    ? problems.question === 'empty'
      ? t('errorQuestion')
      : t('errorQuestionLong')
    : undefined;
  const endsError = problems?.ends
    ? t(
        problems.ends === 'soon'
          ? 'errorEndsSoon'
          : problems.ends === 'far'
            ? 'errorEndsFar'
            : 'errorEndsInvalid',
      )
    : undefined;

  return (
    <Dialog title={t('createTitle')} closeLabel={tMain('close')} onClose={onClose} initialFocus={questionRef}>
      <form className="ph-dialog__form" onSubmit={submit} noValidate>
        <div className="ph-dialog__body bm-pollform">
          <div className="ph-field">
            <label className="ph-field__label" htmlFor={ids.question}>
              {t('question')}
            </label>
            <input
              ref={questionRef}
              id={ids.question}
              className="ph-input"
              type="text"
              value={question}
              placeholder={t('questionPlaceholder')}
              aria-invalid={questionError ? true : undefined}
              aria-describedby={questionError ? ids.questionError : undefined}
              onChange={(event) => {
                setQuestion(event.target.value);
              }}
            />
            {questionError && (
              <span id={ids.questionError} className="ph-field__error" role="alert">
                {questionError}
              </span>
            )}
          </div>

          <fieldset className="bm-pollform__options">
            <legend className="ph-field__label">{t('options')}</legend>
            {problems?.options && (
              <span className="ph-field__error" role="alert">
                {t('errorOptionsFew')}
              </span>
            )}
            <ol className="bm-pollform__list">
              {rows.map((row, index) => {
                const error = optionText(row);
                const number = index + 1;
                const errorId = `${ids.question}-option-${String(row.id)}`;
                return (
                  <li key={row.id} className="bm-pollform__row">
                    <input
                      ref={(node) => {
                        if (node) optionRefs.current.set(row.id, node);
                        else optionRefs.current.delete(row.id);
                      }}
                      className="ph-input"
                      type="text"
                      aria-label={t('optionLabel', { number })}
                      placeholder={t('optionPlaceholder', { number })}
                      value={row.text}
                      aria-invalid={error ? true : undefined}
                      aria-describedby={error ? errorId : undefined}
                      onChange={(event) => {
                        const text = event.target.value;
                        setRows((current) => current.map((r) => (r.id === row.id ? { ...r, text } : r)));
                      }}
                      onKeyDown={(event) => {
                        // Alt+arrow moves the option, as the buttons do.
                        if (event.altKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
                          event.preventDefault();
                          move(index, event.key === 'ArrowUp' ? -1 : 1, event.currentTarget);
                        }
                      }}
                    />
                    <button
                      type="button"
                      className="bm-pollform__tool"
                      aria-label={t('moveUp', { number })}
                      title={t('moveUp', { number })}
                      disabled={index === 0}
                      ref={(node) => {
                        if (node) moveRefs.current.set(`${String(row.id)}:up`, node);
                        else moveRefs.current.delete(`${String(row.id)}:up`);
                      }}
                      onClick={() => {
                        move(index, -1, 'up');
                      }}
                    >
                      <span aria-hidden="true">↑</span>
                    </button>
                    <button
                      type="button"
                      className="bm-pollform__tool"
                      aria-label={t('moveDown', { number })}
                      title={t('moveDown', { number })}
                      disabled={index === rows.length - 1}
                      ref={(node) => {
                        if (node) moveRefs.current.set(`${String(row.id)}:down`, node);
                        else moveRefs.current.delete(`${String(row.id)}:down`);
                      }}
                      onClick={() => {
                        move(index, 1, 'down');
                      }}
                    >
                      <span aria-hidden="true">↓</span>
                    </button>
                    <button
                      type="button"
                      className="bm-pollform__tool"
                      aria-label={t('removeOption', { number })}
                      title={t('removeOption', { number })}
                      disabled={rows.length <= MIN_OPTIONS}
                      onClick={() => {
                        setRows((current) => current.filter((r) => r.id !== row.id));
                        // The field above takes the focus (or the first), so the keyboard is not lost with the row.
                        const near = rows[index > 0 ? index - 1 : 1];
                        queueMicrotask(() => {
                          if (near) optionRefs.current.get(near.id)?.focus();
                        });
                      }}
                    >
                      <span aria-hidden="true">×</span>
                    </button>
                    {error && (
                      <span id={errorId} className="ph-field__error bm-pollform__error" role="alert">
                        {error}
                      </span>
                    )}
                  </li>
                );
              })}
            </ol>
            <button
              type="button"
              className="bm-pollform__add"
              disabled={rows.length >= MAX_OPTIONS}
              onClick={() => {
                const id = nextId.current++;
                setRows((current) => [...current, { id, text: '' }]);
                queueMicrotask(() => optionRefs.current.get(id)?.focus());
              }}
            >
              {t('addOption')}
            </button>
            <span className="bm-sr-only" role="status">
              {moved}
            </span>
          </fieldset>

          <Switch label={t('multiple')} hint={t('multipleHint')} checked={multiple} onChange={setMultiple} />
          <Switch
            label={t('anonymous')}
            hint={t('anonymousHint')}
            checked={anonymous}
            onChange={setAnonymous}
          />

          <div className="bm-pollform__line">
            <div className="bm-pollform__what">
              <label htmlFor={`${ids.question}-results`}>{t('results')}</label>
              <small id={`${ids.question}-results-hint`}>{t('resultsHint')}</small>
            </div>
            <select
              id={`${ids.question}-results`}
              className="bm-pollform__select"
              value={visibility}
              aria-describedby={`${ids.question}-results-hint`}
              onChange={(event) => {
                setVisibility(event.target.value as ResultsVisibility);
              }}
            >
              {VISIBILITY.map((item) => (
                <option key={item.value} value={item.value}>
                  {t(item.key)}
                </option>
              ))}
            </select>
          </div>

          <div className="bm-pollform__line">
            <div className="bm-pollform__what">
              <label htmlFor={`${ids.question}-ends`}>{t('ends')}</label>
            </div>
            <select
              id={`${ids.question}-ends`}
              className="bm-pollform__select"
              value={ends}
              onChange={(event) => {
                const next = event.target.value as Ends;
                setEnds(next);
                setProblems(undefined);
                // The picker starts at tomorrow 17:00, inside the allowed range.
                if (next === 'custom' && custom === '') setCustom(toLocalInput(tomorrowFive(opened)));
              }}
            >
              {ENDS.map((item) => (
                <option key={item.value} value={item.value}>
                  {t(item.key)}
                </option>
              ))}
            </select>
          </div>
          {ends === 'custom' && (
            <div className="ph-field">
              <label className="ph-field__label" htmlFor={ids.custom}>
                {t('endsCustomLabel')}
              </label>
              <input
                id={ids.custom}
                type="datetime-local"
                value={custom}
                min={toLocalInput(new Date(opened.getTime() + 5 * 60_000))}
                max={toLocalInput(new Date(opened.getTime() + MAX_END_AHEAD_DAYS * 86_400_000))}
                aria-invalid={endsError ? true : undefined}
                aria-describedby={endsError ? `${ids.customHint} ${ids.custom}-error` : ids.customHint}
                onChange={(event) => {
                  setCustom(event.target.value);
                  setProblems(undefined);
                }}
              />
              <span id={ids.customHint} className="bm-hint">
                {t('endsHint')}
              </span>
            </div>
          )}
          {endsError && (
            <span id={`${ids.custom}-error`} className="ph-field__error" role="alert">
              {endsError}
            </span>
          )}
          {failure && (
            <p className="ph-field__error" role="alert">
              {failure}
            </p>
          )}
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{t('cancel')}</Button>
          <Button type="submit" variant="primary" disabled={busy}>
            {t('submit')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

/** A switch with its explanation (docs/design: Poll); a checkbox with the switch role, so every browser and reader knows it. */
function Switch({
  label,
  hint,
  checked,
  onChange,
}: {
  label: string;
  hint: string;
  checked: boolean;
  onChange: (value: boolean) => void;
}) {
  const id = useId();
  return (
    <div className="bm-pollform__line">
      <div className="bm-pollform__what">
        <label htmlFor={id}>{label}</label>
        <small id={`${id}-hint`}>{hint}</small>
      </div>
      <input
        id={id}
        type="checkbox"
        role="switch"
        className="bm-switch"
        checked={checked}
        aria-describedby={`${id}-hint`}
        onChange={(event) => {
          onChange(event.target.checked);
        }}
      />
    </div>
  );
}
