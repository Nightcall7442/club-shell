/**
 * Frontend invoke wrapper (docs/TAURI_COMMANDS.md §4).
 *
 * Inside the Tauri webview every call goes through `@tauri-apps/api/core` and every event through
 * `@tauri-apps/api/event`. In a plain browser (`VITE_MOCK=1`, Vite dev, Playwright) calls are dispatched
 * to the in-memory mock registry in `@/mocks/handlers` and events to its bus, so the whole UI is usable
 * offline. Errors are always normalized to {@link ShellApiError}.
 */
import { invoke as tauriInvoke } from '@tauri-apps/api/core';
import { listen as tauriListen } from '@tauri-apps/api/event';
import type {
  Achievement,
  AgentEventMap,
  App,
  AppsLaunchResponse,
  RunningApp,
  AuthLoginRequest,
  AuthLoginResponse,
  AuthRegisterRequest,
  AuthLogoutResponse,
  AuthStatusResponse,
  Balance,
  Booking,
  BookingSeatsResponse,
  CallAdminCategory,
  ChatHistoryRequest,
  ChatHistoryResponse,
  ChatMarkReadResponse,
  ChatMessage,
  ErrorCode,
  Game,
  GameInstallStatus,
  GamesKillRequest,
  GamesKillResponse,
  GamesLaunchRequest,
  GamesListRequest,
  GamesListResponse,
  HardwareInfo,
  LaunchResult,
  Locale,
  Loyalty,
  Money,
  MonitorInfo,
  OkResponse,
  Order,
  PcInfo,
  PcMetrics,
  PlayerSettingsItem,
  Policy,
  PolicyReloadResponse,
  Product,
  ProfileUpdateRequest,
  QrLoginStart,
  ResetProfileResult,
  GpuPanelState,
  SysOpenGpuPanelResponse,
  SysSaveGpuBaselineResponse,
  RunningGame,
  ScheduledResult,
  Session,
  SessionEndReason,
  SessionEndResult,
  SessionQuote,
  SessionQuoteIpcRequest,
  SessionStartRequest,
  SessionTimeLeftResponse,
  SettingsSetRequest,
  ShellFeatures,
  ShellSettings,
  ShopOrderRequest,
  ShopOrdersRequest,
  ShopOrdersResponse,
  ShopProductsRequest,
  SysCallAdminResponse,
  SysLogClientErrorRequest,
  SysSetLocaleResponse,
  SysStaffSignInResponse,
  SysUnlockAdminResponse,
  Theme,
  TopupIntent,
  TopupProvider,
  Tournament,
  TournamentsLeaderboardResponse,
  TournamentsListRequest,
  UpdateApplyResponse,
  UpdateCheckResponse,
  UpdateComponent,
  User,
  UserStats,
  VolumeState,
  WalletHistoryRequest,
  WalletHistoryResponse,
  WalletRedeemPromoResponse,
  WalletTariffsResponse,
} from '@clubshell/contracts';
import { isErrorCode } from '@clubshell/contracts';
import { emitMock, registry, subscribeMock } from '@/mocks/handlers';
import { wireEventName } from './wireEventName';

export { wireEventName };

// ---------------------------------------------------------------------------------------------------------------------
// Errors
// ---------------------------------------------------------------------------------------------------------------------

/** Where a {@link ShellError} was produced. */
export type ShellErrorSource = 'ipc' | 'pipe' | 'tauri' | 'mock';

/** Error object a Tauri command rejects with (TAURI_COMMANDS.md §1.1). */
export type ShellError = {
  code: ErrorCode;
  message: string;
  details?: unknown;
  source?: ShellErrorSource;
};

/** Normalized error thrown by {@link invoke} and every `api.*` method. */
export class ShellApiError extends Error {
  readonly code: ErrorCode;
  readonly details?: unknown;
  readonly source: ShellErrorSource;

  constructor(e: ShellError) {
    super(e.message);
    this.name = 'ShellApiError';
    this.code = e.code;
    this.details = e.details ?? undefined;
    this.source = e.source ?? 'tauri';
  }

  /** Plain object form (for logging / analytics). */
  toJSON(): ShellError {
    return { code: this.code, message: this.message, details: this.details, source: this.source };
  }
}

/** `true` when `e` is a {@link ShellApiError} (also across module instances). */
export function isShellApiError(e: unknown): e is ShellApiError {
  return (
    e instanceof ShellApiError ||
    (typeof e === 'object' && e !== null && (e as { name?: unknown }).name === 'ShellApiError')
  );
}

