import { useQuery } from '@tanstack/react-query';
import { config } from '@/config';
import type { MessagingApi } from '../api';

export const planLimitsKey = (orgId: string) => ['orgs', orgId, 'limits'] as const;

/**
 * The organization's visible history in days (`GET .../settings/limits`, any member): `null` is unlimited, `undefined`
 * while it is not known (not asked for, loading, or the cell has no such read). Asked only when `enabled`, which the
 * caller sets while the notice is on screen, so no conversation pays for it unless it reaches the boundary.
 */
export function useVisibleHistoryDays(
  api: MessagingApi,
  orgId: string,
  enabled: boolean,
): number | null | undefined {
  const limits = api.planLimits;
  const query = useQuery({
    queryKey: planLimitsKey(orgId),
    queryFn: ({ signal }) => (limits ? limits.get(orgId, signal) : Promise.reject(new Error('no limits'))),
    enabled: config.planLimitsEnabled && enabled && limits !== undefined,
    staleTime: 5 * 60_000,
    retry: false,
  });
  return query.data?.visibleHistoryDays;
}
