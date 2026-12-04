import { act, render, renderHook, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient, RealtimeEvents } from '@backroom/realtime';
import { LocaleContext } from '@/shared/locale';
import { TypingIndicator } from './typing-indicator';
import { TYPING_EXPIRES_MS, useNotifyTyping, useTyping } from './use-typing';

function fakeClient() {
  const listeners = new Map<string, Set<(payload: unknown) => void>>();
  const client = {
    typing: vi.fn(),
    on: (event: string, listener: (payload: unknown) => void) => {
      const set = listeners.get(event) ?? new Set<(payload: unknown) => void>();
      listeners.set(event, set);
      set.add(listener);
      return () => set.delete(listener);
    },
  };
  const emit = <K extends keyof RealtimeEvents>(event: K, payload: RealtimeEvents[K]) => {
    for (const listener of [...(listeners.get(event) ?? [])]) listener(payload);
  };
  const count = () => [...listeners.values()].reduce((sum, set) => sum + set.size, 0);
  return { client: client as unknown as RealtimeClient, spy: client, emit, count };
}

const typingEvent = (accountId: string, conversationId = 'c1', threadId: string | null = null) => ({
  orgId: 'o1',
  conversationId,
  threadId,
  accountId,
});

function setup(props: { conversationId?: string; enabled?: boolean } = {}) {
  const fake = fakeClient();
  const view = renderHook(
    ({ conversationId, enabled }) =>
      useTyping({ client: fake.client, orgId: 'o1', conversationId, ownAccountId: 'me', enabled }),
    { initialProps: { conversationId: props.conversationId ?? 'c1', enabled: props.enabled ?? true } },
  );
  return { ...fake, ...view };
}

describe('useTyping', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('UserTyping_FromOthers_ListsThemInTheOrderTheyStarted', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
      emit('UserTyping', typingEvent('b'));
      emit('UserTyping', typingEvent('a'));
    });

    expect(result.current).toEqual(['a', 'b']);
  });

  it('UserTyping_FromTheOwnAccountOrAThreadOrAnotherConversation_IsIgnored', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('me'));
      emit('UserTyping', typingEvent('a', 'c1', 't1'));
      emit('UserTyping', typingEvent('a', 'c2'));
      emit('UserTyping', { ...typingEvent('a'), orgId: 'o2' });
    });

    expect(result.current).toEqual([]);
  });

  it('Expiry_SevenSecondsAfterTheLastEvent_RemovesEachPersonWithOneTimer', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
    });
    act(() => {
      vi.advanceTimersByTime(3000);
      emit('UserTyping', typingEvent('b'));
      emit('UserTyping', typingEvent('a'));
    });
    expect(vi.getTimerCount()).toBe(1);

    act(() => {
      vi.advanceTimersByTime(TYPING_EXPIRES_MS - 1);
    });
    expect(result.current).toEqual(['a', 'b']);
    act(() => {
      vi.advanceTimersByTime(1);
    });
    expect(result.current).toEqual([]);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('Expiry_WhenOneCallIsDropped_KeepsTheLineVisibleThroughASixPointSixSecondGap', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
      vi.advanceTimersByTime(6600);
    });
    expect(result.current).toEqual(['a']);
    act(() => {
      emit('UserTyping', typingEvent('a'));
      vi.advanceTimersByTime(6600);
    });
    expect(result.current).toEqual(['a']);
  });

  it('Expiry_OfTheFirstPerson_KeepsTheOneWhoTypedLater', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
      vi.advanceTimersByTime(3000);
      emit('UserTyping', typingEvent('b'));
      vi.advanceTimersByTime(4000);
    });

    expect(result.current).toEqual(['b']);
  });

  it('MessagePosted_ByATypingPerson_RemovesThemAtOnce', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
      emit('UserTyping', typingEvent('b'));
    });
    act(() => {
      emit('MessagePosted.v2', {
        orgId: 'o1',
        conversationId: 'c1',
        changeSeq: 1,
        epoch: 'e1',
        message: { authorAccountId: 'a' },
      } as RealtimeEvents['MessagePosted.v2']);
    });

    expect(result.current).toEqual(['b']);
  });

  it('ConversationSwitch_ShowsNobodyAndReleasesTheListeners', () => {
    const { result, emit, rerender, count } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
    });
    rerender({ conversationId: 'c2', enabled: true });

    expect(result.current).toEqual([]);
    act(() => {
      emit('UserTyping', typingEvent('a', 'c1'));
    });
    expect(result.current).toEqual([]);
    expect(count()).toBe(2);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('Unmount_ReleasesTheListenersAndTheTimer', () => {
    const { emit, unmount, count } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
    });
    unmount();

    expect(count()).toBe(0);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('NotifyTyping_WhenEnabled_CallsTheClient_AndWhenOffDoesNothing', () => {
    const on = fakeClient();
    renderHook(() => useNotifyTyping(on.client, 'o1', 'c1', true)).result.current();
    expect(on.spy.typing).toHaveBeenCalledWith('o1', 'c1');

    const off = fakeClient();
    renderHook(() => useNotifyTyping(off.client, 'o1', 'c1', false)).result.current();
    expect(off.spy.typing).not.toHaveBeenCalled();

    const idle = setup({ enabled: false });
    act(() => {
      idle.emit('UserTyping', typingEvent('a'));
    });
    expect(idle.result.current).toEqual([]);
  });
});

