import { requestJson, type AccessTokenSource } from '@/shared/http';
import type { SidebarApi, SidebarSection } from './types';

/** The sections and prefs calls of one cell; `org` and `conversation` build the organization's and conversation's base URLs. */
export function createSidebarApi(
  org: (orgId: string) => string,
  getAccessToken: AccessTokenSource,
): SidebarApi {
  const sections = (orgId: string) => `${org(orgId)}/sidebar/sections`;
  const section = (orgId: string, sectionId: string) => `${sections(orgId)}/${encodeURIComponent(sectionId)}`;
  return {
    listSections: async (orgId, signal) =>
      (await requestJson<{ items: SidebarSection[] }>(sections(orgId), getAccessToken, { signal })).items,
    createSection: (orgId, body) => requestJson(sections(orgId), getAccessToken, { method: 'POST', body }),
    updateSection: (orgId, sectionId, body) =>
      requestJson(section(orgId, sectionId), getAccessToken, { method: 'PATCH', body }),
    deleteSection: (orgId, sectionId) =>
      requestJson(section(orgId, sectionId), getAccessToken, { method: 'DELETE' }),
    putPrefs: (orgId, conversationId, body) =>
      requestJson(`${org(orgId)}/conversations/${encodeURIComponent(conversationId)}/prefs`, getAccessToken, {
        method: 'PUT',
        body,
      }),
  };
}
