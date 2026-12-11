// Public surface of the messaging feature: channels and messages of an organization, served by its cell.
import { lazy } from 'react';

export {
  allowsLoopbackHttpCells,
  cellOrigin,
  LOOPBACK_HTTP_CELLS,
  createMessagingApi,
  MessagingApiContext,
  useMessagingEnabled,
  type Cell,
  type CellTokenSource,
  type MessagingApi,
  type MessagingApiFactory,
} from './api';

/** Deletes what the device holds for an account (the local cache); loads its code only when called. */
export const clearLocalCache = async (accountId: string): Promise<void> => {
  const { clearCache } = await import('./sync/cache');
  await clearCache(accountId);
  // The floors the sync set (plan limits) go with the cache they cut.
  const { forgetFloors } = await import('./plan-limits/boundary');
  forgetFloors();
};

export { createRealtimeFactory, RealtimeContext, type RealtimeFactory } from './realtime-context';

/** The organization's workspace, loaded only when an organization is opened. */
export const Workspace = lazy(() =>
  import('./workspace').then(({ Workspace: workspace }) => ({ default: workspace })),
);