/** Converts any rejection value into a {@link ShellApiError}. */
export function toShellApiError(e: unknown, fallbackSource: ShellErrorSource = 'tauri'): ShellApiError {
  if (e instanceof ShellApiError) {
    return e;
  }
  if (typeof e === 'object' && e !== null) {
    const o = e as { code?: unknown; message?: unknown; details?: unknown; source?: unknown };
    if (isErrorCode(o.code)) {
      const source =
        o.source === 'ipc' || o.source === 'pipe' || o.source === 'tauri' || o.source === 'mock'
          ? o.source
          : fallbackSource;
      return new ShellApiError({
        code: o.code,
        message: typeof o.message === 'string' ? o.message : o.code,
        details: o.details ?? undefined,
        source,
      });
    }
    if (e instanceof Error) {
      return new ShellApiError({
        code: 'internal',
        message: e.message,
        details: { name: e.name },
        source: fallbackSource,
      });
    }
  }
  return new ShellApiError({
    code: 'internal',
    message: typeof e === 'string' ? e : 'Unknown error',
    source: fallbackSource,
  });
}

// ---------------------------------------------------------------------------------------------------------------------
// Environment
// ---------------------------------------------------------------------------------------------------------------------

/** `true` when running inside the Tauri webview (and not forced into mock mode). */
export function isTauri(): boolean {
  return typeof window !== 'undefined' && window.__TAURI_INTERNALS__ !== undefined && import.meta.env.VITE_MOCK !== '1';
}

/** RFC 4122 v4 id; falls back to `getRandomValues` where `randomUUID` is unavailable (non-secure contexts). */
export function uuid(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x40;
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

// ---------------------------------------------------------------------------------------------------------------------
// invoke / listen
// ---------------------------------------------------------------------------------------------------------------------

/** Options of {@link invoke}. */
export interface InvokeOptions {
  /** Reject with `timeout` after this many ms (default 20 000; `games_launch` uses 120 000). */
  timeoutMs?: number;
  /** Abort → reject with `timeout` and `details.aborted = true`. */
  signal?: AbortSignal;
}

const DEFAULT_TIMEOUT_MS = 20_000;
const LAUNCH_TIMEOUT_MS = 120_000;

function withTimeout<T>(work: Promise<T>, cmd: string, opts: InvokeOptions | undefined): Promise<T> {
  const timeoutMs =
    opts?.timeoutMs ?? (cmd === 'games_launch' || cmd === 'apps_launch' ? LAUNCH_TIMEOUT_MS : DEFAULT_TIMEOUT_MS);
  const signal = opts?.signal;
  if (signal?.aborted) {
    return Promise.reject(
      new ShellApiError({ code: 'timeout', message: `${cmd} aborted`, details: { aborted: true }, source: 'pipe' }),
    );
  }
  return new Promise<T>((resolve, reject) => {
    let settled = false;
    const timer = setTimeout(() => {
      if (!settled) {
        settled = true;
        reject(
          new ShellApiError({
            code: 'timeout',
            message: `${cmd} timed out after ${timeoutMs} ms`,
            details: { timeoutMs },
            source: 'pipe',
          }),
        );
      }
    }, timeoutMs);
    const onAbort = (): void => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        reject(
          new ShellApiError({ code: 'timeout', message: `${cmd} aborted`, details: { aborted: true }, source: 'pipe' }),
        );
      }
    };
    signal?.addEventListener('abort', onAbort, { once: true });
    work.then(
      (v) => {
        if (!settled) {
          settled = true;
          clearTimeout(timer);
          signal?.removeEventListener('abort', onAbort);
          resolve(v);
        }
      },
      (e: unknown) => {
        if (!settled) {
          settled = true;
          clearTimeout(timer);
          signal?.removeEventListener('abort', onAbort);
          reject(toShellApiError(e));
        }
      },
    );
  });
}

/**
 * Calls a Tauri command (or its mock). Rejects with {@link ShellApiError} only.
 * `args` keys are camelCase (Tauri maps them to the snake_case Rust parameters).
 */
export function invoke<T>(cmd: string, args?: Record<string, unknown>, opts?: InvokeOptions): Promise<T> {
  if (isTauri()) {
    return withTimeout(tauriInvoke<T>(cmd, args), cmd, opts);
  }
  const handler = registry[cmd];
  if (!handler) {
    return Promise.reject(
      new ShellApiError({
        code: 'notFound',
        message: `No mock for command ${cmd}`,
        details: { name: cmd },
        source: 'mock',
      }),
    );
  }
  const work = Promise.resolve()
    .then(() => handler(args ?? {}))
    .then(
      (v) => v as T,
      (e: unknown) => Promise.reject(toShellApiError(e, 'mock')),
    );
  return withTimeout(work, cmd, opts);
}

