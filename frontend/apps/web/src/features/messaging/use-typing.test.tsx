import { act, render, renderHook, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { RealtimeClient, RealtimeEvents } from '@backroom/realtime';
import { LocaleContext } from '@/shared/locale';
import { TypingIndicator } from './typing-indicator';
import { TYPING_EXPIRES_MS, useTyping } from './use-typing';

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

    expect(result.current.typing).toEqual(['a', 'b']);
  });

  it('UserTyping_FromTheOwnAccountOrAThreadOrAnotherConversation_IsIgnored', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('me'));
      emit('UserTyping', typingEvent('a', 'c1', 't1'));
      emit('UserTyping', typingEvent('a', 'c2'));
      emit('UserTyping', { ...typingEvent('a'), orgId: 'o2' });
    });

    expect(result.current.typing).toEqual([]);
  });

  it('Expiry_FiveSecondsAfterTheLastEvent_RemovesEachPersonWithOneTimer', () => {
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
    expect(result.current.typing).toEqual(['a', 'b']);
    act(() => {
      vi.advanceTimersByTime(1);
    });
    expect(result.current.typing).toEqual([]);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('Expiry_OfTheFirstPerson_KeepsTheOneWhoTypedLater', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
      vi.advanceTimersByTime(3000);
      emit('UserTyping', typingEvent('b'));
      vi.advanceTimersByTime(2000);
    });

    expect(result.current.typing).toEqual(['b']);
  });

  it('MessagePosted_ByATypingPerson_RemovesThemAtOnce', () => {
    const { result, emit } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
      emit('UserTyping', typingEvent('b'));
    });
    act(() => {
      emit('MessagePosted', {
        orgId: 'o1',
        channelId: 'c1',
        message: { authorAccountId: 'a' },
      } as RealtimeEvents['MessagePosted']);
    });

    expect(result.current.typing).toEqual(['b']);
  });

  it('ConversationSwitch_ShowsNobodyAndReleasesTheListeners', () => {
    const { result, emit, rerender, count } = setup();
    act(() => {
      emit('UserTyping', typingEvent('a'));
    });
    rerender({ conversationId: 'c2', enabled: true });

    expect(result.current.typing).toEqual([]);
    act(() => {
      emit('UserTyping', typingEvent('a', 'c1'));
    });
    expect(result.current.typing).toEqual([]);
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
    const on = setup();
    on.result.current.notifyTyping();
    expect(on.spy.typing).toHaveBeenCalledWith('o1', 'c1');

    const off = setup({ enabled: false });
    off.result.current.notifyTyping();
    act(() => {
      off.emit('UserTyping', typingEvent('a'));
    });
    expect(off.spy.typing).not.toHaveBeenCalled();
    expect(off.result.current.typing).toEqual([]);
  });
});

describe('TypingIndicator', () => {
  const names: Record<string, string> = { a: 'Ayşe', b: 'Bora', c: 'Can' };
  const nameOf = (id: string) => names[id] ?? id;
  const draw = (typing: string[], locale: 'en' | 'tr' = 'tr') => (
    <LocaleContext.Provider value={locale}>
      <TypingIndicator typing={typing} nameOf={nameOf} />
    </LocaleContext.Provider>
  );

  it('Typing_OneTwoOrMorePeople_ShowsTheTexts', () => {
    const { container, rerender } = render(draw(['a']));
    const line = () => container.querySelector('.bm-typing__text')?.textContent;
    expect(line()).toBe('Ayşe yazıyor…');
    rerender(draw(['a', 'b']));
    expect(line()).toBe('Ayşe ve Bora yazıyor…');
    rerender(draw(['a', 'b', 'c']));
    expect(line()).toBe('Birkaç kişi yazıyor…');
    rerender(draw(['a'], 'en'));
    expect(line()).toBe('Ayşe is typing…');
    rerender(draw(['a', 'b'], 'en'));
    expect(line()).toBe('Ayşe and Bora are typing…');
    rerender(draw(['a', 'b', 'c'], 'en'));
    expect(line()).toBe('Several people are typing…');
  });

  it('Announcement_ChangesWhileTyping_IsSaidOnceAndClearedWhenNobodyTypes', () => {
    const { rerender } = render(draw(['a'], 'en'));
    const region = () => screen.getByRole('status').textContent;
    expect(region()).toBe('Ayşe is typing…');

    rerender(draw(['a', 'b'], 'en'));
    expect(region()).toBe('Ayşe is typing…');
    rerender(draw([], 'en'));
    expect(region()).toBe('');
    rerender(draw(['b'], 'en'));
    expect(region()).toBe('Bora is typing…');
  });
});
