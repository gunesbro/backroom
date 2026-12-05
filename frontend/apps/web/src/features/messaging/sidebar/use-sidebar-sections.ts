import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@/shared/http';
import type { MessagingApi } from '../api';
import { orderSections, releaseMissingSections, sectionsKey } from './sidebar-cache';
import { sidebarUnavailable } from './sidebar-errors';
import { defaultSections, type SidebarSection } from './types';

const DEFAULTS: readonly SidebarSection[] = defaultSections();

/**
 * The person's sections (`GET /sidebar/sections`, at most 52, never paged). The device cache and sync seed them (as
 * stale, so they are read again); a live `SidebarSectionsChanged` invalidates them. Until they are there the two built-in
 * sections with their defaults are drawn. `unavailable`: the cell has the feature off, and the plain lists are drawn.
 */
export function useSidebarSections(api: MessagingApi, orgId: string, enabled: boolean) {
  const sidebar = api.sidebar;
  const queryClient = useQueryClient();
  const query = useQuery({
    queryKey: sectionsKey(orgId),
    queryFn: async ({ signal }) => {
      if (!sidebar) throw new Error('The sidebar API is not available.');
      const sections = orderSections(await sidebar.listSections(orgId, signal));
      releaseMissingSections(queryClient, orgId, new Set(sections.map(({ id }) => id)));
      return sections;
    },
    enabled: enabled && sidebar !== undefined,
    staleTime: 5 * 60_000,
    retry: (count, error) => !(error instanceof ApiError && error.status === 404) && count < 2,
  });
  return {
    sections: query.data ?? DEFAULTS,
    unavailable: sidebarUnavailable(query.error),
  };
}
