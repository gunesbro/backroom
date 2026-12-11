import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { PlanLimits } from './types';

/** The plan limit read of one cell; `org` builds the organization's base URL. */
export function createPlanLimitsApi(
  org: (orgId: string) => string,
  getAccessToken: AccessTokenSource,
): { get: (orgId: string, signal?: AbortSignal) => Promise<PlanLimits> } {
  return {
    get: async (orgId, signal) => {
      const raw = await requestJson<{ visibleHistoryDays?: number | null; fileQuotaBytes?: number | null }>(
        `${org(orgId)}/settings/limits`,
        getAccessToken,
        { signal },
      );
      return {
        visibleHistoryDays: raw.visibleHistoryDays ?? null,
        fileQuotaBytes: raw.fileQuotaBytes ?? null,
      };
    },
  };
}
