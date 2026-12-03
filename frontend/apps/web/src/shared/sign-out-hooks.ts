// Work that must be done before a sign-out leaves the page, such as deleting what the device holds for the account.
// Features register here so that the sign-in code does not know about them.

export type SignOutHook = (account: { accountId?: string | undefined }) => Promise<void> | void;

/** Longest a sign-out waits for its hooks: a stuck one must not keep the person signed in. */
export const SIGN_OUT_HOOK_TIMEOUT_MS = 3000;

const hooks = new Set<SignOutHook>();

/** Registers a hook; returns the function that removes it. */
export function onSignOut(hook: SignOutHook): () => void {
  hooks.add(hook);
  return () => {
    hooks.delete(hook);
  };
}

/** Runs every hook; a failing hook does not stop the sign-out. Returns undefined, with nothing awaited, when there is none. */
export function runSignOutHooks(account: { accountId?: string | undefined }): Promise<void> | undefined {
  if (hooks.size === 0) return undefined;
  return runAll(account);
}

async function runAll(account: { accountId?: string | undefined }): Promise<void> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const limit = new Promise<void>((resolve) => {
    timer = setTimeout(resolve, SIGN_OUT_HOOK_TIMEOUT_MS);
  });
  const all = Promise.allSettled([...hooks].map(async (hook) => hook(account))).then(() => undefined);
  await Promise.race([all, limit]);
  clearTimeout(timer);
}
