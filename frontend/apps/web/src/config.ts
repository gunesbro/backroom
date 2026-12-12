// Build-time settings (Vite env). None of them is a secret: they are visible in the shipped bundle.

/** The AppHost's Keycloak realm; a production build must set VITE_AUTH_AUTHORITY. */
const DEVELOPMENT_AUTHORITY = 'https://localhost:8443/realms/backroom';

function required(name: string, value: string | undefined): string {
  if (!value) {
    throw new Error(`${name} is not set.`);
  }

  return value;
}

export const config = {
  /** The product name until branding is decided; the single setting the requirements call for. */
  productName: import.meta.env.VITE_PRODUCT_NAME ?? 'Backroom',
  auth: {
    /** The Keycloak realm, e.g. https://localhost:8443/realms/backroom. */
    authority: required(
      'VITE_AUTH_AUTHORITY',
      import.meta.env.VITE_AUTH_AUTHORITY ?? (import.meta.env.DEV ? DEVELOPMENT_AUTHORITY : undefined),
    ),
    clientId: import.meta.env.VITE_AUTH_CLIENT_ID ?? 'web',
  },
  /**
   * Feature flag: channels and messages (Phase 1 step 7), unfinished until live updates land. On in development
   * (.env.development), off in every other build unless VITE_MESSAGING_ENABLED=true.
   */
  messagingEnabled: import.meta.env.VITE_MESSAGING_ENABLED === 'true',
  /**
   * Feature flag: inviting people from the organization view (Phase 1 step 7). Needs messaging, because the cell is
   * reached through the same per-cell tokens, and the cell's own `Features:Invitations`. On in development.
   */
  invitationsUiEnabled: import.meta.env.VITE_INVITATIONS_UI_ENABLED === 'true',
  /**
   * Feature flag: the status menu and presence (Phase 2 step 28), with the servers' `Features:Presence`. Activity is
   * reported only to cells messaging connects to. On in development.
   */
  presenceEnabled: import.meta.env.VITE_PRESENCE_ENABLED === 'true',
  /**
   * Feature flag: the rich text composer (Phase 2 step 6): Lexical editor, formatting toolbar, blocks. Off: the plain
   * textarea. Off in development too (.env.development) until the server-side step 6 PR accepts client blocks.
   */
  richTextEnabled: import.meta.env.VITE_RICH_TEXT_ENABLED === 'true',
  /**
   * Feature flag: editing and deleting one's own messages (Phase 2 step 9), with the cells' `Features:MessageEdit`.
   * Editing uses the rich text editor, so it needs `richTextEnabled` too. Off: no edit or delete controls at all, but
   * edited messages and tombstones that arrive are still drawn. On in development.
   */
  messageEditEnabled: import.meta.env.VITE_MESSAGE_EDIT_ENABLED === 'true',
  /**
   * Feature flag: replying with a quote (Phase 2 step 9), with the cells' `Features:MessageReply`. Off: no reply
   * button or bar, but quotes that arrive are still drawn. On in development.
   */
  messageReplyEnabled: import.meta.env.VITE_MESSAGE_REPLY_ENABLED === 'true',
  /**
   * Feature flag: reactions (Phase 2 step 10), with the cells' `Features:MessageReactions`. Off: no "add reaction"
   * button; chips are drawn only where the server sends `reactions` (it omits them with its flag off). On in
   * development.
   */
  messageReactionsEnabled: import.meta.env.VITE_MESSAGE_REACTIONS_ENABLED === 'true',
  /**
   * Feature flag: pinned messages (Phase 2 step 10), with the cells' `Features:MessagePins`. Off: no pin button and no
   * Pinned panel; the pin mark is drawn only where the server sends `pinned` (it omits it with its flag off). On in
   * development.
   */
  messagePinsEnabled: import.meta.env.VITE_MESSAGE_PINS_ENABLED === 'true',
  /**
   * Feature flag: the typing indicator (Phase 2 step 10), with the cells' `Features:Typing`. Off: nothing is sent and
   * no line is shown. On in development.
   */
  typingEnabled: import.meta.env.VITE_TYPING_ENABLED === 'true',
  /**
   * Feature flag: read state (Phase 2 step 11), with the cells' `Features:ReadState`. Off: no unread counts, "Yeni"
   * line, banner, automatic reads, Esc shortcuts or seen line, whatever the server sends. On in development.
   */
  readStateEnabled: import.meta.env.VITE_READ_STATE_ENABLED === 'true',
  /**
   * Feature flag: threads (Phase 2 step 12), with the cells' `Features:Threads`. Off: no thread button, summary, label
   * or panel, whatever the server sends. A cell with threads off sends no `kind`, which also hides them. On in development.
   */
  threadsEnabled: import.meta.env.VITE_THREADS_ENABLED === 'true',
  /**
   * Feature flag: DMs and group DMs (Phase 2 step 8), with the cells' `Features:DirectMessages`. Off: no direct
   * messages section, new message dialog or group menu, and DMs the server lists are left out. On in development.
   */
  dmsEnabled: import.meta.env.VITE_DMS_ENABLED === 'true',
  /**
   * Feature flag: forwarding messages (Phase 2 step 16), with the cells' `Features:Forwarding`. Off: no "İlet" action
   * and no dialog code is loaded; copies that exist still show, because the server sends them. On in development.
   */
  forwardingEnabled: import.meta.env.VITE_FORWARDING_ENABLED === 'true',
  /**
   * Feature flag: saved messages and reminders (Phase 2 step 18), with the cells' `Features:SavedItems`. Off: no save or
   * reminder action, no "Kaydedilenler" view and no call; a cell with it off answers `404 messaging.saved_items_unavailable`.
   * On in development.
   */
  savedEnabled: import.meta.env.VITE_SAVED_ENABLED === 'true',
  /**
   * Feature flag: the local cache and sync (Phase 2 step 15), with the cells' `Features:ActivityFeed`. Off: nothing is
   * stored on the device, IndexedDB is never opened and no sync call is made; the app behaves as without it. On in
   * development.
   */
  syncEnabled: import.meta.env.VITE_SYNC_ENABLED === 'true',
  /**
   * Feature flag: sidebar sections and per-conversation prefs (Phase 2 step 17), with the cells' `Features:SidebarPrefs`.
   * Off: the sidebar is the plain channels and direct messages lists, no prefs or sections call is made, and there is no
   * "Tüm DM'ler" screen or entry to it. On in development.
   */
  sidebarPrefsEnabled: import.meta.env.VITE_SIDEBAR_PREFS_ENABLED === 'true',
  /**
   * Feature flag: scheduled messages and the off-hours warning (Phase 2 step 18), with the cells' `Features:ScheduledMessages`.
   * Off: no schedule menu in the composer, no "Zamanlanmış mesajlar" view and no call to the scheduled routes or to
   * `recipient-hours`. On in development.
   */
  scheduledEnabled: import.meta.env.VITE_SCHEDULED_ENABLED === 'true',
  /**
   * Polls (Phase 2 step 19): the composer's "+" menu entry, the poll row of a `poll` message and the poll calls. Off: a poll
   * message shows its question as plain text and no poll route is called. On in development.
   */
  pollsEnabled: import.meta.env.VITE_POLLS_ENABLED === 'true',
  /**
   * Attachments (Phase 2 step 22), with the cells' `Features:Attachments` and `Features:Files`: the composer's attach button,
   * drag and drop and paste, the upload calls, the files of a message and their download and delete. Off: nothing of it
   * is drawn or called, and a message shows no files. On in development.
   */
  attachmentsEnabled: import.meta.env.VITE_ATTACHMENTS_ENABLED === 'true',
  /**
   * Plan limits (Phase 2 step 20), with the cells' `Features:PlanLimits`: the notice at the boundary of the visible
   * history, "Görünür mesaj yok" in the lists, the placeholders for hidden originals and roots, and the delayed sync on
   * `HistoryBoundaryChanged`. Off: nothing of it is drawn or called. On in development.
   */
  planLimitsEnabled: import.meta.env.VITE_PLAN_LIMITS_ENABLED === 'true',
  /** The control plane's origin; empty means this origin (the development server proxies /api). */
  controlPlaneUrl: import.meta.env.VITE_CONTROL_PLANE_URL ?? '',
  /** Data regions offered for new organizations, comma-separated region ids. */
  regions: required(
    'VITE_REGIONS',
    import.meta.env.VITE_REGIONS ?? (import.meta.env.DEV ? 'eu-dev' : undefined),
  )
    .split(',')
    .map((region) => region.trim())
    .filter(Boolean),
} as const;