/**
 * Subscribes to a Tauri event (`agent://…` / `kiosk://…`) or to the mock bus.
 * Returns a synchronous unsubscribe; an unsubscribe before the native listener is attached is honoured.
 */
export function listen<T>(event: string, handler: (payload: T) => void): () => void {
  if (!isTauri()) {
    return subscribeMock<T>(event, handler);
  }
  let active = true;
  let unlisten: (() => void) | null = null;
  tauriListen<T>(wireEventName(event), (e) => {
    if (active) {
      handler(e.payload);
    }
  }).then(
    (fn) => {
      if (active) {
        unlisten = fn;
      } else {
        fn();
      }
    },
    (e: unknown) => {
      console.warn(`[tauri] listen(${event}) failed`, e);
    },
  );
  return () => {
    active = false;
    if (unlisten) {
      unlisten();
      unlisten = null;
    }
  };
}

/** Dev only: fires an event on the mock bus (no-op inside Tauri). */
export function emitMockEvent<T>(event: string, payload: T): void {
  if (!isTauri()) {
    emitMock(event, payload);
  }
}

const ABSOLUTE_URL = /^(https?:|data:|blob:|asset:|tauri:|file:)/i;

/**
 * Resolves a ProgramData-relative asset path (`themes\…`, `cache\media\…`) to a URL the webview may load.
 * Absolute URLs pass through untouched.
 */
export function assetUrl(path: string): Promise<string> {
  if (path.length === 0 || ABSOLUTE_URL.test(path)) {
    return Promise.resolve(path);
  }
  return invoke<string>('kiosk_asset_url', { path });
}

// ---------------------------------------------------------------------------------------------------------------------
// Local (kiosk) types not covered by the contracts package
// ---------------------------------------------------------------------------------------------------------------------

/** Monitor as reported by the kiosk layer (`MonitorDto`); superset of the contracts `MonitorInfo`. */
export interface KioskMonitor extends MonitorInfo {
  name: string;
  x: number;
  y: number;
  scale: number;
}

/** Native overlay kind. */
export type OverlayKind = 'lock' | 'ads' | 'message' | 'hud' | 'switcher' | 'none';

/** Response of `kiosk_state`. */
export interface KioskState {
  agentConnected: boolean;
  fullscreen: boolean;
  guardActive: boolean;
  hooksActive: boolean;
  monitors: KioskMonitor[];
  idle: boolean;
  idleSec: number;
  gamepadConnected: boolean;
  locked: boolean;
  gameMode: boolean;
  overlay: OverlayKind;
  dev: boolean;
  version: string;
  devtools: boolean;
}

/** Snapshot of one gamepad (`kiosk_gamepad_state`). */
export interface GamepadState {
  index: number;
  connected: boolean;
  buttons: number;
  leftX: number;
  leftY: number;
  rightX: number;
  rightY: number;
  lt: number;
  rt: number;
}

/** Gamepad button names of `kiosk://gamepad`. */
export type GamepadButtonName =
  | 'a'
  | 'b'
  | 'x'
  | 'y'
  | 'lb'
  | 'rb'
  | 'back'
  | 'start'
  | 'ls'
  | 'rs'
  | 'up'
  | 'down'
  | 'left'
  | 'right'
  | 'guide';

/** Gamepad axis names of `kiosk://gamepad`. */
export type GamepadAxisName = 'leftX' | 'leftY' | 'rightX' | 'rightY' | 'lt' | 'rt';

/** Hotkey names of `kiosk://hotkey`. */
export type HotkeyName = 'exit' | 'callAdmin' | 'lock' | 'hud' | 'volumeUp' | 'volumeDown' | 'mute' | 'blocked';

