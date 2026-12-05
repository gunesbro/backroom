import { useId, useRef, useState, type SubmitEvent } from 'react';
import { Button, Dialog } from '@backroom/ui';
import { useTranslate } from '@/shared/locale';
import { messages } from '../messages';
import { normalizeSectionName, sectionNameProblem } from './section-name';
import { sidebarMessages } from './sidebar-messages';

/** Asks for the name of a new section, or of an existing one (rename). The change is applied at once and undone if it fails. */
export function SectionNameDialog({
  mode,
  initialName = '',
  onSubmit,
  onClose,
}: {
  mode: 'create' | 'rename';
  initialName?: string;
  onSubmit: (name: string) => void;
  onClose: () => void;
}) {
  const t = useTranslate(sidebarMessages);
  const tMain = useTranslate(messages);
  const inputId = useId();
  const errorId = useId();
  const inputRef = useRef<HTMLInputElement>(null);
  const [name, setName] = useState(initialName);
  const [invalid, setInvalid] = useState(false);

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (sectionNameProblem(name)) {
      setInvalid(true);
      return;
    }

    onSubmit(normalizeSectionName(name));
    onClose();
  };

  return (
    <Dialog
      title={t(mode === 'create' ? 'newSectionTitle' : 'renameSectionTitle')}
      closeLabel={tMain('close')}
      onClose={onClose}
      initialFocus={inputRef}
    >
      <form className="ph-dialog__form" onSubmit={submit} noValidate>
        <div className="ph-dialog__body">
          <div className="ph-field">
            <label className="ph-field__label" htmlFor={inputId}>
              {t('sectionName')}
            </label>
            <input
              ref={inputRef}
              id={inputId}
              value={name}
              autoComplete="off"
              required
              aria-invalid={invalid ? true : undefined}
              aria-describedby={invalid ? errorId : undefined}
              onChange={(event) => {
                setName(event.target.value);
                setInvalid(false);
              }}
            />
            {invalid && (
              <span id={errorId} className="ph-field__error" role="alert">
                {t('sectionNameInvalid')}
              </span>
            )}
          </div>
        </div>
        <div className="ph-dialog__foot">
          <Button onClick={onClose}>{tMain('cancel')}</Button>
          <Button type="submit" variant="primary">
            {mode === 'create' ? tMain('create') : t('save')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
