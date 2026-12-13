import {
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
} from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type {
  ConnectionStatus,
  RealtimeClient,
  RealtimeEventName,
  RealtimeListener,
} from '@backroom/realtime';
import { useAuth } from '@/features/auth';
import { useActivityReporting } from '@/features/presence';
import {
  applyConversationUpdated,
  applyLiveMessage,
  applyMessageDeleted,
  applyMessageEdited,
  cachedMessage,
  cacheOf,
  applyPinChanged,
  applyReactionsChanged,
  applyThreadSummaryChanged,
  catchUpChannel,
  forgetConversation,
  noteChannelCreated,
  refreshForwardLink,
  refreshPins,
} from './live-cache';
import { config } from '@/config';
import { noteActivity, noteMessageForHidden, sectionsKey, setPrefs } from './sidebar/sidebar-cache';
import { browseChannelsKey, conversationKey, conversationsKey, seenScopeKey } from './queries';
import { advanceOwnPosition, applyPosition, noteIncoming, scheduleListRefresh } from './read-state';
import { isKnownThread, isKnownUnfollowed, scheduleThreadsRefresh } from './threads-list';
import { scheduleAllDmsRefresh } from './all-dms/list';
import { applySavedChanged } from './saved/saved-actions';
import { refreshSavedLists } from './saved/saved-cache';
import { clearBoundaryTimers, scheduleBoundarySync } from './plan-limits/boundary-event';
import { clearPollReads, notePollVersion } from './polls/poll-live';
import { scheduledKey } from './scheduled/scheduled-queries';
import { noteFileOutcome } from './attachments/file-events';
import {
  dropTabLists,
  hasCachedTabs,
  hasTabContent,
  refreshAllConversationTabs,
  refreshTabsOfEvent,
  removeMessageFromTabs,
} from './files-links/tab-lists';
import { RealtimeContext } from './realtime-context';
import type { Cell, MessagingApi } from './api';
import type { MessageSync } from './sync/use-sync';

/**
 * Channel groups joined at most: the hub allows 60 subscribe calls per 10 s per connection, and one is the
 * organization. The selected channel always counts; the rest are the first ones in list order.
 */
export const MAX_CHANNEL_SUBSCRIPTIONS = 50;

/** The channel list is refreshed after the tab was in the background at least this long. */
const REFRESH_CHANNELS_AFTER_MS = 30_000;

const NO_ACTIVITY: ReadonlySet<string> = new Set();

/** The cell's live connection for as long as the workspace is open; null while live updates are off. */
function useRealtimeClient(cell: Cell): RealtimeClient | null {
  const factory = useContext(RealtimeContext);
  const client = useMemo(
    () => (factory ? factory(cell) : null),
    // The cell's id and address identify it; the object itself may be new on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [factory, cell.id, cell.url],
  );
  useEffect(() => {
    if (!client) return;
    client.start();
    return () => {
      void client.stop();
    };
  }, [client]);
  return client;
}

/**
 * Live updates of one organization (Phase 1, step 7b): puts live messages of the open channel into the cache,
 * marks activity in other channels, adds created channels, catches up after a reconnect or after the tab was in
 * the background, and signs out when the session is revoked. Phase 2, step 7: a conversation the person was added
 * to appears, one they were removed from goes away with everything cached about it, and a changed conversation
 * (name, description, archive state, member count) is corrected in place.
 */