/** `shell.json` as returned by `settings_get_shell_config`. */
export interface ShellConfig {
  version: number;
  locale: Locale;
  theme: string;
  ipc: {
    pipeName: string;
    connectTimeoutMs: number;
    requestTimeoutMs: number;
    reconnectMinMs: number;
    reconnectMaxMs: number;
  };
  kiosk: {
    fullscreen: boolean;
    topmostGuard: boolean;
    hideTaskbar: boolean;
    blockAltTab: boolean;
    blockWinKey: boolean;
    blockCtrlAltDel: boolean;
    hideCursorAfterSec: number;
    overlayOnLock: boolean;
    /** D-120: the Shell keeps a starting game's window in front (absent on an older Shell). */
    gameFrontWatch?: boolean;
    /** D-120: passive toasts also over a Direct3D exclusive-fullscreen game (absent on an older Shell). */
    toastsOverExclusiveFullscreen?: boolean;
    allowVirtualKeyboard: boolean;
    exitHotkey: string;
    adminPinHash: string | null;
  };
  idle: { timeoutSec: number; dimAfterSec: number; screensaverAfterSec: number };
  ads: {
    enabled: boolean;
    intervalSec: number;
    durationSec: number;
    playlist: { url: string; type: 'image' | 'video'; durationSec: number }[];
  };
  gamepad: { enabled: boolean; pollMs: number; deadzone: number; navigation: boolean };
  monitors: { primaryIndex: number; secondaryMode: 'black' | 'ads' | 'mirror' };
  ui: {
    defaultRoute: string;
    gridColumns: number;
    showClock: boolean;
    clockFormat: string;
    showMetricsOverlay: boolean;
    showSessionBar: boolean;
    coverAspect: string;
    currencyFormat: { locale: string; minorDigits: number };
  };
  features: ShellFeatures;
  sound: { uiSounds: boolean; defaultVolume: number };
  logging: { level: string; directory: string };
  devtools: boolean;
}

/** A refresh rate applied by `display_set_refresh_rate` that waits for `display_confirm`. */
export interface DisplayPending {
  /** Rate restored unless confirmed. */
  previousHz: number;
  /** ISO time the previous rate comes back on its own (local clock of this PC). */
  revertAt: string;
}

/** One display with its refresh rates (`display_list`, `commands/display.rs`). */
export interface DisplayInfo {
  index: number;
  /** GDI device name (`\\.\DISPLAY1`), the key of the other `display_*` commands. */
  device: string;
  primary: boolean;
  width: number;
  height: number;
  /** Current refresh rate in Hz (0 when unknown). */
  hz: number;
  /** Selectable rates at the current resolution, ascending. */
  rates: number[];
  pending: DisplayPending | null;
}

/** A program with an open window in the player's session (`kiosk_open_windows`), one per process. */
export interface OpenWindow {
  pid: number;
  /** Raw HWND of its front-most window: what `kiosk_focus_window` raises. */
  hwnd: number;
  title: string;
  /** Full path of the process image; empty when it cannot be read. */
  exePath: string;
  /** Exe icon as a `data:image/png` URL; `null` when the exe has none. */
  icon: string | null;
}

// ---------------------------------------------------------------------------------------------------------------------
// Typed command surface (one method per command in TAURI_COMMANDS.md §2)
// ---------------------------------------------------------------------------------------------------------------------

