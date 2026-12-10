import { useEffect, useId, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Button, Dialog } from '@backroom/ui';
import { formatMessageTime } from '@backroom/i18n';
import { useLocale, useTranslate } from '@/shared/locale';
import { ApiError } from '@/shared/http';
import type { Message } from '../api';
import { messages } from '../messages';
import { notePollVersion, setPollOnScreen } from './poll-live';
import { changeVote, closePoll, pollKey, usePoll, useVoters, votersKey } from './poll-queries';
import { usePolls, type PollsContextValue } from './polls-context';
import { pollErrorText } from './polls-errors';
import { pollMessages } from './polls-messages';
import type { Poll } from './types';
import './polls.css';

/** Whether the element is on screen, for the poll rule of live events; without the observer (old test engines) it counts as shown. */
function useOnScreen(ref: { readonly current: Element | null }): boolean {
  const [shown, setShown] = useState(() => typeof IntersectionObserver === 'undefined');
  useEffect(() => {
    const element = ref.current;
    if (!element || typeof IntersectionObserver === 'undefined') return;
    const observer = new IntersectionObserver((entries) => {
      const last = entries.at(-1);
      if (last) setShown(last.isIntersecting);
    });
    observer.observe(element);
    return () => {
      observer.disconnect();
    };
  }, [ref]);
  return shown;
}

/**
 * The poll of a `poll` message (docs/design: Poll): the question, the options to vote on with their bars when this
 * reader may see the results, and the footer. It reads `GET /polls/{id}` once it has been on screen, and again when
 * the server says it changed and the row is on screen.
 */
export function PollRow({ message }: { message: Message }) {
  const polls = usePolls();
  if (!polls) return <p className="bm-text">{message.text}</p>;
  return <PollCard message={message} polls={polls} />;
}

