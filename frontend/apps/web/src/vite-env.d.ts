/// <reference types="vite/client" />

interface ImportMetaEnv {
  readonly VITE_ENABLE_SPIKES?: string;
  readonly VITE_PRODUCT_NAME?: string;
  readonly VITE_AUTH_AUTHORITY?: string;
  readonly VITE_AUTH_CLIENT_ID?: string;
  readonly VITE_CONTROL_PLANE_URL?: string;
  readonly VITE_REGIONS?: string;
  readonly VITE_MESSAGING_ENABLED?: string;
  readonly VITE_INVITATIONS_UI_ENABLED?: string;
  readonly VITE_PRESENCE_ENABLED?: string;
  readonly VITE_RICH_TEXT_ENABLED?: string;
  readonly VITE_MESSAGE_EDIT_ENABLED?: string;
  readonly VITE_MESSAGE_REPLY_ENABLED?: string;
  readonly VITE_MESSAGE_REACTIONS_ENABLED?: string;
  readonly VITE_MESSAGE_PINS_ENABLED?: string;
  readonly VITE_READ_STATE_ENABLED?: string;
  readonly VITE_THREADS_ENABLED?: string;
  readonly VITE_SCHEDULED_ENABLED?: string;
  readonly VITE_POLLS_ENABLED?: string;
  readonly VITE_ATTACHMENTS_ENABLED?: string;
  readonly VITE_PLAN_LIMITS_ENABLED?: string;
  readonly VITE_SIDEBAR_PREFS_ENABLED?: string;
  readonly VITE_DMS_ENABLED?: string;
  readonly VITE_SYNC_ENABLED?: string;
  readonly VITE_FORWARDING_ENABLED?: string;
  readonly VITE_SAVED_ENABLED?: string;
  readonly VITE_TYPING_ENABLED?: string;
  /** Set by vite.config.ts in tests when `CI` is set. */
  readonly BACKROOM_TEST_CI?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}