export const api = {
  auth: {
    login: (req: AuthLoginRequest): Promise<AuthLoginResponse> => invoke('auth_login', { req }),
    /** The player's own account (D-92): signed in at once, answered like `login`. */
    register: (req: AuthRegisterRequest): Promise<AuthLoginResponse> => invoke('auth_register', { req }),
    logout: (reason?: SessionEndReason): Promise<AuthLogoutResponse> => invoke('auth_logout', { reason }),
    status: (): Promise<AuthStatusResponse> => invoke('auth_status'),
    qrStart: (): Promise<QrLoginStart> => invoke('auth_qr_start'),
  },
  session: {
    get: (): Promise<Session | null> => invoke('session_get'),
    start: (req: SessionStartRequest): Promise<Session> => invoke('session_start', { req }),
    /** The server's price for this PC and player (day rate, discount); nothing is created or charged. */
    quote: (req: SessionQuoteIpcRequest): Promise<SessionQuote> => invoke('session_quote', { req }),
    end: (reason?: SessionEndReason): Promise<SessionEndResult> => invoke('session_end', { reason }),
    /** `idempotencyKey`: a repeat with the same key is the same purchase (`lib/buyTime.ts` holds it). */
    extend: (minutes: number, tariffId: string | undefined, idempotencyKey: string): Promise<Session> =>
      invoke('session_extend', { minutes, tariffId, idempotencyKey }),
    lock: (reason?: string): Promise<Session> => invoke('session_lock', { reason }),
    unlock: (secret: { password?: string; pin?: string }): Promise<Session> =>
      invoke('session_unlock', { password: secret.password, pin: secret.pin }),
    timeLeft: (): Promise<SessionTimeLeftResponse> => invoke('session_time_left'),
  },
  games: {
    list: (q?: GamesListRequest): Promise<GamesListResponse> => invoke('games_list', { q }),
    get: (gameId: string): Promise<Game> => invoke('games_get', { gameId }),
    launch: (req: GamesLaunchRequest): Promise<LaunchResult> => invoke('games_launch', { req }),
    kill: (target?: GamesKillRequest): Promise<GamesKillResponse> =>
      invoke('games_kill', {
        gameId: target?.gameId ?? undefined,
        pid: target?.pid ?? undefined,
        force: target?.force ?? undefined,
      }),
    running: (): Promise<RunningGame[]> => invoke('games_running'),
    installStatus: (gameId: string): Promise<GameInstallStatus> => invoke('games_install_status', { gameId }),
  },
  apps: {
    list: (): Promise<App[]> => invoke('apps_list'),
    /** A running app is brought to the front instead of started again (`alreadyRunning: true`). */
    launch: (appId: string, args?: string): Promise<AppsLaunchResponse> => invoke('apps_launch', { appId, args }),
    /** Apps running in the player's session, with every pid of each. */
    running: (): Promise<RunningApp[]> => invoke('apps_running'),
    /** Closes one app: its windows first, then whatever of it is left (never the Shell or a game). */
    kill: (appId: string): Promise<GamesKillResponse> => invoke('apps_kill', { appId }),
  },
  wallet: {
    balance: (): Promise<Balance> => invoke('wallet_balance'),
    tariffs: (zone?: string): Promise<WalletTariffsResponse> => invoke('wallet_tariffs', { zone }),
    history: (q?: WalletHistoryRequest): Promise<WalletHistoryResponse> => invoke('wallet_history', { q }),
    topupIntent: (amount: Money, provider: TopupProvider): Promise<TopupIntent> =>
      invoke('wallet_topup_intent', { amount, provider }),
    /** The member's own promo code (D-88): the bonus credited and the new balance. */
    redeemPromo: (code: string): Promise<WalletRedeemPromoResponse> => invoke('wallet_redeem_promo', { code }),
  },
  shop: {
    products: (q?: ShopProductsRequest): Promise<Product[]> => invoke('shop_products', { q }),
    order: (req: ShopOrderRequest): Promise<Order> => invoke('shop_order', { req }),
    orderStatus: (orderId: string): Promise<Order> => invoke('shop_order_status', { orderId }),
    orders: (q?: ShopOrdersRequest): Promise<ShopOrdersResponse> => invoke('shop_orders', { q }),
  },
  chat: {
    history: (q?: ChatHistoryRequest): Promise<ChatHistoryResponse> => invoke('chat_history', { q }),
    send: (text: string, roomId?: string): Promise<ChatMessage> =>
      invoke('chat_send', { text, roomId, idempotencyKey: uuid() }),
    markRead: (upToMessageId: string, roomId?: string): Promise<ChatMarkReadResponse> =>
      invoke('chat_mark_read', { upToMessageId, roomId }),
  },
  booking: {
    seats: (date: string): Promise<BookingSeatsResponse> => invoke('booking_seats', { date }),
    reserve: (pcId: string, from: string, to: string): Promise<Booking> =>
      invoke('booking_reserve', { pcId, from, to }),
    cancel: (bookingId: string): Promise<Booking> => invoke('booking_cancel', { bookingId }),
  },
  tournaments: {
    list: (q?: TournamentsListRequest): Promise<Tournament[]> => invoke('tournaments_list', { q }),
    join: (tournamentId: string): Promise<Tournament> => invoke('tournaments_join', { tournamentId }),
    leaderboard: (tournamentId: string, limit?: number): Promise<TournamentsLeaderboardResponse> =>
      invoke('tournaments_leaderboard', { tournamentId, limit }),
  },
  profile: {
    get: (): Promise<User> => invoke('profile_get'),
    update: (patch: ProfileUpdateRequest): Promise<User> => invoke('profile_update', { patch }),
    stats: (): Promise<UserStats> => invoke('profile_stats'),
    achievements: (): Promise<Achievement[]> => invoke('profile_achievements'),
    loyalty: (): Promise<Loyalty> => invoke('profile_loyalty'),
    gameSettings: (): Promise<PlayerSettingsItem[]> => invoke('profile_game_settings'),
    resetGameSettings: (gameId: string): Promise<PlayerSettingsItem[]> =>
      invoke('profile_game_settings_reset', { gameId }),
  },
  settings: {
    get: (): Promise<ShellSettings> => invoke('settings_get'),
    set: (patch: SettingsSetRequest): Promise<ShellSettings> => invoke('settings_set', { patch }),
    getTheme: (name?: string): Promise<Theme> => invoke('settings_get_theme', { name }),
    listThemes: (): Promise<string[]> => invoke('settings_list_themes'),
    getShellConfig: (): Promise<ShellConfig> => invoke('settings_get_shell_config'),
  },
  policy: {
    get: (): Promise<Policy> => invoke('policy_get'),
    reload: (force?: boolean): Promise<PolicyReloadResponse> => invoke('policy_reload', { force }),
  },
  system: {
    pcInfo: (): Promise<PcInfo> => invoke('sys_pc_info'),
    hardware: (refresh?: boolean): Promise<HardwareInfo> => invoke('sys_hardware', { refresh }),
    metrics: (): Promise<PcMetrics> => invoke('sys_metrics'),
    callAdmin: (category: CallAdminCategory, message?: string): Promise<SysCallAdminResponse> =>
      invoke('sys_call_admin', { category, message }),
    reboot: (delaySec?: number, reason?: string): Promise<ScheduledResult> =>
      invoke('sys_reboot', { delaySec, reason }),
    shutdown: (delaySec?: number, reason?: string): Promise<ScheduledResult> =>
      invoke('sys_shutdown', { delaySec, reason }),
    lockScreen: (reason?: string): Promise<OkResponse> => invoke('sys_lock_screen', { reason }),
    setVolume: (level: number, muted?: boolean): Promise<VolumeState> => invoke('sys_set_volume', { level, muted }),
    setLocale: (locale: Locale): Promise<SysSetLocaleResponse> => invoke('sys_set_locale', { locale }),
    unlockAdmin: (pin: string): Promise<SysUnlockAdminResponse> => invoke('sys_unlock_admin', { pin }),
    /** A staff member's PIN from the admin console: the Agent signs the kiosk out so they sign in to their own Windows account. */
    staffSignIn: (pin: string, minutes?: number): Promise<SysStaffSignInResponse> =>
      invoke('sys_staff_sign_in', { pin, minutes }),
    /** SHELL_CHANGES 76: the player profile is reset without ending the session; this Shell restarts with it. */
    resetProfile: (adminToken: string): Promise<ResetProfileResult> => invoke('sys_reset_profile', { adminToken }),
    /** D-127: the video card panels of this PC (the Agent's hardware inventory, installed for the kiosk account). */
    gpuPanels: (adminToken: string): Promise<GpuPanelState[]> => invoke('sys_gpu_panels', { adminToken }),
    /** D-127: the administrator opens a video card panel over the shell. */
    openGpuPanel: (adminToken: string, vendor: GpuVendor): Promise<SysOpenGpuPanelResponse> =>
      invoke('sys_open_gpu_panel', { adminToken, vendor }),
    /** D-127: the PC's NVIDIA settings become its standard, put back after every reboot. */
    saveGpuBaseline: (adminToken: string): Promise<SysSaveGpuBaselineResponse> =>
      invoke('sys_save_gpu_baseline', { adminToken }),
    ackAdminMessage: (id: string): Promise<OkResponse> => invoke('sys_ack_admin_message', { id }),
    logClientError: (e: SysLogClientErrorRequest): Promise<void> =>
      invoke<null>('sys_log_client_error', { e }).then(() => undefined),
    updateCheck: (): Promise<UpdateCheckResponse> => invoke('update_check'),
    updateApply: (component: UpdateComponent): Promise<UpdateApplyResponse> => invoke('update_apply', { component }),
  },
  kiosk: {
    state: (): Promise<KioskState> => invoke('kiosk_state'),
    setGuard: (active: boolean): Promise<void> => invoke<null>('kiosk_set_guard', { active }).then(() => undefined),
    setFullscreen: (on: boolean): Promise<void> => invoke<null>('kiosk_set_fullscreen', { on }).then(() => undefined),
    showOverlay: (kind: OverlayKind, payload?: Record<string, unknown>): Promise<void> =>
      invoke<null>('kiosk_show_overlay', { kind, payload }).then(() => undefined),
    /** The admin PIN dialog opened or closed: under the desk's lock the native layer gives it the input meanwhile. */
    adminPrompt: (open: boolean): Promise<void> => invoke<null>('kiosk_admin_prompt', { open }).then(() => undefined),
    monitors: (): Promise<KioskMonitor[]> => invoke('kiosk_monitors'),
    moveToMonitor: (index: number): Promise<void> =>
      invoke<null>('kiosk_move_to_monitor', { index }).then(() => undefined),
    virtualKeyboard: (show: boolean): Promise<void> =>
      invoke<null>('kiosk_virtual_keyboard', { show }).then(() => undefined),
    /** `user`: the player asked for it (HUD "back to ClubShell"); only then does it work during a game. */
    focus: (user?: boolean): Promise<void> =>
      invoke<null>('kiosk_focus', user ? { user } : undefined).then(() => undefined),
    exit: (adminToken: string, action: 'explorer' | 'quit'): Promise<void> =>
      invoke<null>('kiosk_exit', { adminToken, action }).then(() => undefined),
    reload: (): Promise<void> => invoke<null>('kiosk_reload').then(() => undefined),
    openDevtools: (): Promise<void> => invoke<null>('kiosk_open_devtools').then(() => undefined),
    gamepadState: (): Promise<GamepadState[]> => invoke('kiosk_gamepad_state'),
    idleReset: (): Promise<void> => invoke<null>('kiosk_idle_reset').then(() => undefined),
    i18nBundle: (locale: Locale): Promise<Record<string, string>> => invoke('kiosk_i18n_bundle', { locale }),
    assetUrl: (path: string): Promise<string> => invoke('kiosk_asset_url', { path }),
    openWindows: (): Promise<OpenWindow[]> => invoke('kiosk_open_windows'),
    /** Brings the program to the front (the Shell goes behind it); `false` when it would not come. */
    focusWindow: (hwnd: number): Promise<boolean> => invoke('kiosk_focus_window', { hwnd }),
  },
  pc: {
    mouse: (): Promise<PcMouseSettings> => invoke('pc_mouse_get'),
    setMouse: (patch: Partial<PcMouseSettings>): Promise<PcMouseSettings> => invoke('pc_mouse_set', { patch }),
    audioOutputs: (): Promise<PcAudioOutputs> => invoke('pc_audio_outputs'),
    setAudioOutput: (deviceId: string): Promise<PcAudioOutputs> => invoke('pc_audio_set_output', { deviceId }),
    gpuPanels: (): Promise<GpuPanelInfo[]> => invoke('pc_gpu_panels'),
    openGpuPanel: (vendor: GpuVendor): Promise<void> =>
      invoke<null>('pc_gpu_panel_open', { vendor }).then(() => undefined),
  },
  display: {
    list: (): Promise<DisplayInfo[]> => invoke('display_list'),
    /** Mode switches blank the screen for a moment; the result carries the confirmation countdown. */
    setRefreshRate: (device: string, hz: number): Promise<DisplayInfo> =>
      invoke('display_set_refresh_rate', { device, hz }),
    confirm: (device: string): Promise<DisplayInfo> => invoke('display_confirm', { device }),
    revert: (device: string): Promise<DisplayInfo> => invoke('display_revert', { device }),
  },
};

