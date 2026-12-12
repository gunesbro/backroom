/**
 * Loads the lazy modules the messaging workspace reaches while it runs, so no test's wait includes their first load
 * (a cold transform of the editor stack can block a busy machine for seconds, and a wait that expires meanwhile fails
 * although nothing is wrong). Call it in `beforeAll` of every test file that renders the workspace.
 */
export async function preloadWorkspaceModules(): Promise<void> {
  await Promise.all([
    import('./workspace'),
    import('./rich-text/rich-field'),
    import('./message-editor'),
    import('./channel-info-dialog'),
    import('./pins-panel'),
    import('./thread-panel'),
    import('./forward-dialog'),
    import('./threads-view'),
    import('./sidebar/personal-sidebar'),
    import('./attachments/attachment-list'),
    import('./attachments/attachment-tray'),
  ]);
}
