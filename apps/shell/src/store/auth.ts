/**
 * Authentication: current user, connectivity mode of the login, login/logout/refresh. A login response may carry
 * an existing session for this PC; it is handed to the session store here so screens need a single call.
 * `bootstrapStores()` resets every user-scoped slice when `user` drops to null (logout, `auth.expired`).
 */
import {
  isSessionOpen,
  type AuthExpiredReason,
  type AuthKind,
  type AuthLoginRequest,
  type AuthLoginResponse,
  type AuthRegisterRequest,
  type AuthStatusResponse,
  type ConnectivityState,
  type Money,
  type PcReadiness,
  type SessionEndReason,
  type User,
} from '@clubshell/contracts';
import { create } from 'zustand';
import { subscribeWithSelector } from 'zustand/middleware';
import { resetAnalyticsSession, track } from '@/lib/analytics';
import { log } from '@/lib/logger';
import {
  buildLoginRequest,
  createElsewhereRetry,
  elsewhereOf,
  type AuthCredentials,
  type ElsewhereInfo,
} from '@/lib/signIn';
import { api, toShellApiError, type ShellError } from '@/lib/tauri';
import { useSessionStore } from './session';
import { asShellError, type AsyncStatus } from './settings';

export type { AuthCredentials } from '@/lib/signIn';

/** What the lock screen shows the player who just left: time played and what the session cost. */
export interface LeaveReceipt {
  secondsUsed: number;
  cost: Money;
  /** `Date.now()` when it was taken; the lock screen shows it for a few seconds. */
  at: number;
}

/** Where the player's session is open after `409 activeSessionElsewhere` on a sign-in. */
export type ElsewhereSession = ElsewhereInfo;

/**
 * The player whose sign-in expired (`tokenExpired`) while their session was open; the Agent keeps it locked. A member
 * signs in again (any method) and plays on; a guest cannot (a new guest is another account): the desk unlocks it.
 */
export interface ReloginUser {
  userId: string;
  username: string;
  displayName: string;
  avatarUrl: string | null;
  guest: boolean;
}

/** A sign-out the Agent refused: the player is still signed in and the session still runs. */
export interface LogoutFailure {
  reason: SessionEndReason;
  error: ShellError;
}

export interface AuthState {
  user: User | null;
  mode: ConnectivityState;
  expiresAt: string | null;
  /** Set by `auth.expired`; cleared on the next login. */
  expiredReason: AuthExpiredReason | null;
  /** `true` once `auth_status` answered (router guards wait for it). */
  ready: boolean;
  status: AsyncStatus;
  error: ShellError | null;
  /** Set by `logout` when it ended a session; cleared on the next login or by `dismissReceipt`. */
  receipt: LeaveReceipt | null;
  /**
   * Whether the PC lets a player in yet (`auth.status` / `sys.readinessChanged`, SHELL_CHANGES 86): the sign-in screen
   * stays closed until the games disks are attached. `null` from an Agent that does not report it: ready. A property of
   * the PC, not of the player: it survives logout and `auth.expired`.
   */
  readiness: PcReadiness | null;
  /** The last sign-in was refused because the player's session is open on another PC (the dialog's data). */
  elsewhere: ElsewhereSession | null;
  /** Set by `auth.expired {tokenExpired}` with an open session: sign the same player in again and continue. */
  relogin: ReloginUser | null;
  /** The session is locked from the cash desk (`auth.status.lockedByStaff`): only the desk unlocks it. */
  lockedByStaff: boolean;
  /** The player has an unlock PIN (`auth.status.pinSet`); `null` until known. */
  pinSet: boolean | null;
  /** The last `logout` failed: shown with a retry instead of pretending the player left. */
  logoutFailure: LogoutFailure | null;
  /**
   * D-115: pay as you go starts by itself — after a fresh sign-in without a session, or once the player waiting without
   * money (or after their time ran out with none left) gets some. Never set by `auth.status` or by a sign-in that
   * brought its session back; cleared by a session's end and once a start was tried.
   */
  autoStartArmed: boolean;
}

/** Options of {@link AuthActions.login}. */
export interface LoginOptions {
  /** The player confirmed «end my session on the other PC and sign in here». */
  endElsewhere?: boolean;
}