/** Type of the {@link api} object. */
export type ShellApi = typeof api;

// ---------------------------------------------------------------------------------------------------------------------
// Typed events
// ---------------------------------------------------------------------------------------------------------------------

/** Payload per `kiosk://<name>` event as delivered to the UI (normalized from the native payloads, §3.2). */
export interface KioskEventMap {
  idle: { idle: boolean; seconds: number; stage?: 'active' | 'dim' | 'idle' | 'screensaver' };
  gamepad: {
    kind: 'button' | 'axis';
    name: string;
    value: number;
    gamepadId: number;
    pressed?: boolean;
    connected?: boolean;
  };
  hotkey: { name: string; combo?: string };
  monitorChanged: MonitorInfo[];
  connectivity: { connected: boolean; state: string; attempts?: number; since?: string };
  themeChanged: { name: string; theme?: Theme };
  localeChanged: { locale: Locale };
  focus: { focused: boolean; foregroundProcess?: string };
  overlay: { kind: string; payload?: unknown };
}

/** Kiosk event name. */
export type KioskEventName = keyof KioskEventMap;

/** Raw shapes emitted by the Rust side (`kiosk/*.rs`, `gamepad.rs`, `agent/events.rs`). */
interface RawKioskPayloads {
  idle: { idle: boolean; idleSec: number; stage: 'active' | 'dim' | 'idle' | 'screensaver' };
  gamepad: {
    index: number;
    button?: GamepadButtonName;
    axis?: GamepadAxisName;
    value: number;
    pressed?: boolean;
    connected?: boolean;
  };
  hotkey: { name: string; combo: string };
  monitorChanged: { monitors: KioskMonitor[]; primaryIndex: number; reason: string };
  connectivity: { agent: 'connected' | 'disconnected' | 'connecting'; attempts: number; since: string };
  themeChanged: Theme;
  localeChanged: { locale: Locale };
  focus: { hasFocus: boolean; foregroundProcess?: string };
  overlay: { kind: string; payload?: unknown };
}

