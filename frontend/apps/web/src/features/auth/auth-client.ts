import type { TokenTarget } from './cell-tokens';

/** The signed-in account as the sign-in server describes it (OIDC profile claims). */
export type AuthUser = {
  email: string;
  /** The full name; the email when the account has none. */
  name: string;
  /** The first name for greetings; the full name when unknown. */
  givenName: string;
  /** The account id (the token's `sub`), when the sign-in client knows it; messages are attributed with it. */
  accountId?: string | undefined;
  /**
   * When the person authenticated, in ms: the token's `auth_time` or, without it, when the tokens of this sign-in were
   * first obtained (never a refresh). Used to tell a sign-in that follows a sign-out from one that precedes it.
   */
  signedInAt?: number | undefined;
};

/**
 * Sign-in for the app; the OIDC implementation is in oidc-auth-client.ts, the desktop app's in
 * desktop-auth-client.ts, and tests use a fake.
 */
export interface AuthClient {
  /**
   * Finishes a sign-in redirect or returns the current user; otherwise leaves for the sign-in page (web) or
   * rejects with {@link SignInRequiredError} (desktop, which then offers the browser sign-in, {@link browserSignIn}).
   */
  start: () => Promise<AuthUser>;
  signIn: () => Promise<void>;
  /**
   * A valid access token for one target (the control plane or one cell), renewed when needed. A cell whose scope this
   * sign-in lacks is authorized once (the web leaves for Keycloak; the desktop app asks for the browser sign-in) and
   * then rejects with CellUnavailableError until the next sign-in.
   */
  getAccessToken: (target: TokenTarget) => Promise<string>;
  signOut: () => Promise<void>;
  /** Only the desktop app signs in through the system browser while the app waits (docs/design DesktopLogin). */
  browserSignIn?: BrowserSignIn | undefined;
}

export interface BrowserSignIn {
  /** Opens the sign-in page in the system browser and resolves once the app has its session. */
  run: (locale: string) => Promise<void>;
  /** Opens the waiting sign-in in the browser again. */
  reopen: () => Promise<void>;
  /** The waiting sign-in's link, to paste into a browser by hand. */
  link: () => Promise<string | null>;
  /** Stops waiting; `run` then rejects with `cancelled`. */
  cancel: () => Promise<void>;
  /**
   * Gives up on the cell waiting for the browser sign-in (CellSignInPendingError); it then shows as unavailable until
   * the next sign-in. `run` is what adds it.
   */
  dismissCell: () => void;
}

/** No session yet: the desktop app shows its browser sign-in screen. */
export class SignInRequiredError extends Error {
  constructor() {
    super('Sign-in is required.');
    this.name = 'SignInRequiredError';
  }
}