describe('TypingIndicator', () => {
  const names: Record<string, string> = { a: 'Ayşe', b: 'Bora', c: 'Can' };
  const nameOf = (id: string) => names[id] ?? id;
  function draw(locale: 'en' | 'tr' = 'tr') {
    const fake = fakeClient();
    const view = render(
      <LocaleContext.Provider value={locale}>
        <TypingIndicator
          client={fake.client}
          orgId="o1"
          conversationId="c1"
          ownAccountId="me"
          nameOf={nameOf}
        />
      </LocaleContext.Provider>,
    );
    const say = (...ids: string[]) => {
      act(() => {
        for (const id of ids) fake.emit('UserTyping', typingEvent(id));
      });
    };
    const line = () => view.container.querySelector('.bm-typing__text')?.textContent;
    return { ...fake, say, line };
  }

  it('Typing_OneTwoOrMorePeople_ShowsTheTexts', () => {
    const tr = draw();
    tr.say('a');
    expect(tr.line()).toBe('Ayşe yazıyor…');
    tr.say('b');
    expect(tr.line()).toBe('Ayşe ve Bora yazıyor…');
    tr.say('c');
    expect(tr.line()).toBe('Birkaç kişi yazıyor…');
  });

  it('Typing_InEnglish_ShowsTheEnglishTexts', () => {
    const en = draw('en');
    en.say('a');
    expect(en.line()).toBe('Ayşe is typing…');
    en.say('b');
    expect(en.line()).toBe('Ayşe and Bora are typing…');
    en.say('c');
    expect(en.line()).toBe('Several people are typing…');
  });

  it('Announcement_ChangesWhileTyping_IsSaidOnceAndClearedWhenNobodyTypes', () => {
    const en = draw('en');
    const region = () => screen.getByRole('status').textContent;
    en.say('a');
    expect(region()).toBe('Ayşe is typing…');

    en.say('b');
    expect(region()).toBe('Ayşe is typing…');
    act(() => {
      en.emit('MessagePosted.v2', {
        orgId: 'o1',
        conversationId: 'c1',
        changeSeq: 1,
        epoch: 'e1',
        message: { authorAccountId: 'a' },
      } as RealtimeEvents['MessagePosted.v2']);
      en.emit('MessagePosted.v2', {
        orgId: 'o1',
        conversationId: 'c1',
        changeSeq: 1,
        epoch: 'e1',
        message: { authorAccountId: 'b' },
      } as RealtimeEvents['MessagePosted.v2']);
    });
    expect(region()).toBe('');
    en.say('b');
    expect(region()).toBe('Bora is typing…');
  });
});