export interface AuthActions {
  login(kind: AuthKind, creds?: AuthCredentials, opts?: LoginOptions): Promise<AuthLoginResponse>;
  loginGuest(displayName?: string): Promise<AuthLoginResponse>;
  /** A walk-in guest's desk seat (D-96): «Гость» with the four-digit code the cash desk gave. */
  loginGuestCode(code: string): Promise<AuthLoginResponse>;
  /** The player's own account from the lock screen (D-92): made by the server and signed in like a password login. */
  register(req: AuthRegisterRequest): Promise<AuthLoginResponse>;
  /**
   * Repeats the sign-in refused with `activeSessionElsewhere`, with `endElsewhere: true`. Its secrets were kept in
   * memory only for this and are forgotten as the retry is sent. `null` when there is nothing to repeat.
   */
  endElsewhereAndLogin(): Promise<AuthLoginResponse | null>;
  /** Drops the refused sign-in and its secrets. */
  cancelElsewhere(): void;
  /**
   * Ends the session (if any) and clears the user. `false` when the Agent refused: nothing is cleared and the failure
   * is in `logoutFailure` for the screen to show with a retry.
   */
  logout(reason?: SessionEndReason): Promise<boolean>;
  /** Tries the failed sign-out again (same reason). */
  retryLogout(): Promise<boolean>;
  dismissLogoutFailure(): void;
  /** `auth_status` → user + session; errors leave the current state untouched. */
  refresh(): Promise<AuthStatusResponse | null>;
  /** `auth_status` for the lock screen: who locked the session (`lockedByStaff`) and whether a PIN unlocks it. */
  refreshLock(): Promise<void>;
  /**
   * `auth_status` when the Agent reports an open session while the Shell has no player (D-100: the Agent restarted and
   * restored its player after the Shell's first read). Takes the player when the Agent has one; otherwise changes
   * nothing — no loading state, no error. `true` when a player was taken.
   */
  adoptSignIn(): Promise<boolean>;
  setUser(user: User | null): void;
  /** Merges a partial user update (profile edits, `wallet.updated` balance mirror). */
  updateUser(patch: Partial<User>): void;
  /** The wallet mirror: the main balance and, when known, the bonus account (D-106). */
  setBalance(balance: Money, bonus?: Money): void;
  setLockedByStaff(locked: boolean): void;
  onExpired(reason: AuthExpiredReason): void;
  onReadiness(readiness: PcReadiness): void;
  /** Pay as you go was started (or refused for good): nothing more starts by itself. */
  disarmAutoStart(): void;
  /** Pay as you go starts by itself as soon as it can (money arrives, «Играть дальше»). */
  armAutoStart(): void;
  clearRelogin(): void;
  clearError(): void;
  dismissReceipt(): void;
  reset(): void;
}

export type AuthStore = AuthState & AuthActions;

const initialState: AuthState = {
  user: null,
  mode: 'online',
  expiresAt: null,
  expiredReason: null,
  ready: false,
  status: 'idle',
  error: null,
  receipt: null,
  readiness: null,
  elsewhere: null,
  relogin: null,
  lockedByStaff: false,
  pinSet: null,
  logoutFailure: null,
  autoStartArmed: false,
};

/**
 * The secrets of a sign-in refused with `activeSessionElsewhere`, for the one retry with `endElsewhere`. Closure memory
 * only: never in the store (devtools, snapshots), never persisted; dropped on cancel, success, logout, expiry or the retry.
 */
const elsewhereRetry = createElsewhereRetry();

