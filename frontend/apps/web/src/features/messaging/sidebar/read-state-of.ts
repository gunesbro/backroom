import { config } from '@/config';
import type { Channel } from '../api';

/** The channel's read state, unless the feature is off here (then the server's is ignored). */
export function readStateOf(channel: Channel) {
  return config.readStateEnabled ? channel.readState : undefined;
}
