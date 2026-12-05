import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { MessagingApi } from '../api';
import {
  orderSections,
  prefsOf,
  readSections,
  releaseSection,
  samePrefs,
  sameSection,
  sectionsKey,
  setPrefs,
  writeSections,
} from './sidebar-cache';
import {
  DEFAULT_PREFS,
  MIN_POSITION_GAP,
  type PrefsPatch,
  type SectionPatch,
  type SidebarPrefs,
  type SidebarSection,
} from './types';
import { conversationsKey, type ConversationPages } from '../queries';

/** How long a mute lasts when chosen from the menu. */
export type MuteChoice = 'hour' | 'eightHours' | 'tomorrow' | 'forever';

/** The first 09:00 after `now` on the next calendar day in the browser's time zone (the zone the person works in). */
export function tomorrowNineLocal(now: Date): Date {
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1, 9, 0, 0, 0);
}

/** The `mutedUntil` value the server takes for a choice: an ISO 8601 time with a zone (UTC), or "forever". */
export function mutedUntilFor(choice: MuteChoice, now: Date): string {
  if (choice === 'forever') return 'forever';
  const end =
    choice === 'tomorrow'
      ? tomorrowNineLocal(now)
      : new Date(now.getTime() + (choice === 'hour' ? 1 : 8) * 3_600_000);
  // Whole minutes, as the server wants: no seconds or fractions.
  end.setSeconds(0, 0);
  return end.toISOString().replace('.000Z', 'Z');
}

/**
 * The position that puts the moved section between its new neighbors (the average), or undefined when they are closer
 * than `MIN_POSITION_GAP` and the sections have to be renumbered (docs/contracts/phase-2.md, "Positions").
 */
export function positionBetween(
  before: SidebarSection | undefined,
  after: SidebarSection | undefined,
): number | undefined {
  if (before && after) {
    return after.position - before.position < MIN_POSITION_GAP
      ? undefined
      : (before.position + after.position) / 2;
  }

  if (before) return before.position + 1;
  if (after) return after.position - 1;
  return 0;
}

export interface SidebarActions {
  star: (conversationId: string, starred: boolean) => void;
  mute: (conversationId: string, choice: MuteChoice) => void;
  unmute: (conversationId: string) => void;
  hide: (conversationId: string) => void;
  /** `null` takes the conversation out of its personal section. */
  moveToSection: (conversationId: string, sectionId: string | null) => void;
  /** Creates a section; with `thenMove` the conversation is moved into it once it exists. */
  createSection: (name: string, thenMove?: string) => Promise<boolean>;
  renameSection: (sectionId: string, name: string) => Promise<boolean>;
  deleteSection: (sectionId: string) => void;
  changeSection: (sectionId: string, patch: Omit<SectionPatch, 'name' | 'position'>) => void;
  /** `hidden`: sections that are not drawn (direct messages while they are off); they do not count as neighbors. */
  moveSection: (sectionId: string, direction: -1 | 1, hidden?: readonly string[]) => void;
  collapseAll: () => void;
}

export type SidebarActionsState = { actions: SidebarActions; error: unknown; clearError: () => void };

function optimisticPrefs(before: SidebarPrefs, patch: PrefsPatch): SidebarPrefs {
  const next = { ...before };
  if (patch.starred !== undefined) next.starred = patch.starred;
  if (patch.hidden !== undefined) next.hidden = patch.hidden;
  if (patch.sectionId !== undefined) next.sectionId = patch.sectionId;
  if (patch.mutedUntil !== undefined) {
    next.mutedUntil = patch.mutedUntil;
    next.muted = patch.mutedUntil !== null;
  }

  return next;
}

