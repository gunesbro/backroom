import { QueryClient } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Channel, ConversationPage } from '../api';
import { conversationsKey } from '../queries';
import {
  ALL_DMS_REFRESH_DELAY_MS,
  ALL_DMS_REFRESH_MAX_WAIT_MS,
  allDmsKey,
  cancelAllDmsRefresh,
  scheduleAllDmsRefresh,
} from './list';

const dm = (id: string): Channel => ({
  id,
  name: '',
  kind: 'dm',
  createdAt: 't',
  participantAccountIds: ['a'],
});
const channel = (id: string): Channel => ({ id, name: id, kind: 'public_channel', createdAt: 't' });
const pages = (...pageItems: Channel[][]) => ({
  pages: pageItems.map((conversations, index): ConversationPage => ({
    conversations,
    next: index < pageItems.length - 1 ? 'n' : null,
  })),
  pageParams: pageItems.map((_, index) => (index === 0 ? undefined : 'n')),
});

let client: QueryClient;
let invalidate: ReturnType<typeof vi.spyOn>;

beforeEach(() => {
  vi.useFakeTimers();
  client = new QueryClient();
  invalidate = vi.spyOn(client, 'invalidateQueries');
});

afterEach(() => {
  cancelAllDmsRefresh('org');
  vi.useRealTimers();
});

describe('scheduleAllDmsRefresh', () => {
  it('Schedule_NoListCached_DoesNothing', () => {
    scheduleAllDmsRefresh(client, 'org', 'c1');
    vi.advanceTimersByTime(ALL_DMS_REFRESH_MAX_WAIT_MS);
    expect(invalidate).not.toHaveBeenCalled();
  });

  it('Schedule_BurstOfChanges_ReadsOnceAfterThePauseAndKeepsEveryLoadedPage', () => {
    client.setQueryData(allDmsKey('org', 'all', ''), pages([dm('c1')], [dm('c2')]));
    for (let index = 0; index < 5; index += 1) {
      scheduleAllDmsRefresh(client, 'org', 'c1');
      vi.advanceTimersByTime(ALL_DMS_REFRESH_DELAY_MS - 100);
    }
    expect(invalidate).not.toHaveBeenCalled();
    vi.advanceTimersByTime(ALL_DMS_REFRESH_DELAY_MS);
    expect(invalidate).toHaveBeenCalledTimes(1);
    expect(client.getQueryData<ReturnType<typeof pages>>(allDmsKey('org', 'all', ''))?.pages).toHaveLength(2);
  });

  it('Schedule_SteadyStream_StillReadsAtTheLongestWait', () => {
    client.setQueryData(allDmsKey('org', 'all', ''), pages([dm('c1')]));
    for (let elapsed = 0; elapsed < ALL_DMS_REFRESH_MAX_WAIT_MS; elapsed += 500) {
      scheduleAllDmsRefresh(client, 'org', 'c1');
      vi.advanceTimersByTime(500);
    }
    expect(invalidate).toHaveBeenCalledTimes(1);
  });

  it('Schedule_ConversationKnownAsChannel_DoesNothing', () => {
    client.setQueryData(allDmsKey('org', 'all', ''), pages([dm('c1')]));
    client.setQueryData(conversationsKey('org'), pages([channel('ch1')]));
    scheduleAllDmsRefresh(client, 'org', 'ch1');
    vi.advanceTimersByTime(ALL_DMS_REFRESH_MAX_WAIT_MS);
    expect(invalidate).not.toHaveBeenCalled();
  });

  it('Schedule_WithoutAConversation_RefreshesTheWholeScope', () => {
    client.setQueryData(allDmsKey('org', 'all', ''), pages([dm('c1')]));
    client.setQueryData(conversationsKey('org'), pages([channel('ch1')]));
    scheduleAllDmsRefresh(client, 'org');
    vi.advanceTimersByTime(ALL_DMS_REFRESH_DELAY_MS);
    expect(invalidate).toHaveBeenCalledTimes(1);
  });

  it('Schedule_NewUnknownConversation_Refreshes', () => {
    client.setQueryData(allDmsKey('org', 'all', ''), pages([dm('c1')]));
    scheduleAllDmsRefresh(client, 'org', 'brand-new');
    vi.advanceTimersByTime(ALL_DMS_REFRESH_DELAY_MS);
    expect(invalidate).toHaveBeenCalledTimes(1);
  });
});
