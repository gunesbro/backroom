export type MainTab = 'messages' | 'pins' | 'files' | 'links';

/** The id of a tab's button and of the panel it controls, from a base made by the caller with `useId`. */
export const tabId = (base: string, tab: MainTab) => `${base}-tab-${tab}`;
export const panelId = (base: string, tab: MainTab) => `${base}-panel-${tab}`;
