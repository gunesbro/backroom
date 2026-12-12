import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { config } from '@/config';
import type { Cell, MessagingApi } from '../api';
import { forgetFloors } from '../plan-limits/floors';
import type { SyncTrigger } from './engine';

/** The tab was hidden at least this long: it syncs when it comes back. */
export const VISIBLE_SYNC_AFTER_MS = 5 * 60_000;

/** What the workspace and the live updates use; every method does nothing useful with the sync flag off. */
export interface MessageSync {
  /** Runs the action now, or after the sync that is under way (live events must not be applied under a sync). */
  defer: (action: () => void) => void;
  /** Syncs now (coalesced with a run that is under way); resolves when it is over, whatever happened. */
  run: (trigger: SyncTrigger) => Promise<void>;
  /** The person lost a conversation (a 403 or 404 on it): its cached content is deleted from the device too. */
  purgeStored: (conversationId: string) => void;
  /** A sync engine is running (not still loading, not the flag off, not a server without sync). */
  active?: boolean;
}

const OFF: MessageSync = {
  defer: (action) => {
    action();
  },
  run: () => Promise.resolve(),
  purgeStored: () => undefined,
};

type Controller = Omit<MessageSync, 'purgeStored'> & {
  openConversation: (conversationId: string) => Promise<void>;
};

/**
 * The local cache and sync of one organization (Phase 2 step 15). With the flag off it is inert: nothing is loaded,
 * IndexedDB is not opened and no sync call is made. With it on, the sync code is loaded when the workspace opens, the
 * sidebar is drawn from the device cache at once, the sync runs, and the open conversation is drawn from the cache
 * and caught up. Later syncs are triggered by `run` (a reconnect) and by the tab coming back after a long absence.
 */
export function useMessageSync({
  api,
  cell,
  orgId,
  accountId,
  signedInAt,
  selectedId,
  onRemoved,
}: {
  api: MessagingApi;
  cell: Cell;
  orgId: string;
  /** The signed-in account; without one nothing is cached. */
  accountId: string | undefined;
  /** When the person signed in (ms): a cache cleared before it is used again, one cleared after it stays closed. */
  signedInAt?: number | undefined;
  selectedId: string | undefined;
  /** The person's membership of a conversation ended: the view closes it. */
  onRemoved: (conversationId: string) => void;
}): MessageSync {
  const queryClient = useQueryClient();
  const [controller, setController] = useState<Controller>();
  const latest = useRef({ api, selectedId, onRemoved });
  useEffect(() => {
    latest.current = { api, selectedId, onRemoved };
  });
  const cellId = cell.id;

  useEffect(() => {
    if (!config.syncEnabled || !accountId) return;
    let disposedFlag = false;
    const isDisposed = () => disposedFlag;
    let teardown: (() => void) | undefined;
    void (async () => {
      const [cache, { createSyncEngine }, view] = await Promise.all([
        import('./cache'),
        import('./engine'),
        import('./view-cache'),
      ]);
      const store = await cache.openCache(accountId, {}, signedInAt);
      if (isDisposed()) return;
      const context = { queryClient, store, scope: cache.scopeOf(cellId, orgId), orgId };
      const persist = view.watchAndPersist(context);
      const running = new Set<string>();
      async function catchUp(conversationId: string) {
        if (running.has(conversationId)) return;
        running.add(conversationId);
        try {
          const result = await view.catchUpCached(context, latest.current.api, conversationId);
          if (isDisposed()) return;
          if (result === 'done') await view.markSynced(store, context.scope, conversationId);
          else if (result === 'gone') await engine.purgeConversation(conversationId);
          else if (result === 'resync') void engine.run('manual');
        } finally {
          running.delete(conversationId);
        }
      }
      const engine = createSyncEngine({
        api: latest.current.api,
        queryClient,
        store,
        scope: context.scope,
        orgId,
        onRemoved: (conversationId) => {
          latest.current.onRemoved(conversationId);
        },
        onCleared: (ids) => {
          for (const id of ids) persist.forget(id);
        },
        onUnavailable: () => {
          // The cell has no sync: nothing more is written, and the hook is as if the flag were off.
          persist.stop();
          if (!isDisposed()) setController(undefined);
        },
        onChanged: (ids) => {
          const open = latest.current.selectedId;
          if (open && ids.includes(open)) void catchUp(open);
        },
      });

      const controllerNow: Controller = {
        defer: engine.defer,
        run: engine.run,
        openConversation: async (conversationId) => {
          if (engine.unavailable) return;
          const seeded = await view.seedMessages(context, conversationId);
          if (isDisposed()) return;
          if (seeded) persist.seeded(conversationId, seeded);
          const entry = (await cache.readMeta(store, context.scope))[conversationId];
          const behind = entry?.synced !== undefined && entry.changeSeq > entry.synced;
          if (seeded || behind) await catchUp(conversationId);
        },
      };

      // The sidebar first (no network), then the sync; the open conversation is drawn by the effect below.
      await view.seedList(context);
      if (config.sidebarPrefsEnabled) await view.seedSections(context);
      if (isDisposed()) return;
      teardown = () => {
        persist.stop();
        engine.dispose();
        // Leaving the organization: nothing of its floors is kept.
        forgetFloors(orgId);
      };
      setController(controllerNow);
      void engine.run('start');
    })();

    return () => {
      disposedFlag = true;
      teardown?.();
      setController(undefined);
    };
  }, [queryClient, cellId, orgId, accountId, signedInAt]);

  useEffect(() => {
    if (controller && selectedId) void controller.openConversation(selectedId);
  }, [controller, selectedId]);

  useEffect(() => {
    if (!controller) return;
    let hiddenAt: number | undefined = document.visibilityState === 'hidden' ? Date.now() : undefined;
    const onVisibility = () => {
      if (document.visibilityState === 'hidden') {
        hiddenAt ??= Date.now();
        return;
      }

      const away = hiddenAt === undefined ? 0 : Date.now() - hiddenAt;
      hiddenAt = undefined;
      if (away >= VISIBLE_SYNC_AFTER_MS) void controller.run('visible');
    };
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [controller]);

  // Every removal (live, own leave, a 403 or 404) deletes the conversation's cached content, whether or not the cache of
  // this session is open yet: a start must never draw it again.
  const purgeStored = useCallback(
    (conversationId: string) => {
      if (!config.syncEnabled || !accountId) return;
      void import('./cache')
        .then((cache) =>
          cache.purgeStoredConversation(accountId, cache.scopeOf(cellId, orgId), conversationId),
        )
        .catch(() => undefined);
    },
    [accountId, cellId, orgId],
  );

  return useMemo(
    () => ({
      defer: (controller ?? OFF).defer,
      run: (controller ?? OFF).run,
      purgeStored,
      active: controller !== undefined,
    }),
    [controller, purgeStored],
  );
}