type KioskNormalizers = { [K in KioskEventName]: (raw: RawKioskPayloads[K]) => KioskEventMap[K] };

const normalizeKiosk: KioskNormalizers = {
  idle: (raw) => ({ idle: raw.idle, seconds: raw.idleSec, stage: raw.stage }),
  gamepad: (raw) => {
    if (raw.button !== undefined) {
      const pressed = raw.pressed ?? raw.value > 0.5;
      return { kind: 'button', name: raw.button, value: pressed ? 1 : 0, gamepadId: raw.index, pressed };
    }
    if (raw.axis !== undefined) {
      return { kind: 'axis', name: raw.axis, value: raw.value, gamepadId: raw.index };
    }
    return {
      kind: 'button',
      name: 'connection',
      value: raw.connected ? 1 : 0,
      gamepadId: raw.index,
      connected: raw.connected ?? false,
    };
  },
  hotkey: (raw) => ({ name: raw.name, combo: raw.combo }),
  monitorChanged: (raw) => raw.monitors,
  connectivity: (raw) => ({
    connected: raw.agent === 'connected',
    state: raw.agent,
    attempts: raw.attempts,
    since: raw.since,
  }),
  themeChanged: (raw) => ({ name: raw.name, theme: raw }),
  localeChanged: (raw) => ({ locale: raw.locale }),
  focus: (raw) => ({ focused: raw.hasFocus, foregroundProcess: raw.foregroundProcess }),
  overlay: (raw) => ({ kind: raw.kind, payload: raw.payload }),
};