export function useLiveUpdates({
  cell,
  api,
  sync,
  orgId,
  channelIds,
  selectedId,
  threadId,
  ownAccountId,
  detailedId,
  onRemoved,
  onMessageDeleted,
}: {
  cell: Cell;
  api: MessagingApi;
  /** The local cache and sync: a reconnect syncs first, and live events wait for a sync that is under way. */
  sync: MessageSync;
  orgId: string;
  channelIds: readonly string[];
  selectedId: string | undefined;
  /** The thread open in the side panel (its conversation id): caught up after a reconnect like the open channel. */
  threadId?: string | undefined;
  ownAccountId: string | undefined;
  /** The conversation whose owner and members are on screen (its info is open): changes to it are read again. */
  detailedId?: string | undefined;
  /** The person's membership of a conversation ended (they left, or were removed). */
  onRemoved?: (conversationId: string) => void;
  /** A message was deleted (a live event): state kept outside the query cache that quotes it must forget its content. */
  onMessageDeleted?: (messageId: string) => void;
}) {
  const client = useRealtimeClient(cell);
  // Idle after 10 minutes without input, active again on input (presence, Phase 2 flow 9); off with its flag.
  useActivityReporting(client);
  const queryClient = useQueryClient();
  const { signOut } = useAuth();
  const catchUpRef = useRef<(() => void) | undefined>(undefined);
  const [activity, setActivity] = useState<ReadonlySet<string>>(NO_ACTIVITY);

  const status = useSyncExternalStore<ConnectionStatus>(
    useCallback((notify) => client?.onStatus(notify) ?? (() => undefined), [client]),
    useCallback(() => client?.status() ?? 'stopped', [client]),
  );

  // Handlers read the latest values through a ref, so they are registered once per connection.
  const latest = useRef({
    api,
    sync,
    orgId,
    selectedId,
    threadId,
    ownAccountId,
    signOut,
    detailedId,
    onRemoved,
    onMessageDeleted,
  });
  useLayoutEffect(() => {
    latest.current = {
      api,
      sync,
      orgId,
      selectedId,
      threadId,
      ownAccountId,
      signOut,
      detailedId,
      onRemoved,
      onMessageDeleted,
    };
  });

  // Groups: the organization, and the channels (a diff, never a full re-subscribe: the hub rate-limits it).
  useEffect(() => {
    if (!client) return;
    client.subscribeOrganization(orgId);
    return () => {
      client.unsubscribeOrganization(orgId);
      // Reads that wait for a poll of the organization being left must not run in the next one.
      clearPollReads();
      clearBoundaryTimers();
    };
  }, [client, orgId]);

  const wanted = useMemo(() => {
    const ids = new Set(selectedId ? [selectedId] : []);
    for (const id of channelIds) {
      if (ids.size >= MAX_CHANNEL_SUBSCRIPTIONS) break;
      ids.add(id);
    }
    return [...ids].sort().join(',');
  }, [channelIds, selectedId]);
  const joined = useRef(new Set<string>());
  useEffect(() => {
    if (!client) return;
    const want = new Set(wanted === '' ? [] : wanted.split(','));
    for (const id of want) {
      if (!joined.current.has(id)) {
        client.subscribeConversation(orgId, id);
        joined.current.add(id);
      }
    }
    for (const id of [...joined.current]) {
      if (!want.has(id)) {
        client.unsubscribeConversation(orgId, id);
        joined.current.delete(id);
      }
    }
  }, [client, orgId, wanted]);
  // A new connection or organization starts with no groups.
  useEffect(() => {
    const set = joined.current;
    return () => {
      set.clear();
    };
  }, [client, orgId]);

  useEffect(() => {
    if (!client) return;
    // One catch-up at a time; a trigger during a run supersedes it (the run stops) and starts another.
    let running = false;
    let rerun = false;
    let disposed = false;
    let controller: AbortController | undefined;
    const shouldRerun = () => rerun && !disposed;
    const run = async () => {
      running = true;
      do {
        rerun = false;
        controller = new AbortController();
        const current = latest.current;
        if (current.selectedId) {
          await catchUpChannel(
            current.api,
            queryClient,
            current.orgId,
            current.selectedId,
            controller.signal,
          );
        }
        // The open thread has its own numbers and cache: it catches up on its own.
        if (current.threadId && !controller.signal.aborted) {
          await catchUpChannel(current.api, queryClient, current.orgId, current.threadId, controller.signal);
        }
      } while (shouldRerun());
      running = false;
    };
    const catchUp = (refreshChannels: boolean) => {
      if (refreshChannels) {
        void queryClient.invalidateQueries({ queryKey: conversationsKey(latest.current.orgId) });
        void queryClient.invalidateQueries({ queryKey: browseChannelsKey(latest.current.orgId) });
      }
      if (running) {
        rerun = true;
        controller?.abort();
      } else {
        void run();
      }
    };
    catchUpRef.current = () => {
      catchUp(false);
    };

    // A message left the Files and Links lists (deleted, or edited to have no file or link): its rows go at once. A
    // message that is not loaded here cannot be judged, so the held lists read their first page again instead.
    const forgetInTabs = (
      orgId: string,
      conversationId: string,
      cacheId: string,
      messageId: string,
      unknown: boolean,
    ) => {
      let found = removeMessageFromTabs(queryClient, orgId, conversationId, messageId);
      if (cacheId !== conversationId) {
        found = removeMessageFromTabs(queryClient, orgId, cacheId, messageId) || found;
      }
      if (
        unknown &&
        !found &&
        (hasCachedTabs(queryClient, orgId, conversationId) || hasCachedTabs(queryClient, orgId, cacheId))
      ) {
        refreshTabsOfEvent(queryClient, orgId, conversationId, cacheId);
      }
    };

    const posted = (
      eventOrg: string,
      channelId: string,
      replyThread: string | undefined,
      message: Parameters<typeof applyLiveMessage>[3],
    ) => {
      const current = latest.current;
      if (eventOrg !== current.orgId) return;
      // A message with files or links is a new row of the conversation's tabs (a reply's go with the thread's own).
      if (hasTabContent(message, config.attachmentsEnabled, config.richTextEnabled)) {
        refreshTabsOfEvent(queryClient, eventOrg, channelId, replyThread ?? channelId);
      }
      if (replyThread !== undefined) {
        // A reply belongs to its thread's cache, with the thread's numbers: it touches neither the channel's messages,
        // its unread count nor its activity mark (a reference row, which does, comes as an event of its own).
        applyLiveMessage(queryClient, eventOrg, replyThread, message);
        // A reply may be unread in a followed thread.
        if (
          config.threadsEnabled &&
          !isKnownUnfollowed(queryClient, eventOrg, channelId, { threadId: replyThread })
        ) {
          scheduleThreadsRefresh(queryClient, eventOrg);
        }
        return;
      }
      // Every cached channel is kept current (nothing happens for one that is not cached).
      const cached = applyLiveMessage(queryClient, eventOrg, channelId, message);
      // The open "Tüm DM'ler" lists show the newest message and the unread count of a DM.
      if (config.sidebarPrefsEnabled) scheduleAllDmsRefresh(queryClient, eventOrg, channelId);
      // A hidden conversation shows again when a newer message arrives (Phase 2 step 17).
      if (config.sidebarPrefsEnabled) {
        noteMessageForHidden(queryClient, eventOrg, channelId, message.seq);
        const at = Date.parse(message.createdAt);
        if (!Number.isNaN(at)) noteActivity(queryClient, eventOrg, channelId, at);
      }
      // A copy of a message from a private channel or a DM comes without its link (an event cannot be per reader): the
      // message is read once over HTTP, which gives a reader of the original the link.
      if (cached && config.forwardingEnabled) {
        void refreshForwardLink(current.api, queryClient, eventOrg, channelId, message);
      }
      if (config.readStateEnabled) {
        // Somebody else's message is one more unread one; the person's own moves their position (no version change).
        if (message.authorAccountId === current.ownAccountId) {
          advanceOwnPosition(queryClient, eventOrg, channelId, message.seq, current.ownAccountId);
        } else {
          noteIncoming(queryClient, eventOrg, channelId, message);
        }
      }
      if (channelId !== current.selectedId && message.authorAccountId !== current.ownAccountId) {
        setActivity((previous) => (previous.has(channelId) ? previous : new Set(previous).add(channelId)));
      }
    };

    // Live events wait for a sync that is under way (it may be reading the state they change) and are then applied in
    // order; with the sync off they are applied at once.
    const gated = <K extends RealtimeEventName>(event: K, listener: RealtimeListener<K>) =>
      client.on(event, (payload) => {
        latest.current.sync.defer(() => {
          listener(payload);
        });
      });
    let revoked = false;
    const offs = [
      // A new message, a reply or a reference row. The cache takes a message it already has by id, so a repeat adds nothing.
      gated('MessagePosted.v2', ({ orgId: eventOrg, conversationId, threadId: replyThread, message }) => {
        posted(eventOrg, conversationId, replyThread ?? undefined, message);
      }),
      gated('ThreadSummaryChanged', (event) => {
        if (event.orgId !== latest.current.orgId) return;
        applyThreadSummaryChanged(queryClient, event);
        if (
          config.threadsEnabled &&
          !isKnownUnfollowed(queryClient, event.orgId, event.conversationId, { rootId: event.rootMessageId })
        ) {
          scheduleThreadsRefresh(queryClient, event.orgId);
        }
      }),
      gated('MessageEdited', (event) => {
        if (event.orgId !== latest.current.orgId) return;
        // What the message was before the edit decides whether the tabs can have changed: read before it is applied.
        const before = cachedMessage(queryClient, event.orgId, cacheOf(event), event.messageId);
        applyMessageEdited(queryClient, event);
        const had = before
          ? hasTabContent(before, config.attachmentsEnabled, config.richTextEnabled)
          : undefined;
        // The new list of files, or (absent: unchanged) the old one.
        const has = hasTabContent(
          {
            blocks: event.blocks,
            noteBlocks: event.noteBlocks,
            forward: event.forward,
            attachments: event.attachments ?? before?.attachments,
          },
          config.attachmentsEnabled,
          config.richTextEnabled,
        );
        if (has) {
          refreshTabsOfEvent(queryClient, event.orgId, event.conversationId, cacheOf(event));
        } else if (had !== false) {
          // It had rows (or may have had): they go, with no request.
          forgetInTabs(event.orgId, event.conversationId, cacheOf(event), event.messageId, had === undefined);
        }
      }),
      // The scan of an uploaded file finished (to the uploader only): the upload that waits for it goes on or stops.
      gated('FileReady', (event) => {
        if (config.attachmentsEnabled && event.orgId === latest.current.orgId && event.status === 'ready') {
          noteFileOutcome(event.fileId, 'ready');
        }
      }),
      gated('FileRejected', (event) => {
        if (config.attachmentsEnabled && event.orgId === latest.current.orgId)
          noteFileOutcome(event.fileId, 'rejected');
      }),
      gated('MessageDeleted', (event) => {
        if (event.orgId !== latest.current.orgId) return;
        const before = cachedMessage(queryClient, event.orgId, cacheOf(event), event.messageId);
        applyMessageDeleted(queryClient, event);
        const had = before
          ? hasTabContent(before, config.attachmentsEnabled, config.richTextEnabled)
          : undefined;
        if (had !== false) {
          forgetInTabs(event.orgId, event.conversationId, cacheOf(event), event.messageId, had === undefined);
        }
        if (config.sidebarPrefsEnabled) scheduleAllDmsRefresh(queryClient, event.orgId, event.conversationId);
        latest.current.onMessageDeleted?.(event.messageId);
      }),
      gated('ReactionsChanged', (event) => {
        if (event.orgId === latest.current.orgId)
          applyReactionsChanged(queryClient, event, latest.current.ownAccountId);
      }),
      gated('PinChanged', (event) => {
        if (event.orgId === latest.current.orgId) applyPinChanged(queryClient, event);
      }),
      gated('ReadStateChanged', (event) => {
        const current = latest.current;
        if (!config.readStateEnabled || event.orgId !== current.orgId) return;
        applyPosition(queryClient, event.orgId, event.conversationId, event, current.ownAccountId);
        if (config.sidebarPrefsEnabled) scheduleAllDmsRefresh(queryClient, event.orgId, event.conversationId);
        // The position of a thread the client knows: the followed threads and the marker follow it.
        if (config.threadsEnabled && isKnownThread(queryClient, event.orgId, event.conversationId)) {
          scheduleThreadsRefresh(queryClient, event.orgId);
        }
      }),
      gated('SeenChanged', (event) => {
        if (!config.readStateEnabled || event.orgId !== latest.current.orgId) return;
        // A hint: the author's own message on screen is asked again who has seen it.
        void queryClient.invalidateQueries({ queryKey: seenScopeKey(event.orgId, event.conversationId) });
      }),
      gated('ReadStatesReset', (event) => {
        if (!config.readStateEnabled || event.orgId !== latest.current.orgId) return;
        // The person's own "mark all read" also schedules this read: both are one.
        scheduleListRefresh(queryClient, event.orgId);
        // Every unread count of the "Tüm DM'ler" lists changed.
        if (config.sidebarPrefsEnabled) scheduleAllDmsRefresh(queryClient, event.orgId);
      }),
      gated('ConversationPrefsChanged', (event) => {
        if (!config.sidebarPrefsEnabled || event.orgId !== latest.current.orgId) return;
        // The person's other device changed a conversation's prefs: this one follows. One this client does not list (it
        // was hidden here) is read again, which the server's list answers with the prefs of now.
        if (!setPrefs(queryClient, event.orgId, event.conversationId, event.prefs)) {
          void queryClient.invalidateQueries({ queryKey: conversationsKey(event.orgId) });
        }
        scheduleAllDmsRefresh(queryClient, event.orgId, event.conversationId);
      }),
      gated('SidebarSectionsChanged', (event) => {
        if (!config.sidebarPrefsEnabled || event.orgId !== latest.current.orgId) return;
        // The sections are read again; the conversations of a deleted one lose their `sectionId` by the sidebar's own rule.
        void queryClient.invalidateQueries({ queryKey: sectionsKey(event.orgId) });
      }),
      gated('SavedChanged', (event) => {
        if (!config.savedEnabled || event.orgId !== latest.current.orgId) return;
        // The person's own saved state changed (here or on another device): the lists and the messages that show it are read again.
        applySavedChanged(queryClient, event);
      }),
      gated('ScheduledChanged', (event) => {
        if (!config.scheduledEnabled || event.orgId !== latest.current.orgId) return;
        // A scheduled message of the person changed (here, on another device, or sent or failed by the job): the list is
        // read again if it is open, and marked stale otherwise.
        void queryClient.invalidateQueries({ queryKey: scheduledKey(event.orgId) });
      }),
      gated('PollChanged', (event) => {
        if (!config.pollsEnabled || event.orgId !== latest.current.orgId) return;
        // A poll on screen is read again (debounced, with jitter) when the number is newer than the one held; any other is
        // marked stale and read when it comes into view. The event carries no counts.
        notePollVersion(queryClient, event.orgId, event.conversationId, event.messageId, event.versionSeq);
      }),
      gated('HistoryBoundaryChanged', (event) => {
        if (!config.planLimitsEnabled || event.orgId !== latest.current.orgId) return;
        // Files and links past the new boundary must not stay listed: the open lists are read afresh.
        dropTabLists(queryClient, event.orgId);
        // Only a signal: the sync runs after a random wait of 0 to 30 seconds and carries the new boundaries.
        scheduleBoundarySync(queryClient, event.orgId, () => latest.current.sync);
      }),
      gated('ChannelCreated', ({ orgId: eventOrg }) => {
        if (eventOrg === latest.current.orgId) noteChannelCreated(queryClient, eventOrg);
      }),
      client.on('MembershipChanged', ({ orgId: eventOrg, conversationId, change }) => {
        const current = latest.current;
        if (eventOrg !== current.orgId) return;
        if (config.sidebarPrefsEnabled) scheduleAllDmsRefresh(queryClient, eventOrg, conversationId);
        if (change === 'added') {
          void queryClient.invalidateQueries({ queryKey: conversationsKey(eventOrg) });
          // A channel read without joining it has a cached detail without a role: read it again.
          void queryClient.invalidateQueries({ queryKey: conversationKey(eventOrg, conversationId) });
          return;
        }

        // The connection has already dropped the group; a later membership must join it again.
        joined.current.delete(conversationId);
        current.onRemoved?.(conversationId);
        forgetConversation(queryClient, eventOrg, conversationId);
      }),
      gated('ConversationUpdated', (event) => {
        const current = latest.current;
        if (event.orgId !== current.orgId) return;
        applyConversationUpdated(queryClient, event, event.conversationId === current.detailedId);
      }),
      client.on('SessionRevoked', () => {
        if (revoked) return;
        revoked = true;
        void latest.current.signOut();
      }),
      client.onStatus((next, reconnected) => {
        if (next === 'connected' && reconnected) {
          // The sync runs before the live events are relied on again (it is a no-op with the flag off).
          if (config.syncEnabled) {
            void latest.current.sync.run('reconnect').then(() => {
              if (!disposed) catchUp(true);
            });
          } else {
            catchUp(true);
          }
          refreshPins(queryClient, latest.current.orgId);
          refreshAllConversationTabs(queryClient, latest.current.orgId);
          if (config.savedEnabled) refreshSavedLists(queryClient, latest.current.orgId);
        }
      }),
    ];

    let hiddenAt: number | undefined = document.visibilityState === 'hidden' ? Date.now() : undefined;
    const onVisibility = () => {
      if (document.visibilityState === 'hidden') {
        hiddenAt ??= Date.now();
      } else if (hiddenAt !== undefined) {
        const away = Date.now() - hiddenAt;
        hiddenAt = undefined;
        catchUp(away >= REFRESH_CHANNELS_AFTER_MS);
        // Events may have been missed while the page slept: the open lists catch up the way the messages do.
        if (away >= REFRESH_CHANNELS_AFTER_MS) refreshAllConversationTabs(queryClient, latest.current.orgId);
      }
    };
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      disposed = true;
      clearPollReads();
      clearBoundaryTimers();
      controller?.abort();
      catchUpRef.current = undefined;
      document.removeEventListener('visibilitychange', onVisibility);
      for (const off of offs) off();
    };
  }, [client, queryClient]);

  // A cached channel may have missed events while it was not open: catch up when it is selected.
  useEffect(() => {
    if (selectedId || threadId) catchUpRef.current?.();
  }, [selectedId, threadId, client]);

  const clearActivity = useCallback((channelId: string) => {
    setActivity((previous) => {
      if (!previous.has(channelId)) return previous;
      const next = new Set(previous);
      next.delete(channelId);
      return next;
    });
  }, []);

  return { status, activity, clearActivity, live: client !== null, client };
}
