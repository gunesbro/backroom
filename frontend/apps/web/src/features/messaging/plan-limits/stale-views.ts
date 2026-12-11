import type { QueryClient } from '@tanstack/react-query';
import { savedScopeKey } from '../saved/saved-cache';
import { threadsScopeKey } from '../threads-list';

/**
 * What the boundary may have newly hidden is read again wherever it is held in memory: pins, saved items and reminders,
 * followed threads, and the roots those threads were drawn from (a root is kept apart from the conversation's messages,
 * and would keep its content for minutes). The bell is not in the web app yet.
 */
export function refreshHiddenViews(queryClient: QueryClient, orgId: string): void {
  void queryClient.invalidateQueries({ queryKey: savedScopeKey(orgId) });
  void queryClient.invalidateQueries({ queryKey: threadsScopeKey(orgId) });
  void queryClient.invalidateQueries({
    queryKey: ['orgs', orgId, 'conversations'],
    predicate: (query) => query.queryKey[4] === 'pins',
  });
  queryClient.removeQueries({ queryKey: ['orgs', orgId, 'thread-roots'] });
}