/** The personal sidebar's changes: each applies to the cache at once and is undone if the server refuses it. */
export function useSidebarActions(api: MessagingApi, orgId: string): SidebarActionsState {
  const queryClient = useQueryClient();
  const [error, setError] = useState<unknown>();
  const latest = useRef({ api, orgId });
  useEffect(() => {
    latest.current = { api, orgId };
  });
  const clearError = useCallback(() => {
    setError(undefined);
  }, []);
  const actions = useMemo(() => {
    const now = () => latest.current;
    const fail = (cause: unknown) => {
      setError(cause);
      // The server's state is the truth after a refusal.
      void queryClient.invalidateQueries({ queryKey: sectionsKey(now().orgId) });
    };
    const sidebar = () => {
      const client = now().api.sidebar;
      if (!client) throw new Error('The sidebar API is not available.');
      return client;
    };

    // The newest request per conversation and per section: an older answer (it may arrive late) never overwrites a newer change.
    const latestPrefs = new Map<string, number>();
    const latestSection = new Map<string, number>();
    let requests = 0;

    function changePrefs(conversationId: string, patch: PrefsPatch): void {
      const { orgId: org } = now();
      const key = `${org}/${conversationId}`;
      const before = prefsOf(queryClient, org, conversationId) ?? DEFAULT_PREFS;
      const optimistic = optimisticPrefs(before, patch);
      const mine = ++requests;
      latestPrefs.set(key, mine);
      setPrefs(queryClient, org, conversationId, optimistic);
      sidebar()
        .putPrefs(org, conversationId, patch)
        .then((stored) => {
          if (latestPrefs.get(key) === mine) setPrefs(queryClient, org, conversationId, stored);
        })
        .catch((cause: unknown) => {
          // Only the newest request undoes its change, and a newer change (a live event from another device) wins over the undo.
          if (
            latestPrefs.get(key) === mine &&
            samePrefs(prefsOf(queryClient, org, conversationId), optimistic)
          ) {
            setPrefs(queryClient, org, conversationId, before);
          }
          fail(cause);
        });
    }

    function patchSection(sectionId: string, patch: SectionPatch): Promise<boolean> {
      const { orgId: org } = now();
      const before = readSections(queryClient, org).find(({ id }) => id === sectionId);
      if (!before) return Promise.resolve(false);
      const optimistic: SidebarSection = { ...before, ...patch };
      const key = `${org}/${sectionId}`;
      const mine = ++requests;
      latestSection.set(key, mine);
      writeSections(queryClient, org, (list) =>
        list.map((item) => (item.id === sectionId ? optimistic : item)),
      );
      return sidebar()
        .updateSection(org, sectionId, patch)
        .then((stored) => {
          if (latestSection.get(key) === mine) {
            writeSections(queryClient, org, (list) =>
              list.map((item) => (item.id === sectionId ? stored : item)),
            );
          }
          return true;
        })
        .catch((cause: unknown) => {
          const current = readSections(queryClient, org).find(({ id }) => id === sectionId);
          if (latestSection.get(key) === mine && sameSection(current, optimistic)) {
            writeSections(queryClient, org, (list) =>
              list.map((item) => (item.id === sectionId ? before : item)),
            );
          }
          fail(cause);
          return false;
        });
    }

    const built: SidebarActions = {
      star: (id, starred) => {
        changePrefs(id, { starred });
      },
      mute: (id, choice) => {
        changePrefs(id, { mutedUntil: mutedUntilFor(choice, new Date()) });
      },
      unmute: (id) => {
        changePrefs(id, { mutedUntil: null });
      },
      hide: (id) => {
        changePrefs(id, { hidden: true });
      },
      moveToSection: (id, sectionId) => {
        changePrefs(id, { sectionId });
      },
      createSection: async (name, thenMove) => {
        const { orgId: org } = now();
        const list = readSections(queryClient, org);
        const temporary: SidebarSection = {
          id: `pending-${crypto.randomUUID()}`,
          kind: 'custom',
          name,
          position: list.reduce((most, { position }) => Math.max(most, position), 0) + 1,
          collapsed: false,
          show: 'all',
          sort: 'recent',
          maxItems: null,
        };
        writeSections(queryClient, org, (current) => [...current, temporary]);
        try {
          const created = await sidebar().createSection(org, { name });
          // The temporary one may be gone (a sync or a read replaced the list meanwhile): the created one is added anyway.
          writeSections(queryClient, org, (current) =>
            current.some(({ id }) => id === temporary.id)
              ? current.map((item) => (item.id === temporary.id ? created : item))
              : current.some(({ id }) => id === created.id)
                ? current
                : [...current, created],
          );
          if (thenMove) changePrefs(thenMove, { sectionId: created.id });
          return true;
        } catch (cause) {
          writeSections(queryClient, org, (current) => current.filter(({ id }) => id !== temporary.id));
          fail(cause);
          return false;
        }
      },
      renameSection: (id, name) => patchSection(id, { name }),
      deleteSection: (sectionId) => {
        const { orgId: org } = now();
        const before = readSections(queryClient, org).find(({ id }) => id === sectionId);
        if (before?.kind !== 'custom') return;
        const members = (queryClient.getQueryData<ConversationPages>(conversationsKey(org))?.pages ?? [])
          .flatMap((page) => page.conversations)
          .filter((item) => item.prefs?.sectionId === sectionId)
          .map(({ id }) => id);
        writeSections(queryClient, org, (list) => list.filter(({ id }) => id !== sectionId));
        releaseSection(queryClient, org, sectionId);
        sidebar()
          .deleteSection(org, sectionId)
          .catch((cause: unknown) => {
            writeSections(queryClient, org, (list) => [...list.filter(({ id }) => id !== sectionId), before]);
            for (const id of members) {
              const prefs = prefsOf(queryClient, org, id);
              if (prefs) setPrefs(queryClient, org, id, { ...prefs, sectionId });
            }
            fail(cause);
          });
      },
      changeSection: (sectionId, patch) => {
        void patchSection(sectionId, patch);
      },
      moveSection: (sectionId, direction, hidden = []) => {
        const { orgId: org } = now();
        const ordered = orderSections(readSections(queryClient, org)).filter(
          ({ id }) => !hidden.includes(id),
        );
        const from = ordered.findIndex(({ id }) => id === sectionId);
        const to = from + direction;
        const moved = ordered[from];
        if (!moved || to < 0 || to >= ordered.length) return;
        const next = ordered.filter((_, index) => index !== from);
        next.splice(to, 0, moved);
        const position = positionBetween(next[to - 1], next[to + 1]);
        if (position !== undefined) {
          void patchSection(sectionId, { position });
          return;
        }

        // The neighbors are too close: every section gets its place number (one request each).
        next.forEach((item, index) => {
          if (item.position !== index) void patchSection(item.id, { position: index });
        });
      },
      collapseAll: () => {
        for (const item of readSections(queryClient, now().orgId)) {
          if (!item.collapsed) void patchSection(item.id, { collapsed: true });
        }
      },
    };
    return built;
  }, [queryClient]);
  return { actions, error, clearError };
}
