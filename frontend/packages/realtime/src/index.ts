// Multi-cell SignalR client (MessagePack, WebSockets only). The SignalR library itself is loaded lazily on connect.
export {
  backoffWithJitter,
  TYPING_INTERVAL_MS,
  createRealtimeClient,
  type RealtimeClient,
  type RealtimeListener,
  type RealtimeOptions,
} from './client';
export { MAX_WATCHED_ACCOUNTS } from './events';
export type {
  ActivityState,
  ChannelCreated,
  ConnectionStatus,
  ConversationUpdated,
  CustomStatus,
  LiveMessage,
  LiveReaction,
  MembershipChanged,
  MessageDeleted,
  MessageEdited,
  MessagePosted,
  PresenceChanged,
  PresenceState,
  ReactionsChanged,
  RealtimeEventName,
  RealtimeEvents,
  SessionRevoked,
  UserTyping,
} from './events';
export type { Hub, HubFactory } from './hub';