function PollCard({ message, polls }: { message: Message; polls: PollsContextValue }) {
  const { api, orgId, conversationId, ownAccountId } = polls;
  const t = useTranslate(pollMessages);
  const tMain = useTranslate(messages);
  const locale = useLocale();
  const queryClient = useQueryClient();
  const rootRef = useRef<HTMLDivElement>(null);
  const shown = useOnScreen(rootRef);
  // Read once it has been on screen; it stays read after (live events and the row's own changes keep it current).
  const [seen, setSeen] = useState(false);
  if (shown && !seen) setSeen(true);
  const query = usePoll(queryClient, api, orgId, conversationId, message.id, seen);
  const poll = query.data;
  const questionId = useId();
  const hintId = useId();
  const [error, setError] = useState<string | undefined>();
  const [status, setStatus] = useState('');
  const [confirmClose, setConfirmClose] = useState(false);
  const [closing, setClosing] = useState(false);
  const [now] = useState(() => new Date());
  // The number of the poll's own latest answer: a change that is not that one was somebody else's.
  const ownVersion = useRef(0);

  // The registry the live rule reads: this poll is on screen while the row is.
  useEffect(() => {
    if (!shown) return;
    setPollOnScreen(orgId, message.id, true);
    return () => {
      setPollOnScreen(orgId, message.id, false);
    };
  }, [shown, orgId, message.id]);

  // Coming into view with a change heard meanwhile: read it now.
  useEffect(() => {
    if (
      shown &&
      seen &&
      queryClient.getQueryState(pollKey(orgId, conversationId, message.id))?.isInvalidated
    ) {
      void query.refetch();
    }
    // Only when the row comes into view.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shown]);

  // A message page that carries a newer number than the poll held says the poll changed too.
  const messageVersion = message.versionSeq;
  useEffect(() => {
    if (messageVersion !== undefined)
      notePollVersion(queryClient, orgId, conversationId, message.id, messageVersion);
  }, [queryClient, orgId, conversationId, message.id, messageVersion]);

  // The results changed under the reader's eyes (not by their own vote): a live region says so. Only what the reader
  // sees counts: a new number with the same results (a reaction or a pin on the message) says nothing.
  const lastShown = useRef<{ version: number; shown: string } | undefined>(undefined);
  useEffect(() => {
    if (!poll) return;
    const shownNow = JSON.stringify([
      poll.closed,
      poll.resultsVisible,
      poll.voterCount,
      poll.options.map((option) => option.voteCount),
    ]);
    const before = lastShown.current;
    lastShown.current = { version: poll.versionSeq, shown: shownNow };
    if (
      before !== undefined &&
      poll.versionSeq > before.version &&
      poll.versionSeq !== ownVersion.current &&
      shownNow !== before.shown
    ) {
      setStatus(poll.closed ? t('closedNotice') : t('changed'));
    }
  }, [poll, t]);

  const fail = (failure: unknown) => {
    // A failed newest change has put the old choice back and read the poll again (a `409 poll_closed` shows closed).
    setError(pollErrorText(failure, t, tMain, locale));
  };

  if (!poll) {
    return (
      <div ref={rootRef} className="bm-poll" aria-busy={query.isPending}>
        <p className="bm-poll__question">{message.text}</p>
        {query.isError ? (
          <p className="bm-poll__note" role="alert">
            {query.error instanceof ApiError && query.error.status === 404 ? t('errorGone') : t('loadFailed')}{' '}
            <button
              type="button"
              className="bm-poll__link"
              onClick={() => {
                void query.refetch();
              }}
            >
              {t('retry')}
            </button>
          </p>
        ) : (
          <p className="bm-poll__note">{t('loading')}</p>
        )}
      </div>
    );
  }

  const isCreator = ownAccountId !== undefined && message.authorAccountId === ownAccountId;
  const open = !poll.closed;
  const mine = new Set(poll.myOptionIds);
  const counted = poll.resultsVisible;
  const total = counted ? poll.options.reduce((sum, option) => sum + (option.voteCount ?? 0), 0) : 0;

  const choose = (optionId: number, checked: boolean) => {
    setError(undefined);
    setStatus('');
    const next = poll.multiple
      ? poll.options.map((o) => o.optionId).filter((id) => (id === optionId ? checked : mine.has(id)))
      : [optionId];
    changeVote(queryClient, api, orgId, conversationId, message.id, next, {
      debounce: !poll.multiple,
    }).then((answer) => {
      if (answer) ownVersion.current = answer.versionSeq;
      if (answer && next.length === 0) setStatus(t('withdrawn'));
    }, fail);
  };
  const withdraw = () => {
    setError(undefined);
    changeVote(queryClient, api, orgId, conversationId, message.id, []).then((answer) => {
      if (!answer) return;
      ownVersion.current = answer.versionSeq;
      setStatus(t('withdrawn'));
    }, fail);
  };
  const close = () => {
    setClosing(true);
    setError(undefined);
    closePoll(queryClient, api, orgId, conversationId, message.id).then(
      (answer) => {
        ownVersion.current = answer.versionSeq;
        setClosing(false);
        setConfirmClose(false);
        setStatus(t('closedNotice'));
      },
      (failure: unknown) => {
        setClosing(false);
        setConfirmClose(false);
        fail(failure);
      },
    );
  };

  const when = formatMessageTime(new Date(poll.closedAt ?? poll.closesAt), locale, now);
  const whenText = open ? t('closesAt', { when }) : t('closedAt', { when });
  const votedText = counted
    ? (poll.voterCount ?? 0) === 0
      ? t('noVotesYet')
      : (poll.voterCount ?? 0) === 1
        ? t('votedOne')
        : t('votedMany', { count: poll.voterCount ?? 0 })
    : poll.resultsVisibility === 'after_closing'
      ? t('hiddenAfterClosing')
      : t('hiddenAfterVoting');

  return (
    <div ref={rootRef} className="bm-poll">
      <div className="bm-poll__head">
        <b id={questionId} className="bm-poll__question">
          {poll.question}
        </b>
        {poll.multiple && <span className="bm-poll__tag">{t('multiple')}</span>}
        {poll.anonymous && <span className="bm-poll__tag">{t('tagAnonymous')}</span>}
        {!open && <span className="bm-poll__tag bm-poll__tag--closed">{t('tagClosed')}</span>}
      </div>
      <span id={hintId} className="bm-sr-only">
        {poll.multiple ? t('choicesMultiple') : t('choicesSingle')}
      </span>
      <div
        className="bm-poll__options"
        role={poll.multiple ? 'group' : 'radiogroup'}
        aria-labelledby={questionId}
        aria-describedby={hintId}
      >
        {poll.options.map((option) => {
          const count = option.voteCount ?? 0;
          const percent = counted && total > 0 ? Math.round((count * 100) / total) : 0;
          const resultId = `${hintId}-${String(option.optionId)}`;
          const checked = mine.has(option.optionId);
          return (
            <div key={option.optionId} className="bm-poll__item">
              <label className={`bm-poll__option${checked ? ' bm-poll__option--mine' : ''}`}>
                {counted && (
                  <span
                    className="bm-poll__fill"
                    style={{ inlineSize: `${String(percent)}%` }}
                    aria-hidden="true"
                  />
                )}
                <input
                  type={poll.multiple ? 'checkbox' : 'radio'}
                  name={`${hintId}-choice`}
                  className="bm-poll__input"
                  checked={checked}
                  disabled={!open}
                  aria-describedby={resultId}
                  onChange={(event) => {
                    choose(option.optionId, event.target.checked);
                  }}
                />
                <span className="bm-poll__text">{option.text}</span>
                {counted && (
                  <span className="bm-poll__pct" aria-hidden="true">
                    {percent}%
                  </span>
                )}
              </label>
              <span id={resultId} className="bm-sr-only">
                {counted ? t('optionResult', { percent, count }) : t('optionResultHidden')}
              </span>
              {counted && !poll.anonymous && count > 0 && (
                <Voters poll={poll} optionId={option.optionId} optionText={option.text} polls={polls} />
              )}
            </div>
          );
        })}
      </div>
      <p className="bm-poll__foot">
        <span>
          {votedText} · {whenText}
        </span>
        {open && poll.myOptionIds.length > 0 && (
          <button type="button" className="bm-poll__link" onClick={withdraw}>
            {t('withdraw')}
          </button>
        )}
        {open && isCreator && (
          <button
            type="button"
            className="bm-poll__link"
            onClick={() => {
              setConfirmClose(true);
            }}
          >
            {t('closePoll')}
          </button>
        )}
      </p>
      {error && (
        <p className="bm-poll__note bm-poll__note--error" role="alert">
          {error}
        </p>
      )}
      <span className="bm-sr-only" role="status">
        {status}
      </span>
      {confirmClose && (
        <Dialog
          title={t('closeTitle')}
          closeLabel={tMain('close')}
          onClose={() => {
            if (!closing) setConfirmClose(false);
          }}
        >
          <div className="ph-dialog__body">
            <p>{poll.anonymous ? t('closeBodyAnonymous') : t('closeBody')}</p>
          </div>
          <div className="ph-dialog__foot">
            <Button
              onClick={() => {
                setConfirmClose(false);
              }}
              disabled={closing}
            >
              {t('cancel')}
            </Button>
            <Button variant="primary" onClick={close} disabled={closing}>
              {t('closeConfirm')}
            </Button>
          </div>
        </Dialog>
      )}
    </div>
  );
}

/** The people who voted for an option (a poll that is not anonymous), read when the list is opened, page by page. */
function Voters({
  poll,
  optionId,
  optionText,
  polls,
}: {
  poll: Poll;
  optionId: number;
  optionText: string;
  polls: PollsContextValue;
}) {
  const t = useTranslate(pollMessages);
  const tMain = useTranslate(messages);
  const locale = useLocale();
  const listId = useId();
  const [open, setOpen] = useState(false);
  const voters = useVoters(polls.api, polls.orgId, polls.conversationId, poll.messageId, optionId, open);
  // The poll changed since the list was read: an open list is read again.
  const queryClient = useQueryClient();
  const version = useRef(poll.versionSeq);
  useEffect(() => {
    if (version.current === poll.versionSeq) return;
    version.current = poll.versionSeq;
    void queryClient.invalidateQueries({
      queryKey: votersKey(polls.orgId, polls.conversationId, poll.messageId, optionId),
      refetchType: open ? 'active' : 'none',
    });
  }, [poll.versionSeq, poll.messageId, optionId, open, polls.orgId, polls.conversationId, queryClient]);
  const items = voters.data?.pages.flatMap((page) => page.items) ?? [];
  return (
    <div className="bm-poll__voters">
      <button
        type="button"
        className="bm-poll__link"
        aria-expanded={open}
        aria-controls={listId}
        onClick={() => {
          setOpen((value) => !value);
        }}
      >
        {open ? t('hideVoters') : t('showVoters')}
        <span className="bm-sr-only"> · {optionText}</span>
      </button>
      <div id={listId} hidden={!open}>
        {open && (
          <>
            {voters.isError ? (
              <p className="bm-poll__note bm-poll__note--error" role="alert">
                {pollErrorText(voters.error, t, tMain, locale)}
              </p>
            ) : voters.isPending ? (
              <p className="bm-poll__note">{t('loading')}</p>
            ) : items.length === 0 ? (
              <p className="bm-poll__note">{t('votersEmpty')}</p>
            ) : (
              <ul className="bm-poll__voterlist" aria-label={t('votersOf', { option: optionText })}>
                {items.map((voter) => (
                  <li key={voter.accountId}>
                    {voter.accountId === polls.ownAccountId ? t('you') : polls.nameOf(voter.accountId)}
                  </li>
                ))}
              </ul>
            )}
            {voters.hasNextPage && (
              <button
                type="button"
                className="bm-poll__link"
                disabled={voters.isFetchingNextPage}
                onClick={() => {
                  void voters.fetchNextPage();
                }}
              >
                {t('votersMore')}
              </button>
            )}
          </>
        )}
      </div>
    </div>
  );
}