/** Event name prefix helpers. */
export const agentEventName = <K extends keyof AgentEventMap>(name: K): `agent://${K}` => `agent://${name}`;
export const kioskEventName = <K extends KioskEventName>(name: K): `kiosk://${K}` => `kiosk://${name}`;

export const events = {
  /** Subscribes to `agent://<name>` with the payload type from the contracts. */
  on<K extends keyof AgentEventMap>(name: K, h: (p: AgentEventMap[K]) => void): () => void {
    return listen<AgentEventMap[K]>(agentEventName(name), h);
  },
  /** Subscribes to `kiosk://<name>`; native payloads are normalized to {@link KioskEventMap}. */
  onKiosk<K extends KioskEventName>(name: K, h: (p: KioskEventMap[K]) => void): () => void {
    const normalize = normalizeKiosk[name] as (raw: RawKioskPayloads[K]) => KioskEventMap[K];
    return listen<RawKioskPayloads[K]>(kioskEventName(name), (raw) => h(normalize(raw)));
  },
};

// ---------------------------------------------------------------------------------------------------------------------
// Player PC settings (`pc_*`, local): put back to the club's values when the player leaves
// ---------------------------------------------------------------------------------------------------------------------

/** `pc_mouse_get` / `pc_mouse_set`: Windows pointer speed (1–20), "Enhance pointer precision", double-click time. */
export interface PcMouseSettings {
  speed: number;
  enhancePrecision: boolean;
  doubleClickMs: number;
}

/** Rough kind of an audio output (endpoint form factor), for its icon. */
export type PcAudioKind = 'speakers' | 'headphones' | 'headset' | 'digital' | 'other';

/** One active audio output. */
export interface PcAudioOutput {
  id: string;
  name: string;
  kind: PcAudioKind;
  /** What games and the desktop play to. */
  isDefault: boolean;
}

/** `pc_audio_outputs`: `canSwitch: false` when this PC cannot change the default device (the list is read-only). */
export interface PcAudioOutputs {
  devices: PcAudioOutput[];
  canSwitch: boolean;
}

/** Graphics-card vendor with a control panel. */
export type GpuVendor = 'nvidia' | 'amd' | 'intel';

/** How the Shell found a vendor panel on this PC (`pc_gpu_panels`). */
export type GpuPanelFound = 'registered' | 'provisioned' | 'staged' | 'machine' | 'packageFolder' | 'classic';

/** Why the player's button would not open a panel; `pc_gpu_panel_open` fails with the same `details.reason`. */
export type GpuPanelBlocked = 'noSession' | 'notAllowed' | 'otherVendors' | 'notInstalled';

/**
 * `pc_gpu_panels` item, one per vendor: what the Shell and the Agent know of its panel. The UI shows the button for the
 * PC's card whatever `installed` says; a click on one that cannot open says why.
 */
export interface GpuPanelInfo {
  vendor: GpuVendor;
  /** Product name (not translated). */
  name: string;
  /** Found on this PC by the Shell or the Agent. */
  installed: boolean;
  /** How the Shell found it; `null` when it did not. */
  found: GpuPanelFound | null;
  /** The Agent lets the player open it now; `null` when the Agent did not answer. */
  players: boolean | null;
  /** Why the button would not open it; `null` when nothing is known to stop it. */
  blocked: GpuPanelBlocked | null;
}
