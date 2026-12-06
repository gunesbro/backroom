import { lazy } from 'react';

/** The custom time dialog loads as its own chunk, when it is first opened. */
export const LazyReminderDialog = lazy(() =>
  import('./reminder-dialog').then(({ ReminderDialog }) => ({ default: ReminderDialog })),
);