export const useAuthStore = create<AuthStore>()(
  subscribeWithSelector((set, get) => {
    /** Sends a sign-in; a refusal with `activeSessionElsewhere` opens the lock screen's dialog. */
    const signIn = async (req: AuthLoginRequest): Promise<AuthLoginResponse> => {
      set({ status: 'loading', error: null });
      try {
        const res = await elsewhereRetry.send(req, (r) => api.auth.login(r));
        signedIn(res);
        track('auth.login', {
          kind: req.kind,
          role: res.user.role,
          mode: res.mode,
          endElsewhere: req.endElsewhere === true,
        });
        return res;
      } catch (e) {
        const err = toShellApiError(e);
        set({ status: 'error', error: err.toJSON(), elsewhere: elsewhereRetry.armed ? elsewhereOf(err) : null });
        throw err;
      }
    };

    /** The state of a fresh sign-in (a login or a new account), its session handed to the session store. */
    const signedIn = (res: AuthLoginResponse): void => {
      resetAnalyticsSession();
      set({
        user: res.user,
        mode: res.mode,
        expiresAt: res.expiresAt,
        expiredReason: null,
        receipt: null,
        ready: true,
        status: 'ready',
        elsewhere: null,
        relogin: null,
        logoutFailure: null,
        lockedByStaff: false,
        pinSet: null,
        autoStartArmed: !res.session,
      });
      useSessionStore.getState().setSession(res.session ?? null);
    };

    return {
      ...initialState,

      login(kind, creds = {}, opts = {}) {
        return signIn(buildLoginRequest(kind, creds, opts.endElsewhere === true));
      },

      loginGuest(displayName) {
        return get().login('guest', displayName ? { username: displayName } : {});
      },

      loginGuestCode(code) {
        return get().login('guest', { code });
      },

      async register(req) {
        set({ status: 'loading', error: null });
        try {
          const res = await api.auth.register(req);
          signedIn(res);
          track('auth.register', { role: res.user.role, mode: res.mode });
          return res;
        } catch (e) {
          const err = toShellApiError(e);
          set({ status: 'error', error: err.toJSON() });
          throw err;
        }
      },

      async endElsewhereAndLogin() {
        const req = elsewhereRetry.take();
        set({ elsewhere: null });
        return req ? signIn(req) : null;
      },

      cancelElsewhere() {
        elsewhereRetry.clear();
        set({ elsewhere: null });
      },

      async logout(reason = 'user') {
        set({ status: 'loading', error: null, logoutFailure: null });
        let receipt: LeaveReceipt | null = null;
        try {
          const res = await api.auth.logout(reason);
          if (res.sessionEnded && res.session) {
            receipt = { secondsUsed: res.session.secondsUsed, cost: res.session.cost, at: Date.now() };
          }
        } catch (e) {
          // The Agent kept the player signed in (and the meter running): say so, never pretend they left.
          const error = asShellError(e);
          log.warn('auth.logout failed', error);
          track('auth.logoutFailed', { reason, code: error.code });
          set({ status: 'error', error, logoutFailure: { reason, error } });
          return false;
        }
        elsewhereRetry.clear();
        track('auth.logout', { reason });
        useSessionStore.getState().reset();
        set({ ...initialState, ready: true, status: 'ready', receipt, readiness: get().readiness });
        return true;
      },

      retryLogout() {
        return get().logout(get().logoutFailure?.reason ?? 'user');
      },

      dismissLogoutFailure() {
        set({ logoutFailure: null });
      },

      dismissReceipt() {
        set({ receipt: null });
      },

      async refresh() {
        set({ status: 'loading', error: null });
        try {
          const res = await api.auth.status();
          set({
            user: res.authenticated ? (res.user ?? null) : null,
            mode: res.mode,
            expiresAt: res.expiresAt ?? null,
            ready: true,
            status: 'ready',
            readiness: res.readiness ?? null,
            lockedByStaff: res.lockedByStaff === true,
            pinSet: res.pinSet ?? null,
          });
          useSessionStore.getState().setSession(res.authenticated ? (res.session ?? null) : null);
          return res;
        } catch (e) {
          const error = asShellError(e);
          log.warn('auth.status failed', error);
          set({ ready: true, status: 'error', error });
          return null;
        }
      },

      async adoptSignIn() {
        try {
          const res = await api.auth.status();
          if (!res.authenticated || !res.user || get().user) {
            return false;
          }
          log.info('auth.status: the Agent restored the signed-in player');
          set({
            user: res.user,
            mode: res.mode,
            expiresAt: res.expiresAt ?? null,
            ready: true,
            status: 'ready',
            error: null,
            readiness: res.readiness ?? get().readiness,
            lockedByStaff: res.lockedByStaff === true,
            pinSet: res.pinSet ?? null,
          });
          useSessionStore.getState().setSession(res.session ?? null);
          return true;
        } catch (e) {
          log.debug('auth.status (adopt) failed', asShellError(e));
          return false;
        }
      },

      async refreshLock() {
        try {
          const res = await api.auth.status();
          set({ lockedByStaff: res.lockedByStaff === true, pinSet: res.pinSet ?? null });
        } catch (e) {
          log.debug('auth.status (lock) failed', asShellError(e));
        }
      },

      setUser(user) {
        set({ user });
      },

      updateUser(patch) {
        set((s) => (s.user ? { user: { ...s.user, ...patch } } : {}));
      },

      setBalance(balance, bonus) {
        get().updateUser(bonus ? { balance, bonus } : { balance });
      },

      setLockedByStaff(locked) {
        set({ lockedByStaff: locked });
      },

      onExpired(reason) {
        track('auth.expired', { reason });
        const { user, readiness } = get();
        const session = useSessionStore.getState().session;
        // The Agent locked the open session when the token ran out: the same member signs in again and plays on.
        const relogin: ReloginUser | null =
          reason === 'tokenExpired' && user && session && isSessionOpen(session.state)
            ? {
                userId: user.id,
                username: user.username,
                displayName: user.displayName,
                avatarUrl: user.avatarUrl ?? null,
                guest: user.role === 'guest',
              }
            : null;
        elsewhereRetry.clear();
        useSessionStore.getState().reset();
        set({ ...initialState, ready: true, status: 'ready', expiredReason: reason, readiness, relogin });
      },

      onReadiness(readiness) {
        set({ readiness });
      },

      disarmAutoStart() {
        set({ autoStartArmed: false });
      },

      armAutoStart() {
        set({ autoStartArmed: true });
      },

      clearRelogin() {
        set({ relogin: null });
      },

      clearError() {
        set({ error: null, status: get().status === 'error' ? 'idle' : get().status });
      },

      reset() {
        elsewhereRetry.clear();
        set({ ...initialState, ready: get().ready, readiness: get().readiness });
      },
    };
  }),
);

/** Selector: the PC lets a player in (no readiness reported counts as ready, SHELL_CHANGES 86). */
export const selectPcReady = (s: AuthStore): boolean => s.readiness === null || s.readiness.state === 'ready';
/** Selector: logged in. */
export const selectIsAuthenticated = (s: AuthStore): boolean => s.user !== null;
/** Selector: guest account. */
export const selectIsGuest = (s: AuthStore): boolean => s.user?.role === 'guest';
