/**
 * In-memory mock of every Tauri command (TAURI_COMMANDS.md §2) plus the event bus that stands in for
 * `@tauri-apps/api/event` outside the webview. Stateful: login → session, a 1 s session ticker with
 * warnings, shop orders that progress, chat echoes, top-ups that settle. Errors are plain
 * `{ code, message, details, source: 'mock' }` objects; `lib/tauri.ts` normalizes them.
 *
 * Handy accounts: `demo` / `1234`, `vip` / `1234`, guest. User PIN `1234`, admin PIN `0000`.
 * Add `?mock=auth` to the URL to boot already logged in with an active session, `?mock=qr` to have the QR
 * handshake confirm itself a few seconds after it is shown.
 */
import type {
  Achievement,
  AdminMessage,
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
  ChatHistoryResponse,
  ChatMarkReadResponse,
  ChatMessage,
  ErrorCode,
  Game,
  GameInstallStatus,
  GameStateChanged,
  GamesKillResponse,
  GamesLaunchRequest,
  GamesListRequest,
  GamesListResponse,
  HardwareInfo,
  LaunchResult,
  Locale,
  Loyalty,
  Money,
  Notification,
  OkResponse,
  Order,
  OrderStatus,
  PcInfo,
  PcMetrics,
  Policy,
  PolicyReloadResponse,
  Product,
  ProfileUpdateRequest,
  QrLoginStart,
  RemoteControlEvent,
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
  UserPrefs,
  PlayerSettingsItem,
  AuthExpiredReason,
  ShellClub,
  ShellSettings,
  ShopOrderRequest,
  ShopOrdersResponse,
  SysCallAdminResponse,
  SysSetLocaleResponse,
  SysStaffSignInResponse,
  SysUnlockAdminResponse,
  GpuPanelState,
  SysOpenGpuPanelResponse,
  SysSaveGpuBaselineResponse,
  ResetProfileResult,
  Tariff,
  Theme,
  TopupIntent,
  TopupProvider,
  Tournament,
  TournamentsLeaderboardResponse,
  Transaction,
  UpdateApplyResponse,
  UpdateCheckResponse,
  UpdateProgress,
  UpdateReady,
  User,
  UserStats,
  VolumeState,
  WalletHistoryResponse,
  WalletRedeemPromoResponse,
  WalletTariffsResponse,
} from '@clubshell/contracts';
import { tariffPriceFor } from '@clubshell/contracts';
import type {
  DisplayInfo,
  GamepadState,
  GpuPanelInfo,
  GpuVendor,
  KioskState,
  OpenWindow,
  PcAudioOutputs,
  PcMouseSettings,
  ShellConfig,
} from '@/lib/tauri';
import { lookFromBranding } from '@/lib/look';
import { rearmWarnings, startWarnings, stepMoneyWarnings, stepWarnings, warningMarks } from '@/lib/lowTime';
import { builtinThemes, DEFAULT_THEME } from '@/theme/themes';
import {
  ACHIEVEMENTS,
  ADMIN_ID,
  ADMIN_NAME,
  ADMIN_REPLIES,
  APPS,
  BOOKINGS,
  CHAT_MESSAGES,
  GAMES,
  GUEST_TEMPLATE,
  HARDWARE,
  KIOSK_STATE,
  LEADERBOARD,
  LOYALTY,
  METRICS,
  DEMO_CLUB,
  MOCK_ADMIN_PIN,
  MOCK_CARDS,
  MOCK_CREDENTIALS,
  MOCK_USER_PIN,
  MONITORS,
  NOTIFICATIONS,
  ORDERS,
  PC,
  PC_ID,
  PC_INFO,
  PLAYER_GAME_SETTINGS,
  POLICY,
  PRODUCTS,
  QR_START,
  ROOM_ID,
  SEATS,
  SESSION,
  SETTINGS,
  SHELL_CONFIG,
  SLOT_MINUTES,
  STATS,
  TARIFFS,
  TOURNAMENTS,
  TRANSACTIONS,
  UPDATE_MANIFEST,
  USER,
  USER_ID,
  VIP_USER,
  uzs,
  PC_AUDIO_OUTPUTS,
  PC_GPU_PANELS,
  MOCK_GPU_PANEL_NAMES,
  type MockGpuPanel,
  PC_MOUSE,
  OPEN_WINDOWS,
} from './data';

// ---------------------------------------------------------------------------------------------------------------------
// Bus / registry / errors
// ---------------------------------------------------------------------------------------------------------------------

/** A mock command implementation. */
export type MockHandler = (args: Record<string, unknown>) => unknown | Promise<unknown>;

/** Command name → handler. Filled at module load; `lib/tauri.ts` dispatches here outside Tauri. */
export const registry: Record<string, MockHandler> = {};

/** Registers (or overrides) a mock command. */
export function registerMock(cmd: string, handler: MockHandler): void {
  registry[cmd] = handler;
}

type Listener = (payload: unknown) => void;
const bus = new Map<string, Set<Listener>>();

/** Fires an event (`agent://…` / `kiosk://…`) to every mock subscriber, asynchronously like Tauri does. */
export function emitMock<T>(event: string, payload: T): void {
  const set = bus.get(event);
  if (!set || set.size === 0) {
    return;
  }
  const listeners = Array.from(set);
  queueMicrotask(() => {
    for (const l of listeners) {
      try {
        l(payload);
      } catch (e) {
        console.error(`[mock] listener for ${event} threw`, e);
      }
    }
  });
}

/** Subscribes to a mock event; returns the unsubscribe. */
export function subscribeMock<T>(event: string, handler: (payload: T) => void): () => void {
  let set = bus.get(event);
  if (!set) {
    set = new Set();
    bus.set(event, set);
  }
  const l: Listener = (p) => handler(p as T);
  set.add(l);
  return () => {
    set?.delete(l);
  };
}

/** Throws a `ShellError`-shaped object with `source: 'mock'`. */
export function mockError(code: ErrorCode, message?: string, details?: Record<string, unknown>): never {
  throw { code, message: message ?? code, details: details ?? null, source: 'mock' as const };
}

// ---------------------------------------------------------------------------------------------------------------------
// Small utilities
// ---------------------------------------------------------------------------------------------------------------------

const delay = (ms: number): Promise<void> => new Promise((r) => setTimeout(r, ms));
const latency = (): Promise<void> => delay(80 + Math.random() * 170);
const nowIso = (): string => new Date().toISOString();
const isoIn = (sec: number): string => new Date(Date.now() + sec * 1000).toISOString();

function newId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  const b = new Uint8Array(16);
  crypto.getRandomValues(b);
  const h = Array.from(b, (x) => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-4${h.slice(13, 16)}-8${h.slice(17, 20)}-${h.slice(20)}`;
}

const str = (args: Record<string, unknown>, key: string): string | undefined => {
  const v = args[key];
  return typeof v === 'string' ? v : undefined;
};
const num = (args: Record<string, unknown>, key: string): number | undefined => {
  const v = args[key];
  return typeof v === 'number' && Number.isFinite(v) ? v : undefined;
};
const bool = (args: Record<string, unknown>, key: string): boolean | undefined => {
  const v = args[key];
  return typeof v === 'boolean' ? v : undefined;
};
const obj = <T>(args: Record<string, unknown>, key: string): T | undefined => {
  const v = args[key];
  return typeof v === 'object' && v !== null ? (v as T) : undefined;
};

const clone = <T>(v: T): T => JSON.parse(JSON.stringify(v)) as T;
const money = (amount: number): Money => ({ amount: Math.round(amount), currency: 'UZS' });

// ---------------------------------------------------------------------------------------------------------------------
// State
// ---------------------------------------------------------------------------------------------------------------------

interface QrState {
  token: string;
  expiresAt: number;
  confirmedAt: number | null;
}

interface MockState {
  user: User | null;
  expiresAt: string | null;
  session: Session | null;
  balance: Balance;
  transactions: Transaction[];
  orders: Order[];
  messages: ChatMessage[];
  bookings: Booking[];
  tournaments: Tournament[];
  games: Game[];
  running: RunningGame[];
  /** Apps started through `apps_launch` (each with one fake window in `kiosk_open_windows`). */
  apps: RunningApp[];
  settings: ShellSettings;
  gameSettings: PlayerSettingsItem[];
  policy: Policy;
  volume: VolumeState;
  qr: QrState | null;
  adminToken: { token: string; expiresAt: number } | null;
  lastCallAdminAt: number;
  adminAttempts: number[];
  /** Times of this PC's wrong cards in the last 15 minutes (D-75). */
  cardFailures: number[];
  idempotency: Map<string, unknown>;
  kiosk: KioskState;
  updateReady: boolean;
  /** The session was locked from the cash desk (`auth.status.lockedByStaff`; `session.unlock` → `403 staffLock`). */
  lockedByStaff: boolean;
  /** The token ran out with the session open: the Agent locked it until the same player signs in again. */
  lockedByExpiry: boolean;
  /** The member's session is open on another PC (`409 activeSessionElsewhere` until `endElsewhere: true`). */
  elsewhere: { pcId: string; pcName: string } | null;
  /**
   * The walk-in guest the desk seated on this PC (`simulate.deskGuest`) and the seat's code (D-96): «guest» sign-in with
   * that code takes their session, as the server; wrong codes are counted like wrong cards.
   */
  deskGuest: { user: User; code: string | null } | null;
  /** Wrong desk-guest codes on this PC (ms timestamps), as the server's per-PC lockout. */
  guestCodeFailures: number[];
  /** Every sign-in attempt, without its secrets (tests read `endElsewhere`). */
  loginLog: { kind: string; endElsewhere: boolean }[];
  /** One-shot failures by command (`simulate.failNext`). */
  failNext: Record<string, { code: ErrorCode; message: string; details?: Record<string, unknown> }[]>;
  /** The club server is unreachable (`simulate.connectivity('offline')`): quotes and pay as you go are refused. */
  serverOffline: boolean;
  /** Each member's Shell preferences and favourites as the server keeps them (D-86), by user id. */
  accountPrefs: Record<string, UserPrefs>;
  /** The PC's own values of those keys while a member's are applied, restored at sign-out; `null` with none applied. */
  deviceSettings: AccountSettings | null;
  /** Every save of a member's preferences to the server (tests read it). */
  prefsSaves: { userId: string; prefs: UserPrefs }[];
}

function balanceFor(user: User | null): Balance {
  return {
    userId: user?.id ?? USER_ID,
    amount: user ? { ...user.balance } : uzs(0),
    bonus: user?.bonus ? { ...user.bonus } : user?.role === 'guest' ? uzs(0) : uzs(5_000),
    currency: 'UZS',
    updatedAt: nowIso(),
  };
}

function freshState(): MockState {
  return {
    user: null,
    expiresAt: null,
    session: null,
    balance: balanceFor(null),
    transactions: clone(TRANSACTIONS),
    orders: clone(ORDERS),
    messages: clone(CHAT_MESSAGES),
    bookings: clone(BOOKINGS),
    tournaments: clone(TOURNAMENTS),
    games: clone(GAMES),
    running: [],
    apps: [],
    settings: {
      ...clone(SETTINGS),
      club: withLook(withPcLabel(withSignup(withScreensaver(demoClubRequested() ? clone(DEMO_CLUB) : null)))),
    },
    gameSettings: clone(PLAYER_GAME_SETTINGS),
    policy: clone(POLICY),
    volume: { level: SETTINGS.volume, muted: SETTINGS.muted },
    qr: null,
    adminToken: null,
    lastCallAdminAt: 0,
    adminAttempts: [],
    cardFailures: [],
    guestCodeFailures: [],
    idempotency: new Map(),
    kiosk: clone(KIOSK_STATE),
    updateReady: false,
    lockedByStaff: false,
    lockedByExpiry: false,
    elsewhere: null,
    deskGuest: null,
    loginLog: [],
    failNext: {},
    serverOffline: false,
    accountPrefs: {},
    deviceSettings: null,
    prefsSaves: [],
  };
}

/** Mutable mock state (exposed for tests and `window.__clubshellMock`). */
export const mockState: MockState = freshState();

const AUTH_STORAGE_KEY = 'clubshell.mock.auth';
let started = false;
const timers = new Set<ReturnType<typeof setTimeout>>();

function later(ms: number, fn: () => void): void {
  const t = setTimeout(() => {
    timers.delete(t);
    fn();
  }, ms);
  timers.add(t);
}

// ---------------------------------------------------------------------------------------------------------------------
// Auth helpers
// ---------------------------------------------------------------------------------------------------------------------

function requireUser(): User {
  if (!mockState.user) {
    mockError('unauthorized', 'Not logged in', { reason: 'notLoggedIn' });
  }
  return mockState.user;
}

function requireSession(): Session {
  const s = mockState.session;
  if (!s || (s.state !== 'active' && s.state !== 'paused')) {
    mockError('sessionNotActive', 'No active session');
  }
  return s;
}

function persistAuth(username: string | null): void {
  try {
    if (username) {
      sessionStorage.setItem(AUTH_STORAGE_KEY, username);
    } else {
      sessionStorage.removeItem(AUTH_STORAGE_KEY);
    }
  } catch {
    // storage unavailable (private mode / thumbnail capture)
  }
}

/** `YYYY-MM-DD` of a local date. */
function isoDay(d: Date): string {
  const p = (n: number): string => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}`;
}

/**
 * `?birth=none` in the URL: the signed-in member has no date of birth (an account made before D-107: nothing is asked on
 * the PC, it only matters in the minors' forbidden hours); `?birth=minor` — a 14-year-old (D-108).
 */
function withBirth(user: User): User {
  if (typeof window === 'undefined' || user.role === 'guest') return user;
  const raw = new URLSearchParams(window.location.search).get('birth');
  if (raw === 'none') return { ...user, birthDate: null };
  if (raw === 'minor') {
    const d = new Date();
    return { ...user, birthDate: isoDay(new Date(d.getFullYear() - 14, d.getMonth(), d.getDate() - 1)) };
  }
  return user;
}

/**
 * `?money=none` in the URL: the signed-in member has nothing on the balance nor on the bonus account (D-115: «Пополните
 * баланс на кассе», and a `simulate.counterTopUp` starts pay as you go by itself).
 */
function withMoney(user: User): User {
  if (typeof window === 'undefined' || user.role === 'guest') return user;
  return new URLSearchParams(window.location.search).get('money') === 'none'
    ? { ...user, balance: uzs(0), bonus: uzs(0) }
    : user;
}

/**
 * `?curfew=now` in the URL: the minors' forbidden hours are on now (D-108), as the server would refuse; `?curfew=soon` —
 * they start in 30 minutes, so a longer purchase is refused with what still fits.
 */
function curfewMode(): 'now' | 'soon' | null {
  const raw = typeof window === 'undefined' ? null : new URLSearchParams(window.location.search).get('curfew');
  return raw === 'now' || raw === 'soon' ? raw : null;
}

/**
 * The server's rule 5 (D-107/D-108) for the player's own purchase of `minutes` on top of `leftSec`. Without a date of
 * birth the age is unknown: refused in the forbidden hours only (the owner's change in 1.0.32), never taken for an adult.
 */
function checkCurfew(user: User, minutes: number | null, leftSec = 0): void {
  if (user.role === 'guest') return;
  if (!user.birthDate) {
    if (curfewMode() === 'now') {
      mockError('policyDenied', 'Укажите дату рождения', { rule: 'birthDateRequired', reason: 'birthDateRequired' });
    }
    return;
  }
  const d = new Date();
  const [y, m, day] = user.birthDate.split('-').map(Number) as [number, number, number];
  const age = d.getFullYear() - y - (d.getMonth() + 1 < m || (d.getMonth() + 1 === m && d.getDate() < day) ? 1 : 0);
  if (age >= 18) return;
  const mode = curfewMode();
  const hours = { from: '22:00', to: '06:00' };
  if (mode === 'now') {
    mockError('policyDenied', 'Несовершеннолетним нельзя играть с 22:00 до 06:00', {
      rule: 'minorCurfew',
      reason: 'minorCurfew',
      ...hours,
    });
  }
  if (mode === 'soon' && minutes !== null && leftSec / 60 + minutes > 30) {
    mockError('validation', 'Несовершеннолетним нельзя играть с 22:00 до 06:00', {
      field: 'minutes',
      reason: 'curfew',
      maxMinutes: Math.max(0, 30 - Math.ceil(leftSec / 60)),
      ...hours,
    });
  }
}

function setUser(user: User): void {
  if (mockState.user && mockState.user.id !== user.id) {
    leaveAccount();
  }
  mockState.user = clone(withMoney(withBirth(user)));
  mockState.expiresAt = isoIn(3600);
  mockState.balance = balanceFor(mockState.user);
  // The server sends the bonus account with the player (D-106).
  mockState.user.bonus = { ...mockState.balance.bonus };
  persistAuth(user.username);
  enterAccount(user);
}

/** Signs the player out of the mock: the PC's own settings come back, as the Agent does it. */
function clearUser(): void {
  mockState.user = null;
  leaveAccount();
}

// ----- account preferences (D-86) -------------------------------------------------------------------------------------

/** The keys of `ShellSettings` a member's account keeps. */
type AccountSettings = Pick<ShellSettings, 'theme' | 'locale' | 'volume' | 'muted' | 'uiSounds' | 'showMetricsOverlay'>;

function accountSettings(s: ShellSettings): AccountSettings {
  return {
    theme: s.theme,
    locale: s.locale,
    volume: s.volume,
    muted: s.muted,
    uiSounds: s.uiSounds,
    showMetricsOverlay: s.showMetricsOverlay,
  };
}

/** A member signed in: their saved preferences go over the PC's, and the Shell is told (`settings.changed`). */
function enterAccount(user: User): void {
  if (user.role === 'guest' || mockState.deviceSettings) {
    return;
  }
  const s = mockState.settings;
  mockState.deviceSettings = accountSettings(s);
  const prefs = mockState.accountPrefs[user.id];
  if (prefs) {
    if (prefs.theme != null && s.availableThemes.includes(prefs.theme)) {
      s.theme = prefs.theme;
    }
    s.locale = prefs.locale ?? s.locale;
    s.volume = prefs.volume ?? s.volume;
    s.muted = prefs.muted ?? s.muted;
    s.uiSounds = prefs.uiSounds ?? s.uiSounds;
    s.showMetricsOverlay = prefs.showMetricsOverlay ?? s.showMetricsOverlay;
  }
  s.favorites = [...(prefs?.favorites ?? [])];
  s.mouse = prefs?.mouse ? { ...prefs.mouse } : null;
  s.accountPrefs = true;
  mockState.volume = { level: s.volume, muted: s.muted };
  emitMock('agent://settings.changed', clone(s));
}

/** Nobody (or a guest) is signed in any more: the PC's own settings are back. */
function leaveAccount(): void {
  const device = mockState.deviceSettings;
  if (!device) {
    return;
  }
  const s = mockState.settings;
  Object.assign(s, device, { favorites: [], accountPrefs: false, mouse: null });
  mockState.deviceSettings = null;
  mockState.volume = { level: s.volume, muted: s.muted };
  emitMock('agent://settings.changed', clone(s));
}

/** What the member chose is written to their account (`PUT /users/{id}/prefs`), not to the PC. */
function saveAccount(): void {
  const user = mockState.user;
  if (!user || !mockState.deviceSettings) {
    return;
  }
  const prefs: UserPrefs = {
    ...accountSettings(mockState.settings),
    favorites: [...(mockState.settings.favorites ?? [])],
    mouse: mockState.settings.mouse ?? null,
  };
  mockState.accountPrefs[user.id] = prefs;
  mockState.prefsSaves.push({ userId: user.id, prefs: clone(prefs) });
  // The Agent tells the Shell how the save went (D-114).
  emitMock('agent://sync.status', { kind: 'prefs', state: 'saved', at: new Date().toISOString() });
}

/** `player` / `player`: a member without an unlock PIN (the unlock form opens on the password). */
const PLAYER_USER: User = {
  ...USER,
  id: '00000000-0000-4000-8000-000000000203',
  username: 'player',
  displayName: 'Player',
  balance: uzs(20_000),
};

function makeGuest(displayName?: string | null): User {
  const n = Math.floor(100 + Math.random() * 900);
  return {
    ...GUEST_TEMPLATE,
    id: newId(),
    username: `guest${n}`,
    displayName: displayName && displayName.trim().length > 0 ? displayName.trim() : `Guest ${n}`,
    createdAt: nowIso(),
  };
}

function activeSessionFor(user: User): Session {
  const s = clone(SESSION);
  s.id = newId();
  s.userId = user.id;
  s.startedAt = new Date(Date.now() - 33 * 60_000).toISOString();
  s.endsAt = isoIn(87 * 60);
  return s;
}

// ---------------------------------------------------------------------------------------------------------------------
// Wallet helpers
// ---------------------------------------------------------------------------------------------------------------------

function tariffById(id: string): Tariff {
  const t = TARIFFS.find((x) => x.id === id);
  if (!t) {
    mockError('notFound', 'Tariff not found', { name: id });
  }
  return t;
}

/**
 * A ledger entry as the server posts it (D-106): a `bonus` entry moves the bonus account; a `charge` (play time) takes the
 * bonus first and the balance for the rest; a `refund` of a session's time gives the bonus back first, up to what that
 * session took from it. Everything else — the bar, top-ups — moves the balance only.
 */
function pushTransaction(type: Transaction['type'], amount: Money, description: string, ref: string | null): void {
  const user = requireUser();
  const bonus = Math.max(0, mockState.balance.bonus.amount);
  const taken = (session: string): number =>
    Math.max(
      0,
      -mockState.transactions
        .filter((t) => t.ref === session && t.bonus === true && (t.type === 'charge' || t.type === 'refund'))
        .reduce((a, t) => a + t.amount.amount, 0),
    );
  const fromBonus =
    type === 'bonus'
      ? amount.amount
      : type === 'charge' && amount.amount < 0
        ? -Math.min(bonus, -amount.amount)
        : type === 'refund' && amount.amount > 0 && ref !== null
          ? Math.min(amount.amount, taken(ref))
          : 0;
  const fromMain = amount.amount - fromBonus;
  const at = nowIso();
  const nextBonus = money(Math.max(0, bonus + fromBonus));
  if (fromBonus !== 0) {
    mockState.transactions.unshift({
      id: newId(),
      userId: user.id,
      type,
      amount: money(fromBonus),
      balanceAfter: { ...nextBonus },
      description: type === 'charge' || type === 'refund' ? `${description} · бонусы` : description,
      createdAt: at,
      ref,
      bonus: true,
    });
  }
  user.balance = money(user.balance.amount + fromMain);
  user.bonus = { ...nextBonus };
  mockState.balance = { ...balanceFor(user), bonus: nextBonus };
  if (fromMain !== 0 || fromBonus === 0) {
    mockState.transactions.unshift({
      id: newId(),
      userId: user.id,
      type,
      amount: money(fromMain),
      balanceAfter: { ...user.balance },
      description,
      createdAt: at,
      ref,
    });
  }
  emitMock('agent://wallet.updated', clone(mockState.balance));
}

/** The demo VIP's loyalty level gives 10 % off, so the quote's discount shows in a demo. */
const VIP_DISCOUNT_PCT = 10;

/**
 * What the server would charge (`POST /sessions/quote`): the list price, no day rate, the player's discount; rounded to
 * whole sums as the server does. A package costs its price for its minutes.
 */
function quoteFor(tariff: Tariff, minutes: number | null, user: User | null): SessionQuote {
  const priced = tariff.isPackage ? (tariff.packageMinutes ?? tariff.minMinutes) : (minutes ?? 60);
  const base = tariffPriceFor(tariff, priced);
  const discountPct = user?.role === 'vip' ? VIP_DISCOUNT_PCT : 0;
  const total = money(Math.round((base.amount * (100 - discountPct)) / 100 / 100) * 100);
  return {
    minutes: priced,
    base,
    total,
    dayPct: 100,
    discountPct,
    discountReason: discountPct > 0 ? 'loyalty' : null,
    package: tariff.isPackage,
  };
}

/** 402 unless the balance covers `required`; play time (`forTime`) may take the bonus account too (D-106), the bar never. */
function assertFunds(required: Money, forTime = false): void {
  const user = requireUser();
  const available = money(user.balance.amount + (forTime ? Math.max(0, mockState.balance.bonus.amount) : 0));
  if (available.amount < required.amount) {
    mockError('insufficientFunds', 'Insufficient funds', { required, available });
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// Session engine
// ---------------------------------------------------------------------------------------------------------------------

/**
 * The club's low-time marks (D-109) as the Agent has them from the server config: 10, 7, 5 and the last minute unless a
 * test sets its own (`simulate.warningMinutes`).
 */
let warningMinutes: number[] | null = null;

/** As the Agent and the server: one `session.warning`, and, while a game runs, the native overlay's toast (Rust side). */
function emitWarning(s: Session, minutesLeft: number): void {
  const warning = {
    sessionId: s.id,
    minutesLeft,
    secondsLeft: s.secondsLeft >= 0 ? s.secondsLeft : minutesLeft * 60,
    endsAt: s.endsAt,
  };
  emitMock('agent://session.warning', warning);
  if (minutesLeft > 0 && (mockState.kiosk.gameMode || mockState.running.length > 0) && !mockState.lockedByStaff) {
    emitMock('kiosk://overlay', { kind: 'message', payload: warning });
  }
}

function emitSession(): void {
  // Nobody signed in (a session kept after the token ran out): nothing to tell the lock screen.
  if (mockState.session && mockState.user) {
    emitMock('agent://session.updated', clone(mockState.session));
  }
}

function endSession(reason: SessionEndReason): SessionEndResult {
  const s = mockState.session;
  if (!s) {
    mockError('sessionNotActive', 'No active session');
  }
  const tariff = TARIFFS.find((t) => t.id === s.tariffId) ?? TARIFFS[0];
  let charged = money(0);
  let refunded = money(0);
  if (s.isPrepaid) {
    // As the server: a player's own end (or the idle sign-out) returns nothing; only the desk refunds unused time.
    if (reason === 'admin' && s.secondsLeft > 60 && tariff && !tariff.isPackage) {
      refunded = tariffPriceFor(tariff, Math.floor(s.secondsLeft / 60));
      pushTransaction('refund', refunded, 'Возврат за неиспользованное время', s.id);
    }
  } else if (tariff) {
    charged = tariffPriceFor(tariff, Math.ceil(s.secondsUsed / 60));
    if (charged.amount > 0) {
      pushTransaction(
        'charge',
        money(-charged.amount),
        `Постоплата ${Math.ceil(s.secondsUsed / 60)} мин · ${tariff.name}`,
        s.id,
      );
    }
  }
  const ended: Session = {
    ...s,
    state: 'ended',
    secondsLeft: 0,
    endsAt: nowIso(),
    pausedAt: null,
    cost: s.isPrepaid ? s.cost : charged,
  };
  mockState.session = null;
  mockState.running = [];
  mockState.apps = [];
  mockState.kiosk.gameMode = false;
  mockState.lockedByStaff = false;
  mockState.lockedByExpiry = false;
  emitMock('agent://session.ended', { session: clone(ended), reason, charged });
  return { session: ended, charged, refunded };
}

function tick(): void {
  const s = mockState.session;
  // A session kept for a player whose token ran out waits for them.
  if (!s || !mockState.user) {
    return;
  }
  if (s.state === 'active' || s.state === 'locked' || s.state === 'ending') {
    s.secondsUsed += 1;
    if (s.secondsLeft > 0) {
      s.secondsLeft -= 1;
      s.endsAt = isoIn(s.secondsLeft);
      const step = stepWarnings(warningMarks(warningMinutes), s.warningsSent, s.secondsLeft);
      s.warningsSent = step.sent;
      if (step.warn !== null) {
        emitWarning(s, step.warn);
      }
      if (s.secondsLeft === 0) {
        emitMock('agent://session.warning', { sessionId: s.id, minutesLeft: 0, secondsLeft: 0, endsAt: s.endsAt });
        endSession('timeUp');
        return;
      }
    } else if (s.secondsLeft === -1) {
      const tariff = TARIFFS.find((t) => t.id === s.tariffId);
      if (tariff) {
        s.cost = tariffPriceFor(tariff, Math.ceil(s.secondsUsed / 60));
        // The member's own pay as you go is capped by the money (balance + bonuses, D-106): the server warns when it
        // pays for 10, 7, 5 and 1 more minutes (D-109). A desk's postpaid seat here has no cap.
        if (!s.payAtDesk && mockState.user) {
          const available = mockState.user.balance.amount + Math.max(0, mockState.balance.bonus.amount);
          const step = stepMoneyWarnings(
            warningMarks(warningMinutes),
            s.warningsSent,
            available,
            s.secondsUsed,
            (seconds) => tariffPriceFor(tariff, Math.ceil(seconds / 60)).amount,
          );
          s.warningsSent = step.sent;
          if (step.warn !== null) {
            emitWarning(s, step.warn);
          }
          // As the server's tick (D-10): the minute the money cannot pay for does not start — the session ends there.
          if (tariffPriceFor(tariff, Math.ceil((s.secondsUsed + 1) / 60)).amount > available) {
            endSession('timeUp');
            return;
          }
        }
      }
    }
    emitSession();
  }
}

let metricsSeq = 0;
function metricsSample(): PcMetrics {
  metricsSeq += 1;
  const gameRunning = mockState.running.length > 0;
  const wobble = (base: number, amp: number): number =>
    Math.max(0, Math.round(base + Math.sin(metricsSeq / 3) * amp + (Math.random() - 0.5) * amp));
  return {
    cpuPct: wobble(gameRunning ? 62 : METRICS.cpuPct, 8),
    gpuPct: wobble(gameRunning ? 88 : METRICS.gpuPct, 6),
    ramUsedMb: wobble(gameRunning ? 16_400 : METRICS.ramUsedMb, 300),
    temps: {
      cpu: wobble(gameRunning ? 71 : METRICS.temps.cpu, 2),
      gpu: wobble(gameRunning ? 68 : METRICS.temps.gpu, 2),
    },
    fps: gameRunning ? wobble(214, 20) : null,
    netMbps: { up: Math.round(wobble(24, 10)) / 10, down: Math.round(wobble(187, 60)) / 10 },
    uptimeSec: METRICS.uptimeSec + metricsSeq * 5,
    at: nowIso(),
  };
}

function bootFromUrl(): void {
  if (typeof window === 'undefined') {
    return;
  }
  let wantAuth = false;
  try {
    wantAuth = new URLSearchParams(window.location.search).get('mock') === 'auth';
  } catch {
    wantAuth = false;
  }
  let stored: string | null = null;
  try {
    stored = sessionStorage.getItem(AUTH_STORAGE_KEY);
  } catch {
    stored = null;
  }
  const username = wantAuth ? 'demo' : stored;
  if (!username) {
    return;
  }
  const user =
    username === 'vip'
      ? VIP_USER
      : username === 'player'
        ? PLAYER_USER
        : username.startsWith('guest')
          ? makeGuest(username)
          : USER;
  setUser(user);
  if (wantAuth || stored === 'demo' || stored === 'vip') {
    mockState.session = activeSessionFor(user);
  }
}

/**
 * `?topup=off`: online top-up off, as the central server sends it while it has no payment provider — the wallet then
 * shows the counter's steps (`__clubshellMock.simulate.counterTopUp()` plays the cashier).
 */
function topupFromUrl(): void {
  if (typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('topup') === 'off') {
    mockState.settings.features = { ...mockState.settings.features, topup: false };
  }
}

function ensureStarted(): void {
  if (started) {
    return;
  }
  started = true;
  bootFromUrl();
  topupFromUrl();
  setInterval(tick, 1000);
  setInterval(() => emitMock('agent://sys.metrics', metricsSample()), 5000);
  later(1500, () => emitMock('kiosk://connectivity', { agent: 'connected', attempts: 0, since: nowIso() }));
  later(2500, () =>
    emitMock('agent://sys.connectivity', { state: 'online', since: nowIso(), queuedEvents: 0, serverLatencyMs: 24 }),
  );
  if (typeof window !== 'undefined') {
    (window as unknown as { __clubshellMock: unknown }).__clubshellMock = {
      state: mockState,
      emit: emitMock,
      simulate,
      registry,
      reset: resetMock,
    };
  }
}

/** Resets every piece of mock state (tests). Timers keep running. */
export function resetMock(): void {
  for (const t of timers) {
    clearTimeout(t);
  }
  timers.clear();
  Object.assign(mockState, freshState());
  persistAuth(null);
}

// ---------------------------------------------------------------------------------------------------------------------
// Dev simulation helpers (also on window.__clubshellMock.simulate)
// ---------------------------------------------------------------------------------------------------------------------

/**
 * `?pcLabel=<format>[,large][,-lock][,-idle][,-topBar]` in the URL: how the owner set the PC's label (D-95), e.g.
 * `?pcLabel=number,large` or `?pcLabel=name,-topBar`.
 */
function withPcLabel(club: ShellClub | null): ShellClub | null {
  const raw = typeof window === 'undefined' ? null : new URLSearchParams(window.location.search).get('pcLabel');
  if (raw === null) return club;
  const [format = 'nameZone', ...flags] = raw.split(',');
  return {
    ...(club ?? {}),
    pcLabel: {
      format,
      large: flags.includes('large'),
      lock: !flags.includes('-lock'),
      idle: !flags.includes('-idle'),
      topBar: !flags.includes('-topBar'),
    },
  };
}

/**
 * Ready-made layouts for `?look=<preset>` (D-105), in the console's storage shape (`settings.branding`).
 * `poster`: the logo large in the middle, no clock on the lock screen, the owner's texts; `minimal`: a small logo
 * top right, no name, no price list or badge on the idle screen, Inter headings and a blue-grey tint.
 */
function lookPresets(): Record<string, Record<string, unknown>> {
  return {
    poster: {
      font: 'unbounded',
      lock: {
        logo: { position: 'center', size: 'xl', name: true },
        clock: false,
        dim: 45,
        title: { ru: 'Вход в зал', uz: 'Zalga kirish', en: 'Welcome to the arena' },
        subtitle: { ru: 'Карта, QR или логин', en: 'Card, QR or your login' },
      },
      idle: { logo: { position: 'center', size: 'xl' }, cta: { ru: 'Нажмите любую клавишу', en: 'Press any key' } },
      desktop: { logo: { size: 'l' } },
    },
    minimal: {
      font: 'inter',
      tint: '#16202C',
      lock: { logo: { position: 'topRight', size: 's', name: false }, language: false, blur: true },
      idle: {
        logo: { position: 'bottomLeft', size: 'l', name: true },
        prices: false,
        freeBadge: false,
        wallpaperUrl: '/mock-art/cs2-hero.jpg',
        dim: 30,
      },
      desktop: { logo: { size: 's', name: false } },
    },
  };
}

/**
 * `?look=<preset>` or `?look=<json>` in the URL: the owner's player-screen designer (D-105), e.g. `?look=poster`,
 * `?look=minimal` or `?look={"lock":{"logo":{"position":"topCenter","size":"l"}}}` (the console's storage shape, turned
 * into `shell.club.look` as the server does). `?logo=demo` adds a logo picture.
 */
function withLook(club: ShellClub | null): ShellClub | null {
  if (typeof window === 'undefined') return club;
  const params = new URLSearchParams(window.location.search);
  let next = club;
  if (params.get('logo') === 'demo') next = { ...(next ?? {}), logoUrl: '/mock-art/club-logo.svg' };
  const raw = params.get('look');
  if (raw === null) return next;
  let branding: Record<string, unknown> | undefined = lookPresets()[raw];
  if (!branding) {
    try {
      const parsed: unknown = JSON.parse(raw);
      branding = parsed && typeof parsed === 'object' ? (parsed as Record<string, unknown>) : {};
    } catch {
      branding = {};
    }
  }
  return { ...(next ?? {}), look: lookFromBranding(branding, next?.wallpaperUrl ?? null) };
}

/** `?screensaver=<sec>` in the URL: the owner's screensaver (D-87) after that many seconds; `0` — turned off. */
function withScreensaver(club: ShellClub | null): ShellClub | null {
  const raw = typeof window === 'undefined' ? null : new URLSearchParams(window.location.search).get('screensaver');
  if (raw === null) return club;
  const sec = Number(raw);
  return { ...(club ?? {}), screensaver: { enabled: sec > 0, afterSec: Math.max(0, sec), items: [] } };
}

/**
 * `?signup=on` in the URL: the owner allows players to create their own account on the lock screen (D-92);
 * `?signup=rules` — and the club has rules to accept first.
 */
function withSignup(club: ShellClub | null): ShellClub | null {
  const raw = typeof window === 'undefined' ? null : new URLSearchParams(window.location.search).get('signup');
  if (raw !== 'on' && raw !== 'rules') return club;
  const rules = raw === 'rules' ? { ru: 'Не есть за ПК\nБеречь технику', uz: '', en: '' } : club?.rules;
  return { ...(club ?? {}), selfSignup: true, rules: rules ?? null };
}

/** `?club=demo` in the URL starts with the owner's branding from {@link DEMO_CLUB}. */
function demoClubRequested(): boolean {
  return typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('club') === 'demo';
}

export const simulate = {
  /** Replaces the club block as if the Agent had written a new one from the server (`null` clears it). */
  club(club: ShellClub | null = DEMO_CLUB): void {
    mockState.settings = { ...mockState.settings, club: club ? clone(club) : null };
  },
  /** The owner's «Регистрация на ПК» switch (D-92) as the next `settings_get` returns it. */
  selfSignup(on = true): void {
    mockState.settings = { ...mockState.settings, club: { ...(mockState.settings.club ?? {}), selfSignup: on } };
  },
  adminMessage(text = 'Please finish your match, the club closes in 20 minutes.', requiresAck = true): AdminMessage {
    const m: AdminMessage = { id: newId(), from: ADMIN_NAME, text, level: 'warning', requiresAck, at: nowIso() };
    emitMock('agent://admin.message', m);
    return m;
  },
  notification(n?: Partial<Notification>): Notification {
    const base = NOTIFICATIONS[0] ?? { id: newId(), title: 'Info', body: '', level: 'info' as const };
    const out: Notification = { ...base, ...n, id: newId() };
    emitMock('agent://notification.push', out);
    return out;
  },
  remoteControl(state: RemoteControlEvent['state'] = 'started'): void {
    emitMock('agent://admin.remoteControl', { state, adminName: ADMIN_NAME, at: nowIso(), showIndicator: true });
  },
  updateReady(): void {
    mockState.updateReady = true;
    const r: UpdateReady = {
      component: 'shell',
      version: UPDATE_MANIFEST.version,
      restartRequired: true,
      mandatory: false,
      applyAt: null,
    };
    emitMock('agent://update.ready', r);
  },
  connectivity(state: 'online' | 'offline'): void {
    mockState.serverOffline = state === 'offline';
    emitMock('agent://sys.connectivity', {
      state,
      since: nowIso(),
      queuedEvents: state === 'offline' ? 3 : 0,
      serverLatencyMs: state === 'online' ? 24 : null,
    });
  },
  agentLink(state: 'connected' | 'disconnected' | 'connecting', attempts = 0): void {
    emitMock('kiosk://connectivity', { agent: state, attempts, since: nowIso() });
  },
  idle(idle: boolean, idleSec = idle ? 300 : 0): void {
    mockState.kiosk.idle = idle;
    mockState.kiosk.idleSec = idleSec;
    emitMock('kiosk://idle', { idle, idleSec, stage: idle ? 'idle' : 'active' });
  },
  gamepadButton(button: string, pressed = true): void {
    emitMock('kiosk://gamepad', { index: 0, button, value: pressed ? 1 : 0, pressed });
  },
  hotkey(name: string): void {
    emitMock('kiosk://hotkey', { name, combo: name === 'exit' ? 'Ctrl+Alt+Shift+F12' : name });
  },
  shellCommand(command: 'lock' | 'unlock' | 'showAds' | 'showMessage' | 'reboot'): void {
    const args =
      command === 'showAds'
        ? { items: SHELL_CONFIG.ads.playlist, skippable: true }
        : command === 'showMessage'
          ? { title: 'Staff', body: 'Free energy drink for tournament players tonight!', level: 'info', ttlSec: 10 }
          : command === 'reboot'
            ? { delaySec: 60, message: 'Scheduled maintenance' }
            : command === 'lock'
              ? { reason: 'admin', message: 'Locked by staff' }
              : null;
    // `shell.command{lock}` comes from the cash desk: only the desk unlocks it.
    if (command === 'lock' && mockState.session && mockState.session.state === 'active') {
      mockState.session.state = 'locked';
      mockState.session.pausedAt = nowIso();
      mockState.lockedByStaff = true;
      emitSession();
    } else if (command === 'lock' && mockState.session?.state === 'locked' && !mockState.lockedByStaff) {
      // A player's lock the desk takes over: still `locked`, announced with a `session.updated` (as the Agent does).
      mockState.lockedByStaff = true;
      emitSession();
    }
    if (command === 'unlock' && mockState.session && mockState.session.state === 'locked') {
      mockState.session.state = 'active';
      mockState.session.pausedAt = null;
      mockState.lockedByStaff = false;
      emitSession();
    }
    emitMock('agent://shell.command', { command, args, commandId: newId() });
  },
  /** The cash desk locks the PC (`lockedByStaff`): no PIN or password of the player's opens it. */
  staffLock(): void {
    simulate.shellCommand('lock');
  },
  staffUnlock(): void {
    simulate.shellCommand('unlock');
  },
  /** The cash desk pauses / resumes the session (a player cannot: `403 staffOnly`). */
  deskPause(paused = true): void {
    const s = mockState.session;
    if (s && (s.state === 'active' || s.state === 'paused')) {
      s.state = paused ? 'paused' : 'active';
      s.pausedAt = paused ? nowIso() : null;
      emitSession();
    }
  },
  /**
   * The cash desk seats a walk-in guest on this PC (the desk's «Гость»): the session is open and nobody is signed in yet —
   * the lock screen signs the guest in at once (D-98); with `code` (a seat from before D-98) it asks for that code.
   */
  deskGuest(name = 'Гость 3', code: string | null = null): void {
    if (mockState.user || mockState.session) {
      return;
    }
    const guest = makeGuest(name);
    mockState.deskGuest = { user: guest, code };
    mockState.guestCodeFailures = [];
    const tariff = TARIFFS[0];
    mockState.session = {
      id: newId(),
      userId: guest.id,
      pcId: PC_ID,
      state: 'active',
      startedAt: nowIso(),
      endsAt: isoIn(60 * 60),
      pausedAt: null,
      tariffId: tariff?.id ?? newId(),
      secondsLeft: 60 * 60,
      secondsUsed: 0,
      cost: tariff ? tariffPriceFor(tariff, 60) : money(0),
      isPrepaid: true,
      warningsSent: [],
      ...(code !== null ? { guestCode: true } : {}),
    };
    // As the Agent: the server's session reaches the Shell before anyone signs in on it.
    emitMock('agent://session.updated', clone(mockState.session));
  },
  /** The cash desk seats someone on this PC: a guest who signed in without a session starts playing. */
  deskStart(minutes = 60): void {
    const user = mockState.user;
    if (!user || mockState.session) {
      return;
    }
    const tariff = TARIFFS[0];
    mockState.session = {
      id: newId(),
      userId: user.id,
      pcId: PC_ID,
      state: 'active',
      startedAt: nowIso(),
      endsAt: isoIn(minutes * 60),
      pausedAt: null,
      tariffId: tariff?.id ?? newId(),
      secondsLeft: minutes * 60,
      secondsUsed: 0,
      cost: tariff ? tariffPriceFor(tariff, minutes) : money(0),
      isPrepaid: true,
      warningsSent: [],
    };
    emitSession();
  },
  /**
   * The owner's screensaver of the free PCs (D-87) as the next `settings_get` returns it; the shell re-reads the
   * settings while it waits on the lock screen (or call `useSettingsStore.load()`).
   */
  screensaver(
    value: {
      enabled: boolean;
      afterSec: number;
      items?: { url: string; type: 'image' | 'video'; durationSec: number }[];
    } | null,
  ): void {
    const club = { ...(mockState.settings.club ?? {}) };
    if (value) club.screensaver = { enabled: value.enabled, afterSec: value.afterSec, items: value.items ?? [] };
    else delete club.screensaver;
    mockState.settings = { ...mockState.settings, club };
  },
  /**
   * The prepaid time left jumps to `seconds` (tests of the low-time warnings, D-109): marks above it re-arm, marks it is
   * already past count as sent, and the next ticks warn as the Agent would.
   */
  timeLeft(seconds: number): void {
    const s = mockState.session;
    if (!s || s.secondsLeft < 0) {
      return;
    }
    s.secondsLeft = seconds;
    s.endsAt = isoIn(seconds);
    s.warningsSent = startWarnings(warningMarks(warningMinutes), seconds + 1, rearmWarnings(s.warningsSent, seconds));
    emitSession();
  },
  /** The club's own low-time marks (`limits.warningMinutes`), as the next config would bring them; null — 10, 7, 5. */
  warningMinutes(marks: number[] | null): void {
    warningMinutes = marks;
  },
  /** The cash desk's postpaid: the session runs open-ended, paid at the desk when it ends. */
  postpaidSession(): void {
    if (mockState.session) {
      mockState.session.isPrepaid = false;
      mockState.session.secondsLeft = -1;
      mockState.session.endsAt = null;
      mockState.session.payAtDesk = true;
      emitSession();
    }
  },
  /** The member's own pay as you go from the balance (the owner's auto-start): open-ended, but the player may leave. */
  payAsYouGoSession(): void {
    if (mockState.session) {
      mockState.session.isPrepaid = false;
      mockState.session.secondsLeft = -1;
      mockState.session.endsAt = null;
      mockState.session.payAtDesk = null;
      emitSession();
    }
  },
  /** The session runs on a package tariff (Night 5h): "+30 min" would charge a whole package. */
  packageSession(): void {
    const pkg = TARIFFS.find((t) => t.isPackage);
    if (mockState.session && pkg) {
      mockState.session.tariffId = pkg.id;
      mockState.session.isPrepaid = true;
      emitSession();
    }
  },
  /** The member's session is open on another PC: the next sign-in is refused with `activeSessionElsewhere`. */
  sessionElsewhere(pcName = 'PC-07'): void {
    mockState.elsewhere = { pcId: newId(), pcName };
  },
  /** The next call of `command` fails with `code` (and `details`; `applied: true` — after doing its work), once. */
  failNext(command: string, code: ErrorCode, details?: Record<string, unknown>, message = `${command} failed`): void {
    (mockState.failNext[command] ??= []).push({ code, message, details });
  },
  /**
   * The player is signed out by the Agent. With `tokenExpired` and an open session the Agent locks the session and
   * keeps it: the same player signing in again continues it.
   */
  authExpired(reason: AuthExpiredReason = 'admin'): void {
    const s = mockState.session;
    if (reason === 'tokenExpired' && s && s.state !== 'ended') {
      s.state = 'locked';
      s.pausedAt = nowIso();
      mockState.lockedByExpiry = true;
    } else {
      mockState.session = null;
    }
    clearUser();
    persistAuth(null);
    emitMock('agent://auth.expired', { reason });
  },
  /** The session has run `seconds` (pay as you go: what it costs so far follows on the next tick). */
  playedSeconds(seconds: number): void {
    if (mockState.session) {
      mockState.session.secondsUsed = seconds;
      emitSession();
    }
  },
  sessionSeconds(seconds: number): void {
    if (mockState.session) {
      mockState.session.secondsLeft = seconds;
      mockState.session.endsAt = isoIn(seconds);
      emitSession();
    }
  },
  policyChanged(): void {
    mockState.policy.version += 1;
    mockState.policy.updatedAt = nowIso();
    emitMock('agent://policy.changed', {
      version: mockState.policy.version,
      updatedAt: mockState.policy.updatedAt,
      changed: ['kiosk'],
      policy: clone(mockState.policy),
    });
  },
  /** A cashier's top-up at the counter (`adminTopUp`): the ledger row and the `wallet.updated` push. `sum` in UZS. */
  counterTopUp(sum = 50_000): void {
    if (mockState.user) {
      pushTransaction('topUp', money(sum * 100), 'Пополнение на кассе наличными', null);
    }
  },
};

// ---------------------------------------------------------------------------------------------------------------------
// Command handlers — wrapper adds latency + lazy start
// ---------------------------------------------------------------------------------------------------------------------

function cmd(name: string, fn: MockHandler, opts: { fast?: boolean } = {}): void {
  registry[name] = async (args) => {
    ensureStarted();
    if (!opts.fast) {
      await latency();
    }
    const failure = mockState.failNext[name]?.shift();
    if (failure) {
      if (failure.details?.['applied'] === true) {
        await fn(args ?? {}); // the answer is lost, not the work
      }
      mockError(failure.code, failure.message, failure.details);
    }
    return fn(args ?? {});
  };
}

// ----- auth -----------------------------------------------------------------------------------------------------------

cmd('auth_login', (args): AuthLoginResponse => {
  const req = obj<AuthLoginRequest>(args, 'req');
  if (!req) {
    mockError('validation', 'req is required', { field: 'req', reason: 'required' });
  }
  let user: User;
  switch (req.kind) {
    case 'password': {
      const username = (req.username ?? '').trim().toLowerCase();
      const password = req.password ?? '';
      if (username.length === 0) {
        mockError('validation', 'username is required', { field: 'username', reason: 'required' });
      }
      if (password.length === 0) {
        mockError('validation', 'password is required', { field: 'password', reason: 'required' });
      }
      if (username === 'banned') {
        mockError('forbidden', 'Account is banned', { reason: 'banned' });
      }
      const registered = registeredAccounts.get(phoneDigits(username) ?? username);
      if (registered) {
        if (registered.password !== password) {
          mockError('unauthorized', 'Invalid credentials', { reason: 'invalidCredentials' });
        }
        user = registered.user;
        break;
      }
      if (MOCK_CREDENTIALS[username] !== password) {
        mockError('unauthorized', 'Invalid credentials', { reason: 'invalidCredentials' });
      }
      user = username === 'vip' ? VIP_USER : username === 'player' ? PLAYER_USER : USER;
      break;
    }
    case 'guest':
      // The desk's guest on this PC is taken over with the seat's code only (D-25, D-96); a member's session here
      // refuses a guest (D-26).
      if (mockState.deskGuest && mockState.deskGuest.code === null) {
        // The desk's seat without a code (D-98): the guest is signed in at once.
        user = mockState.deskGuest.user;
        mockState.deskGuest = null;
      } else if (mockState.deskGuest) {
        const code = (req.code ?? '').trim();
        if (code.length === 0) {
          mockError('validation', 'code is required', { field: 'code', reason: 'required' });
        }
        const now = Date.now();
        mockState.guestCodeFailures = mockState.guestCodeFailures.filter((t) => now - t < 15 * 60_000);
        if (mockState.guestCodeFailures.length >= 5) {
          mockError('unauthorized', 'Wrong credentials', { reason: 'badCredentials', attemptsLeft: 0 });
        }
        if (code !== mockState.deskGuest.code) {
          mockState.guestCodeFailures.push(now);
          mockError('unauthorized', 'Wrong credentials', {
            reason: 'badCredentials',
            attemptsLeft: Math.max(0, 5 - mockState.guestCodeFailures.length),
          });
        }
        mockState.guestCodeFailures = [];
        user = mockState.deskGuest.user;
        mockState.deskGuest = null;
      } else if (mockState.session && !mockState.user) {
        mockError('forbidden', 'This PC holds another player session', { reason: 'pcOccupied' });
      } else {
        user = makeGuest(req.username ?? null);
      }
      break;
    case 'qr': {
      const qr = mockState.qr;
      if (!qr || qr.token !== req.qrToken) {
        mockError('unauthorized', 'Unknown QR token', { reason: 'invalidToken' });
      }
      if (Date.now() > qr.expiresAt) {
        mockError('unauthorized', 'QR token expired', { reason: 'expired' });
      }
      if (qr.confirmedAt === null) {
        mockError('unauthorized', 'QR login not confirmed yet', { reason: 'pending' });
      }
      // Consumed below, once every check passed (a refused sign-in can be repeated with `endElsewhere`).
      user = USER;
      break;
    }
    case 'card': {
      const cardId = (req.cardId ?? '').trim().toLowerCase();
      if (cardId.length === 0) {
        mockError('validation', 'cardId is required', { field: 'cardId', reason: 'required' });
      }
      // As the server (D-75): an unknown card is a wrong credential, counted on this PC, and the error never repeats the
      // number; 5 in 15 minutes refuse even a bound card until the oldest one is out of the window.
      const now = Date.now();
      mockState.cardFailures = mockState.cardFailures.filter((t) => now - t < 15 * 60_000);
      if (mockState.cardFailures.length >= 5) {
        mockError('unauthorized', 'Wrong credentials', { reason: 'badCredentials', attemptsLeft: 0 });
      }
      const holder = MOCK_CARDS[cardId];
      if (holder === undefined) {
        mockState.cardFailures.push(now);
        mockError('unauthorized', 'Wrong credentials', {
          reason: 'badCredentials',
          attemptsLeft: 5 - mockState.cardFailures.length,
        });
      }
      user = holder === 'vip' ? VIP_USER : USER;
      break;
    }
    case 'token':
      if (!req.token) {
        mockError('validation', 'token is required', { field: 'token', reason: 'required' });
      }
      user = USER;
      break;
    default:
      mockError('validation', 'Unknown auth kind', { field: 'kind', reason: 'format' });
  }
  mockState.loginLog.push({ kind: req.kind, endElsewhere: req.endElsewhere === true });
  // One PC at a time (as the server): the member's session open elsewhere is ended only on their say-so.
  if (user.role !== 'guest' && mockState.elsewhere) {
    if (!req.endElsewhere) {
      mockError('conflict', 'The session is open on another PC', {
        reason: 'activeSessionElsewhere',
        pcId: mockState.elsewhere.pcId,
        pcName: mockState.elsewhere.pcName,
      });
    }
    mockState.elsewhere = null;
  }
  const kept = mockState.session;
  if (kept && kept.userId !== user.id && mockState.lockedByExpiry) {
    // The previous player's session waits for them (their token ran out): nobody else signs in on it.
    mockError('forbidden', 'This PC holds another player session', { reason: 'pcOccupied' });
  }
  if (req.kind === 'qr') {
    mockState.qr = null;
  }
  setUser(user);
  if (kept && kept.userId === user.id && mockState.lockedByExpiry) {
    // Signed in again after the token ran out: the session carries on.
    mockState.lockedByExpiry = false;
    kept.state = 'active';
    kept.pausedAt = null;
    kept.endsAt = kept.secondsLeft > 0 ? isoIn(kept.secondsLeft) : kept.endsAt;
  }
  const session = mockState.session && mockState.session.userId === user.id ? clone(mockState.session) : null;
  if (!session) {
    mockState.session = null;
  }
  return {
    user: clone(mockState.user as User),
    session,
    expiresAt: mockState.expiresAt ?? isoIn(3600),
    mode: 'online',
  };
});

/**
 * Accounts players made on the lock screen in mock mode (D-92): login → user and password, so the new player can sign
 * out and in again. Gone with a reload, as the rest of the mock.
 */
const registeredAccounts = new Map<string, { user: User; password: string }>();
/** Accounts made by this PC (the server allows 5 an hour). */
let accountsMade = 0;

/** Digits of a login that reads as a phone (as the server: 7–15 digits with spaces and `+ - ( )`), else null. */
function phoneDigits(text: string): string | null {
  if (!/^[\d\s+\-()]+$/.test(text)) return null;
  const digits = text.replace(/\D/g, '');
  return digits.length >= 7 && digits.length <= 15 ? digits : null;
}

cmd('auth_register', (args): AuthLoginResponse => {
  const req = obj<AuthRegisterRequest>(args, 'req');
  if (!req) {
    mockError('validation', 'req is required', { field: 'req', reason: 'required' });
  }
  const club = mockState.settings.club;
  if (club?.selfSignup !== true) {
    mockError('forbidden', 'This club registers new players at the desk', { reason: 'selfSignupDisabled' });
  }
  const displayName = (req.displayName ?? '').trim();
  if (!displayName) {
    mockError('validation', 'displayName is required', { field: 'displayName', reason: 'required' });
  }
  const typed = (req.username ?? '').trim();
  const username = phoneDigits(typed) ?? typed.toLowerCase();
  if (!username) {
    mockError('validation', 'username is required', { field: 'username', reason: 'required' });
  }
  if (username.length < 3) {
    mockError('validation', 'username too short', { field: 'username', reason: 'min' });
  }
  if (username in MOCK_CREDENTIALS || registeredAccounts.has(username)) {
    mockError('validation', 'username taken', { field: 'username', reason: 'taken' });
  }
  const password = req.password ?? '';
  if (password.length < 4) {
    mockError('validation', 'password too short', { field: 'password', reason: password ? 'min' : 'required' });
  }
  // D-104: the player's gender is required, male or female.
  if (req.gender !== 'male' && req.gender !== 'female') {
    mockError('validation', 'gender is required', { field: 'gender', reason: req.gender ? 'enum' : 'required' });
  }
  // D-107: and the date of birth.
  const birthDate = (req.birthDate ?? '').trim();
  if (!birthDate) {
    mockError('validation', 'birthDate is required', { field: 'birthDate', reason: 'required' });
  }
  if (!/^\d{4}-\d{2}-\d{2}$/.test(birthDate)) {
    mockError('validation', 'birthDate format', { field: 'birthDate', reason: 'format' });
  }
  if (birthDate > isoDay(new Date())) {
    mockError('validation', 'birthDate in the future', { field: 'birthDate', reason: 'future' });
  }
  const hasRules = [club.rules?.ru, club.rules?.uz, club.rules?.en].some((r) => (r ?? '').trim().length > 0);
  if (hasRules && req.acceptRules !== true) {
    mockError('validation', 'the club rules are not accepted', { field: 'acceptRules', reason: 'required' });
  }
  if (accountsMade >= 5) {
    mockError('rateLimited', 'Too many accounts were created on this PC', {
      reason: 'signupLimit',
      retryAfterSec: 3600,
    });
  }
  accountsMade += 1;
  const user: User = {
    ...USER,
    id: newId(),
    username,
    displayName,
    role: 'member',
    balance: money(0),
    loyaltyLevel: 0,
    loyaltyPoints: 0,
    createdAt: nowIso(),
    lastSeenAt: nowIso(),
    flags: [],
    bonus: money(0),
    birthDate,
  };
  registeredAccounts.set(username, { user, password });
  setUser(user);
  // A new account starts with nothing, bonus included.
  mockState.balance = { ...mockState.balance, bonus: money(0) };
  mockState.session = null;
  // The account as signed in (`?birth=` may have replaced its date of birth).
  return {
    user: clone(mockState.user ?? user),
    session: null,
    expiresAt: mockState.expiresAt ?? isoIn(3600),
    mode: 'online',
  };
});

/** As the Agent: a player's own postpaid session is paid and ended at the cash desk (`forbidden {reason: payAtDesk}`). */
function refusePostpaidEnd(): void {
  const s = mockState.session;
  if (s && !s.isPrepaid && s.payAtDesk === true && mockState.user && s.userId === mockState.user.id) {
    mockError('forbidden', 'A postpaid session is ended at the cash desk, where it is paid', { reason: 'payAtDesk' });
  }
}

cmd('auth_logout', (args): AuthLogoutResponse => {
  const reason = (str(args, 'reason') as SessionEndReason | undefined) ?? 'user';
  refusePostpaidEnd();
  let ended: Session | null = null;
  if (mockState.session) {
    ended = endSession(reason).session;
  }
  clearUser();
  mockState.expiresAt = null;
  mockState.balance = balanceFor(null);
  persistAuth(null);
  return { ok: true, sessionEnded: ended !== null, session: ended };
});

/** Accounts with an unlock PIN: the demo members; `player` has none, and a guest never does. */
const hasPin = (user: User | null): boolean => user !== null && user.role !== 'guest' && user.username !== 'player';

cmd(
  'auth_status',
  (): AuthStatusResponse => ({
    authenticated: mockState.user !== null,
    mode: 'online',
    user: mockState.user ? clone(mockState.user) : null,
    session: mockState.user && mockState.session ? clone(mockState.session) : null,
    expiresAt: mockState.expiresAt,
    lockedByStaff: mockState.lockedByStaff && mockState.session?.state === 'locked',
    pinSet: hasPin(mockState.user),
  }),
);

/**
 * Seconds until the mock "phone" confirms a QR handshake. Off by default so the lock screen does not sign itself
 * in while someone looks at it (QR is the first method now); `?mock=qr` replays the happy path in a demo.
 */
const QR_AUTOCONFIRM_SEC = 7;

function qrAutoConfirms(): boolean {
  try {
    return new URLSearchParams(window.location.search).get('mock') === 'qr';
  } catch {
    return false;
  }
}

cmd('auth_qr_start', (): QrLoginStart => {
  const token = `qr-${newId().slice(0, 8)}`;
  const expiresAt = Date.now() + 120_000;
  mockState.qr = { token, expiresAt, confirmedAt: null };
  if (qrAutoConfirms()) {
    later(QR_AUTOCONFIRM_SEC * 1000, () => {
      if (mockState.qr?.token === token) {
        mockState.qr.confirmedAt = Date.now();
      }
    });
  }
  return {
    ...QR_START,
    qrToken: token,
    qrUrl: `https://club.example.uz/q/${token}`,
    expiresAt: new Date(expiresAt).toISOString(),
  };
});

// ----- session --------------------------------------------------------------------------------------------------------

// A session kept for a player whose token ran out is not anybody's to see until they sign in again.
const visibleSession = (): Session | null => (mockState.user ? mockState.session : null);

cmd('session_get', (): Session | null => {
  const s = visibleSession();
  return s ? clone(s) : null;
});

cmd('session_quote', (args): SessionQuote => {
  const user = requireUser();
  const req = obj<SessionQuoteIpcRequest>(args, 'req');
  if (!req?.tariffId) {
    mockError('validation', 'tariffId is required', { field: 'tariffId', reason: 'required' });
  }
  if (mockState.serverOffline) {
    mockError('conflict', 'The club server is unreachable', { reason: 'offlineUnavailable' });
  }
  // As the server's quote: the purchase rules (D-107/D-108), not the minutes left before the curfew.
  checkCurfew(user, null);
  return quoteFor(tariffById(req.tariffId), req.minutes ?? null, user);
});

cmd('session_start', (args): Session => {
  const user = requireUser();
  const req = obj<SessionStartRequest>(args, 'req');
  if (!req) {
    mockError('validation', 'req is required', { field: 'req', reason: 'required' });
  }
  if (mockState.session && mockState.session.state !== 'ended') {
    mockError('sessionAlreadyActive', 'A session is already active');
  }
  const tariff = tariffById(req.tariffId);
  let minutes = req.minutes ?? null;
  if (tariff.isPackage) {
    minutes = tariff.packageMinutes ?? 0;
  }
  checkCurfew(user, req.prepaid ? minutes : null);
  if (req.prepaid) {
    if (minutes === null || minutes <= 0) {
      mockError('validation', 'minutes is required for prepaid sessions', { field: 'minutes', reason: 'required' });
    }
    if (minutes < tariff.minMinutes) {
      mockError('validation', `Minimum ${tariff.minMinutes} minutes`, { field: 'minutes', reason: 'min' });
    }
    if (tariff.maxMinutes != null && minutes > tariff.maxMinutes) {
      mockError('validation', `Maximum ${tariff.maxMinutes} minutes`, { field: 'minutes', reason: 'max' });
    }
  }
  // The server's price (the player's discount), as the quote said.
  const price = req.prepaid && minutes ? quoteFor(tariff, minutes, user).total : money(0);
  if (req.prepaid) {
    assertFunds(price, true);
  } else {
    // Pay as you go at the kiosk: a member's, from the balance, and only online; a guest's time is the desk's.
    if (user.role === 'guest') {
      mockError('policyDenied', 'Guests pay at the desk', { rule: 'postpaidNotAllowed' });
    }
    if (mockState.serverOffline) {
      mockError('conflict', 'The club server is unreachable', { reason: 'offlineUnavailable' });
    }
    // The bonus account pays play time too (D-106).
    if (user.balance.amount + Math.max(0, mockState.balance.bonus.amount) <= 0) {
      mockError('insufficientFunds', 'Insufficient funds', { required: money(100), available: { ...user.balance } });
    }
  }
  const id = newId();
  if (req.prepaid && price.amount > 0) {
    pushTransaction('charge', money(-price.amount), `Сеанс ${minutes} мин · ${tariff.name}`, id);
  }
  const seconds = req.prepaid && minutes ? minutes * 60 : -1;
  mockState.session = {
    id,
    userId: user.id,
    pcId: PC_ID,
    state: 'active',
    startedAt: nowIso(),
    endsAt: seconds > 0 ? isoIn(seconds) : null,
    pausedAt: null,
    tariffId: tariff.id,
    secondsLeft: seconds,
    secondsUsed: 0,
    cost: price,
    isPrepaid: req.prepaid,
    warningsSent: [],
  };
  emitSession();
  return clone(mockState.session);
});

// Pausing is the cash desk's (`simulate.deskPause`): the Agent refuses a player's pause and resume.
cmd('session_pause', (): Session => {
  requireSession();
  mockError('forbidden', 'Only staff can pause a session', { reason: 'staffOnly' });
});

cmd('session_resume', (): Session => {
  requireSession();
  mockError('forbidden', 'Only staff can resume a session', { reason: 'staffOnly' });
});

cmd('session_end', (args): SessionEndResult => {
  const reason = (str(args, 'reason') as SessionEndReason | undefined) ?? 'user';
  if (!mockState.session) {
    mockError('sessionNotActive', 'No active session');
  }
  refusePostpaidEnd();
  return endSession(reason);
});

cmd('session_extend', (args): Session => {
  const s = requireSession();
  const minutes = num(args, 'minutes');
  if (minutes === undefined || minutes <= 0 || !Number.isInteger(minutes)) {
    mockError('validation', 'minutes must be a positive integer', { field: 'minutes', reason: 'min' });
  }
  const key = str(args, 'idempotencyKey');
  if (key && mockState.idempotency.has(key)) {
    return clone(s);
  }
  const tariff = tariffById(str(args, 'tariffId') ?? s.tariffId);
  if (mockState.user)
    checkCurfew(
      mockState.user,
      tariff.isPackage ? (tariff.packageMinutes ?? minutes) : minutes,
      Math.max(0, s.secondsLeft),
    );
  // As the server: the quote's price — and on a package tariff, the whole package (why the shell hides "+30" there).
  const price = quoteFor(tariff, minutes, mockState.user).total;
  if (s.isPrepaid) {
    assertFunds(price, true);
    pushTransaction('charge', money(-price.amount), `Продление +${minutes} мин · ${tariff.name}`, s.id);
    s.cost = money(s.cost.amount + price.amount);
    s.secondsLeft += minutes * 60;
    s.endsAt = isoIn(s.secondsLeft);
    s.warningsSent = rearmWarnings(s.warningsSent, s.secondsLeft);
  }
  if (key) {
    mockState.idempotency.set(key, true);
  }
  emitSession();
  return clone(s);
});

cmd('session_lock', (): Session => {
  const s = requireSession();
  if (mockState.user?.role === 'guest') {
    mockError('forbidden', 'A guest session cannot be locked', { reason: 'guestLock' });
  }
  s.state = 'locked';
  s.pausedAt = nowIso();
  mockState.kiosk.locked = true;
  emitSession();
  return clone(s);
});

cmd('session_unlock', (args): Session => {
  const s = mockState.session;
  if (!s || s.state !== 'locked') {
    mockError('conflict', 'Session is not locked', { reason: s?.state ?? 'idle' });
  }
  if (mockState.lockedByStaff) {
    mockError('forbidden', 'Locked by staff', { reason: 'staffLock' });
  }
  const password = str(args, 'password');
  const pin = str(args, 'pin');
  const user = requireUser();
  if (pin !== undefined && !hasPin(user)) {
    mockError('unauthorized', 'No PIN is set', { reason: 'noPin' });
  }
  const passwordOk = password !== undefined && MOCK_CREDENTIALS[user.username] === password;
  const pinOk = pin !== undefined && pin === MOCK_USER_PIN;
  if (!passwordOk && !pinOk) {
    if (password === undefined && pin === undefined) {
      mockError('validation', 'password or pin is required', { field: 'pin', reason: 'required' });
    }
    // As the Agent (and the server's PIN check): one reason for a wrong PIN and a wrong password.
    mockError('unauthorized', 'Wrong secret', { reason: 'badSecret' });
  }
  s.state = 'active';
  s.pausedAt = null;
  mockState.kiosk.locked = false;
  emitSession();
  return clone(s);
});

cmd(
  'session_time_left',
  (): SessionTimeLeftResponse => {
    const s = visibleSession();
    return {
      state: s?.state ?? 'idle',
      secondsLeft: s ? s.secondsLeft : 0,
      secondsUsed: s ? s.secondsUsed : 0,
      serverTime: nowIso(),
      sessionId: s?.id ?? null,
      endsAt: s?.endsAt ?? null,
    };
  },
  { fast: true },
);

// ----- games / apps ---------------------------------------------------------------------------------------------------

cmd('games_list', (args): GamesListResponse => {
  const q = obj<GamesListRequest>(args, 'q') ?? {};
  let items = mockState.games.slice();
  if (q.category) {
    items = items.filter((g) => g.category.includes(q.category as string));
  }
  if (q.search && q.search.trim().length > 0) {
    const s = q.search.trim().toLowerCase();
    items = items.filter((g) => g.title.toLowerCase().includes(s) || g.tags.some((t) => t.toLowerCase().includes(s)));
  }
  if (q.installedOnly) {
    items = items.filter((g) => g.installed);
  }
  if (q.launcher) {
    items = items.filter((g) => g.launcher === q.launcher);
  }
  const sort = q.sort ?? 'popularity';
  items.sort((a, b) => {
    if (sort === 'title') {
      return a.title.localeCompare(b.title);
    }
    if (sort === 'lastPlayed') {
      return Date.parse(b.lastPlayedAt ?? '1970-01-01') - Date.parse(a.lastPlayedAt ?? '1970-01-01');
    }
    return b.popularity - a.popularity;
  });
  const page = Math.max(1, q.page ?? 1);
  const pageSize = Math.min(500, Math.max(1, q.pageSize ?? 100));
  const total = items.length;
  return {
    items: clone(items.slice((page - 1) * pageSize, page * pageSize)),
    total,
    page,
    pageSize,
    catalogVersion: 'v42',
  };
});

function gameById(id: string): Game {
  const g = mockState.games.find((x) => x.id === id);
  if (!g) {
    mockError('notFound', 'Game not found', { name: id });
  }
  return g;
}

cmd('games_get', (args): Game => clone(gameById(str(args, 'gameId') ?? '')));

cmd('games_launch', async (args): Promise<LaunchResult> => {
  const req = obj<GamesLaunchRequest>(args, 'req');
  if (!req) {
    mockError('validation', 'req is required', { field: 'req', reason: 'required' });
  }
  const s = requireSession();
  if (s.state !== 'active') {
    mockError('sessionNotActive', 'Session is paused');
  }
  const game = gameById(req.gameId);
  if (!game.installed) {
    mockError('gameNotInstalled', `${game.title} is not installed`, { name: game.id });
  }
  if (mockState.running.some((r) => r.gameId === game.id)) {
    mockError('policyDenied', 'Game already running', { rule: 'alreadyRunning' });
  }
  const user = requireUser();
  if (game.ageRating >= 18 && user.role === 'guest') {
    mockError('policyDenied', 'Age rating', { rule: 'ageRating' });
  }
  const pid = 4000 + Math.floor(Math.random() * 5000);
  const startedAt = nowIso();
  const leaseId = game.requiresAccount ? newId() : null;
  const running: RunningGame = {
    gameId: game.id,
    title: game.title,
    pid,
    startedAt,
    accountLeaseId: leaseId,
    state: 'launching',
  };
  mockState.running.push(running);
  mockState.kiosk.gameMode = true;
  const change = (state: GameStateChanged['state'], extra: Partial<GameStateChanged> = {}): void =>
    emitMock('agent://game.stateChanged', { gameId: game.id, title: game.title, pid, state, at: nowIso(), ...extra });
  change('launching');
  await delay(900);
  later(1500, () => {
    const r = mockState.running.find((x) => x.pid === pid);
    if (r) {
      r.state = 'running';
      game.lastPlayedAt = nowIso();
      change('running');
    }
  });
  return { ok: true, pid, startedAt, accountLeaseId: leaseId, error: null };
});

cmd('games_kill', (args): GamesKillResponse => {
  const gameId = str(args, 'gameId');
  const pid = num(args, 'pid');
  const victims = mockState.running.filter(
    (r) => (gameId ? r.gameId === gameId : true) && (pid !== undefined ? r.pid === pid : true),
  );
  if ((gameId || pid !== undefined) && victims.length === 0) {
    mockError('notFound', 'No such running game', { name: gameId ?? String(pid) });
  }
  mockState.running = mockState.running.filter((r) => !victims.includes(r));
  mockState.kiosk.gameMode = mockState.running.length > 0;
  for (const v of victims) {
    emitMock('agent://game.stateChanged', {
      gameId: v.gameId,
      title: v.title,
      pid: v.pid,
      state: 'killed',
      at: nowIso(),
      exitCode: 137,
    });
    // D-114: the Agent saves a member's settings of a game that carries them once it has closed.
    const game = mockState.games.find((g) => g.id === v.gameId);
    if (game?.settingsPaths?.length && mockState.user && mockState.user.role !== 'guest') {
      setTimeout(() => {
        emitMock('agent://sync.status', {
          kind: 'gameSettings',
          state: 'saved',
          at: nowIso(),
          gameId: v.gameId,
          title: v.title,
        });
      }, 50);
    }
  }
  return { killed: victims.length, pids: victims.map((v) => v.pid) };
});

cmd('games_running', (): RunningGame[] => clone(mockState.running));

cmd('games_install_status', (args): GameInstallStatus => {
  const g = gameById(str(args, 'gameId') ?? '');
  return {
    gameId: g.id,
    installed: g.installed,
    installPath: g.installPath ?? null,
    sizeGb: g.installed ? g.sizeGb : 0,
    version: g.installed ? (g.version ?? null) : null,
    verifiedAt: g.installed ? new Date(Date.now() - 6 * 3600_000).toISOString() : null,
    launcherReady: g.installed && g.launcher !== 'ubisoft',
  };
});

cmd('apps_list', (): App[] => clone(APPS));

cmd('apps_launch', (args): AppsLaunchResponse => {
  requireSession();
  const app = APPS.find((a) => a.id === str(args, 'appId'));
  if (!app) {
    mockError('notFound', 'App not found', { name: str(args, 'appId') ?? '' });
  }
  if (!app.allowed) {
    mockError('policyDenied', `${app.title} is blocked`, { rule: 'processAllowlist' });
  }
  // A second tap: the Agent answers `alreadyRunning` and the Shell brings the running window forward.
  const running = mockState.apps.find((a) => a.appId === app.id);
  if (running) {
    console.info(`[mock] apps_launch(${app.title}): already running — its window would come to the front`);
    return { ok: true, pid: running.pid, startedAt: running.startedAt, alreadyRunning: true, pids: [...running.pids] };
  }
  const pid = 8100 + mockState.apps.length * 10 + Math.floor(Math.random() * 9);
  const startedAt = nowIso();
  mockState.apps.push({ appId: app.id, title: app.title, pid, pids: [pid], startedAt });
  return { ok: true, pid, startedAt, alreadyRunning: false, pids: [pid] };
});

cmd('apps_running', (): RunningApp[] => clone(mockState.apps), { fast: true });

cmd('apps_kill', (args): GamesKillResponse => {
  requireSession();
  const appId = str(args, 'appId');
  const victim = mockState.apps.find((a) => a.appId === appId);
  if (!victim) {
    mockError('notFound', 'App is not running', { name: appId ?? '' });
  }
  mockState.apps = mockState.apps.filter((a) => a !== victim);
  return { killed: victim.pids.length, pids: [...victim.pids] };
});

// ----- wallet ---------------------------------------------------------------------------------------------------------

cmd('wallet_balance', (): Balance => {
  requireUser();
  return clone(mockState.balance);
});

cmd('wallet_tariffs', (args): WalletTariffsResponse => {
  const zone = str(args, 'zone') ?? PC.zone;
  const items = TARIFFS.filter(
    (t) => t.zones.length === 0 || t.zones.some((z) => z.toLowerCase() === zone.toLowerCase()),
  );
  return { items: clone(items), zone, serverTime: nowIso() };
});

cmd('wallet_history', (args): WalletHistoryResponse => {
  requireUser();
  const q =
    obj<{
      page?: number | null;
      pageSize?: number | null;
      from?: string | null;
      to?: string | null;
      type?: Transaction['type'] | null;
    }>(args, 'q') ?? {};
  let items = mockState.transactions.slice();
  if (q.type) {
    items = items.filter((t) => t.type === q.type);
  }
  if (q.from) {
    const from = Date.parse(q.from);
    items = items.filter((t) => Date.parse(t.createdAt) >= from);
  }
  if (q.to) {
    const to = Date.parse(q.to);
    items = items.filter((t) => Date.parse(t.createdAt) < to);
  }
  // Newest first, as the server pages the ledger (the seed rows are not stored in that order).
  items.sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt));
  const page = Math.max(1, q.page ?? 1);
  const pageSize = Math.min(200, Math.max(1, q.pageSize ?? 20));
  return { items: clone(items.slice((page - 1) * pageSize, page * pageSize)), total: items.length, page, pageSize };
});

/** The club's promo codes in mock mode: `BONUS10` (+10 000 сум), `OLD` expired; one redeem per member and code. */
const MOCK_PROMOS: Record<string, { value: number; expired?: boolean }> = {
  BONUS10: { value: 1_000_000 },
  OLD: { value: 500_000, expired: true },
};
const redeemedPromos = new Set<string>();
let promoFailures = 0;

cmd('wallet_redeem_promo', (args): WalletRedeemPromoResponse => {
  const user = requireUser();
  if (user.role === 'guest') {
    mockError('forbidden', 'Guests have no account to credit a promo code to', { reason: 'guest' });
  }
  const code = (str(args, 'code') ?? '').trim().toUpperCase();
  if (!code) {
    mockError('validation', 'code is required', { field: 'code', reason: 'required' });
  }
  if (promoFailures >= 8) {
    mockError('rateLimited', 'Too many wrong promo codes', { reason: 'promoAttempts', retryAfterSec: 600 });
  }
  const promo = MOCK_PROMOS[code];
  if (!promo) {
    promoFailures += 1;
    mockError('notFound', 'promo not found', { what: 'promo' });
  }
  const key = `${user.id}:${code}`;
  if (promo.expired || redeemedPromos.has(key)) {
    promoFailures += 1;
    mockError('validation', 'Invalid code', { field: 'code', reason: promo.expired ? 'expired' : 'exhausted' });
  }
  redeemedPromos.add(key);
  pushTransaction('bonus', money(promo.value), `Промокод ${code}`, null);
  return { code, bonus: money(promo.value), balance: { ...user.balance } };
});

cmd('wallet_topup_intent', (args): TopupIntent => {
  const user = requireUser();
  // Like the Agent: no intent while the club's config turns online top-up off.
  if (!mockState.settings.features.topup) {
    mockError('policyDenied', 'Online top-up is off', { rule: 'features.topup' });
  }
  const amount = obj<Money>(args, 'amount');
  const provider = str(args, 'provider') as TopupProvider | undefined;
  if (!amount || typeof amount.amount !== 'number') {
    mockError('validation', 'amount is required', { field: 'amount', reason: 'required' });
  }
  if (amount.amount < 100_000) {
    mockError('validation', 'Minimum top-up is 1 000 UZS', { field: 'amount', reason: 'min' });
  }
  if (!provider || !['payme', 'click', 'uzum', 'cash'].includes(provider)) {
    mockError('validation', 'Unknown provider', { field: 'provider', reason: 'format' });
  }
  const id = newId();
  const intent: TopupIntent = {
    id,
    provider,
    amount: { ...amount },
    status: 'pending',
    qrUrl:
      provider === 'cash'
        ? null
        : `https://api.qrserver.com/v1/create-qr-code/?size=320x320&data=${encodeURIComponent(`https://pay.example.uz/${provider}/${id}`)}`,
    deepLink: provider === 'cash' ? null : `${provider}://pay/${id}`,
    paymentUrl: provider === 'cash' ? null : `https://pay.example.uz/${provider}/${id}`,
    expiresAt: isoIn(600),
    createdAt: nowIso(),
  };
  const settleIn = provider === 'cash' ? 12_000 : 6_000;
  later(settleIn, () => {
    if (mockState.user?.id !== user.id) {
      return;
    }
    pushTransaction(
      'topUp',
      { ...amount },
      provider === 'cash' ? 'Пополнение на кассе наличными' : `Пополнение через ${provider}`,
      id,
    );
    emitMock('agent://notification.push', {
      id: newId(),
      title: 'Top-up received',
      body: `+${Math.round(amount.amount / 100).toLocaleString('ru-RU')} UZS`,
      level: 'success',
      ttlSec: 8,
      action: null,
    });
  });
  if (provider === 'cash') {
    later(2500, () =>
      emitMock('agent://admin.message', {
        id: newId(),
        from: ADMIN_NAME,
        text: 'Coming to collect the cash top-up.',
        level: 'info',
        requiresAck: false,
        at: nowIso(),
      }),
    );
  }
  return intent;
});

// ----- shop -----------------------------------------------------------------------------------------------------------

cmd('shop_products', (args): Product[] => {
  const q = obj<{ category?: Product['category'] | null; search?: string | null }>(args, 'q') ?? {};
  let items = PRODUCTS.slice();
  if (q.category) {
    items = items.filter((p) => p.category === q.category);
  }
  if (q.search && q.search.trim().length > 0) {
    const s = q.search.trim().toLowerCase();
    items = items.filter((p) => p.title.toLowerCase().includes(s) || p.tags.some((t) => t.includes(s)));
  }
  return clone(items);
});

const ORDER_FLOW: { status: OrderStatus; afterMs: number }[] = [
  { status: 'accepted', afterMs: 4000 },
  { status: 'preparing', afterMs: 10_000 },
  { status: 'delivering', afterMs: 18_000 },
  { status: 'done', afterMs: 26_000 },
];

function scheduleOrder(orderId: string): void {
  for (const step of ORDER_FLOW) {
    later(step.afterMs, () => {
      const o = mockState.orders.find((x) => x.id === orderId);
      if (!o || o.status === 'cancelled') {
        return;
      }
      o.status = step.status;
      o.updatedAt = nowIso();
      emitMock('agent://shop.orderUpdated', clone(o));
    });
  }
}

cmd('shop_order', (args): Order => {
  const user = requireUser();
  requireSession();
  const req = obj<ShopOrderRequest>(args, 'req');
  if (!req) {
    mockError('validation', 'req is required', { field: 'req', reason: 'required' });
  }
  if (req.idempotencyKey && mockState.idempotency.has(req.idempotencyKey)) {
    return clone(mockState.idempotency.get(req.idempotencyKey) as Order);
  }
  if (!Array.isArray(req.items) || req.items.length === 0 || req.items.length > 20) {
    mockError('validation', '1–20 lines required', { field: 'items', reason: req.items?.length ? 'max' : 'required' });
  }
  if (user.flags.includes('noShop')) {
    mockError('forbidden', 'Shop disabled for this account', { reason: 'noShop' });
  }
  const lines = req.items.map((line, i) => {
    const p = PRODUCTS.find((x) => x.id === line.productId);
    if (!p) {
      mockError('notFound', 'Product not found', { name: line.productId });
    }
    if (!Number.isInteger(line.qty) || line.qty < 1 || line.qty > 99) {
      mockError('validation', 'qty must be 1–99', { field: `items[${i}].qty`, reason: 'max' });
    }
    if (!p.inStock || (p.stockQty != null && p.stockQty < line.qty)) {
      mockError('conflict', `${p.title} is out of stock`, { reason: 'outOfStock' });
    }
    return { productId: p.id, title: p.title, qty: line.qty, price: { ...p.price } };
  });
  const total = money(lines.reduce((sum, l) => sum + l.price.amount * l.qty, 0));
  assertFunds(total);
  const id = newId();
  pushTransaction(
    'purchase',
    money(-total.amount),
    `Заказ из магазина: ${lines.map((l) => (l.qty > 1 ? `${l.title} ×${l.qty}` : l.title)).join(', ')}`,
    id,
  );
  for (const l of lines) {
    const p = PRODUCTS.find((x) => x.id === l.productId);
    if (p && p.stockQty != null) {
      p.stockQty -= l.qty;
      p.inStock = p.stockQty > 0;
    }
  }
  const order: Order = {
    id,
    userId: user.id,
    pcId: PC_ID,
    items: lines,
    total,
    status: 'pending',
    createdAt: nowIso(),
    updatedAt: nowIso(),
    note: req.note ?? null,
  };
  mockState.orders.unshift(order);
  if (req.idempotencyKey) {
    mockState.idempotency.set(req.idempotencyKey, order);
  }
  scheduleOrder(id);
  emitMock('agent://shop.orderUpdated', clone(order));
  return clone(order);
});

cmd('shop_order_status', (args): Order => {
  requireUser();
  const o = mockState.orders.find((x) => x.id === str(args, 'orderId'));
  if (!o) {
    mockError('notFound', 'Order not found', { name: str(args, 'orderId') ?? '' });
  }
  return clone(o);
});

cmd('shop_orders', (args): ShopOrdersResponse => {
  const user = requireUser();
  const q = obj<{ page?: number | null; pageSize?: number | null; activeOnly?: boolean | null }>(args, 'q') ?? {};
  let items = mockState.orders.filter((o) => o.userId === user.id || o.userId === USER_ID);
  if (q.activeOnly) {
    items = items.filter((o) => o.status !== 'done' && o.status !== 'cancelled');
  }
  const page = Math.max(1, q.page ?? 1);
  const pageSize = Math.min(100, Math.max(1, q.pageSize ?? 20));
  return { items: clone(items.slice((page - 1) * pageSize, page * pageSize)), total: items.length };
});

// ----- chat -----------------------------------------------------------------------------------------------------------

cmd('chat_history', (args): ChatHistoryResponse => {
  requireUser();
  const q = obj<{ roomId?: string | null; before?: string | null; limit?: number | null }>(args, 'q') ?? {};
  const roomId = q.roomId ?? ROOM_ID;
  let items = mockState.messages.filter((m) => m.roomId === roomId);
  if (q.before) {
    const idx = items.findIndex((m) => m.id === q.before);
    if (idx >= 0) {
      items = items.slice(0, idx);
    }
  }
  const limit = Math.min(200, Math.max(1, q.limit ?? 50));
  const hasMore = items.length > limit;
  const page = items.slice(-limit);
  const unread = mockState.messages.filter(
    (m) => m.roomId === roomId && m.readAt === null && m.senderId !== mockState.user?.id,
  ).length;
  return { roomId, items: clone(page), hasMore, unread };
});

cmd('chat_send', (args): ChatMessage => {
  const user = requireUser();
  const text = (str(args, 'text') ?? '').trim();
  if (text.length === 0 || text.length > 2000) {
    mockError('validation', 'text must be 1–2000 chars', {
      field: 'text',
      reason: text.length === 0 ? 'required' : 'max',
    });
  }
  const roomId = str(args, 'roomId') ?? ROOM_ID;
  const key = str(args, 'idempotencyKey');
  if (key && mockState.idempotency.has(key)) {
    return clone(mockState.idempotency.get(key) as ChatMessage);
  }
  const msg: ChatMessage = {
    id: newId(),
    roomId,
    senderId: user.id,
    senderName: user.displayName,
    senderRole: user.role,
    text,
    createdAt: nowIso(),
    readAt: nowIso(),
    kind: 'text',
  };
  mockState.messages.push(msg);
  if (key) {
    mockState.idempotency.set(key, msg);
  }
  later(2000, () => {
    const reply: ChatMessage = {
      id: newId(),
      roomId,
      senderId: ADMIN_ID,
      senderName: ADMIN_NAME,
      senderRole: 'admin',
      text: ADMIN_REPLIES[Math.floor(Math.random() * ADMIN_REPLIES.length)] ?? 'Ok',
      createdAt: nowIso(),
      readAt: null,
      kind: 'admin',
    };
    mockState.messages.push(reply);
    emitMock('agent://chat.message', clone(reply));
  });
  return clone(msg);
});

cmd('chat_mark_read', (args): ChatMarkReadResponse => {
  requireUser();
  const roomId = str(args, 'roomId') ?? ROOM_ID;
  const upTo = str(args, 'upToMessageId') ?? '';
  const items = mockState.messages.filter((m) => m.roomId === roomId);
  const idx = items.findIndex((m) => m.id === upTo);
  const limit = idx >= 0 ? idx : items.length - 1;
  for (let i = 0; i <= limit; i += 1) {
    const m = items[i];
    if (m && m.readAt === null) {
      m.readAt = nowIso();
    }
  }
  const unread = items.filter((m) => m.readAt === null && m.senderId !== mockState.user?.id).length;
  return { roomId, unread };
});

// ----- booking --------------------------------------------------------------------------------------------------------

cmd('booking_seats', (args): BookingSeatsResponse => {
  const date = str(args, 'date');
  if (!date || !/^\d{4}-\d{2}-\d{2}$/.test(date)) {
    mockError('validation', 'date must be YYYY-MM-DD', { field: 'date', reason: 'format' });
  }
  const me = mockState.user?.id;
  const bookings = mockState.bookings
    .filter((b) => b.from.slice(0, 10) === date || b.to.slice(0, 10) === date)
    .map((b) => ({
      ...b,
      userId: b.userId === me || b.userId === USER_ID ? (me ?? b.userId) : '00000000-0000-0000-0000-000000000000',
    }));
  return { date, seats: clone(SEATS), bookings, slotMinutes: SLOT_MINUTES, openFrom: '10:00', openTo: '06:00' };
});

cmd('booking_reserve', (args): Booking => {
  const user = requireUser();
  const pcId = str(args, 'pcId');
  const from = str(args, 'from');
  const to = str(args, 'to');
  if (!pcId || !from || !to) {
    mockError('validation', 'pcId, from, to are required', {
      field: !pcId ? 'pcId' : !from ? 'from' : 'to',
      reason: 'required',
    });
  }
  const seatRow = SEATS.find((s) => s.pcId === pcId);
  if (!seatRow) {
    mockError('notFound', 'Seat not found', { name: pcId });
  }
  const f = Date.parse(from);
  const t = Date.parse(to);
  if (Number.isNaN(f) || Number.isNaN(t) || t <= f) {
    mockError('validation', 'Invalid time range', { field: 'to', reason: 'format' });
  }
  if (f < Date.now() - 60_000) {
    mockError('validation', 'Start must be in the future', { field: 'from', reason: 'min' });
  }
  if (seatRow.status === 'maintenance' || seatRow.status === 'offline') {
    mockError('conflict', 'Seat unavailable', { reason: seatRow.status });
  }
  const overlap = mockState.bookings.some(
    (b) =>
      b.pcId === pcId &&
      b.status !== 'cancelled' &&
      b.status !== 'expired' &&
      Date.parse(b.from) < t &&
      Date.parse(b.to) > f,
  );
  if (overlap) {
    mockError('conflict', 'Slot already booked', { reason: 'overlap' });
  }
  const booking: Booking = {
    id: newId(),
    userId: user.id,
    pcId,
    from: new Date(f).toISOString(),
    to: new Date(t).toISOString(),
    status: 'confirmed',
  };
  mockState.bookings.push(booking);
  return clone(booking);
});

cmd('booking_cancel', (args): Booking => {
  const user = requireUser();
  const b = mockState.bookings.find((x) => x.id === str(args, 'bookingId'));
  if (!b) {
    mockError('notFound', 'Booking not found', { name: str(args, 'bookingId') ?? '' });
  }
  if (b.userId !== user.id && b.userId !== USER_ID) {
    mockError('forbidden', 'Not your booking', { reason: 'owner' });
  }
  b.status = 'cancelled';
  return clone(b);
});

// ----- tournaments ----------------------------------------------------------------------------------------------------

cmd('tournaments_list', (args): Tournament[] => {
  const q = obj<{ state?: Tournament['state'] | null; gameId?: string | null }>(args, 'q') ?? {};
  let items = mockState.tournaments.slice();
  if (q.state) {
    items = items.filter((t) => t.state === q.state);
  }
  if (q.gameId) {
    items = items.filter((t) => t.gameId === q.gameId);
  }
  return clone(items);
});

cmd('tournaments_join', (args): Tournament => {
  requireUser();
  const t = mockState.tournaments.find((x) => x.id === str(args, 'tournamentId'));
  if (!t) {
    mockError('notFound', 'Tournament not found', { name: str(args, 'tournamentId') ?? '' });
  }
  if (t.joined) {
    return clone(t);
  }
  if (t.state !== 'registration') {
    mockError('conflict', 'Registration closed', { reason: 'registrationClosed' });
  }
  if (t.players >= t.maxPlayers) {
    mockError('conflict', 'Tournament is full', { reason: 'full' });
  }
  t.players += 1;
  t.joined = true;
  return clone(t);
});

cmd('tournaments_leaderboard', (args): TournamentsLeaderboardResponse => {
  const id = str(args, 'tournamentId') ?? '';
  if (!mockState.tournaments.some((t) => t.id === id)) {
    mockError('notFound', 'Tournament not found', { name: id });
  }
  const limit = Math.min(100, Math.max(1, num(args, 'limit') ?? 50));
  const entries = LEADERBOARD.slice(0, limit);
  const me = mockState.user
    ? (LEADERBOARD.find((e) => e.userId === mockState.user?.id || e.userId === USER_ID) ?? null)
    : null;
  return {
    tournamentId: id,
    entries: clone(entries),
    updatedAt: nowIso(),
    me: me && !entries.includes(me) ? clone(me) : null,
  };
});

// ----- profile --------------------------------------------------------------------------------------------------------

cmd('profile_get', (): User => clone(requireUser()));

cmd('profile_update', (args): User => {
  const user = requireUser();
  const patch = obj<ProfileUpdateRequest>(args, 'patch') ?? {};
  if (patch.displayName !== undefined && patch.displayName !== null) {
    const name = patch.displayName.trim();
    if (name.length === 0 || name.length > 32) {
      mockError('validation', 'displayName must be 1–32 chars', {
        field: 'displayName',
        reason: name.length === 0 ? 'required' : 'max',
      });
    }
    user.displayName = name;
  }
  if (patch.avatarUrl !== undefined) {
    user.avatarUrl = patch.avatarUrl;
  }
  if (patch.locale) {
    user.locale = patch.locale;
  }
  if (patch.pin !== undefined && patch.pin !== null && !/^\d{4,6}$/.test(patch.pin)) {
    mockError('validation', 'pin must be 4–6 digits', { field: 'pin', reason: 'format' });
  }
  // D-107: the player gives the date of birth once; then only the desk changes it.
  if (patch.birthDate !== undefined && patch.birthDate !== null) {
    if (user.birthDate) {
      mockError('forbidden', 'Only the club desk changes the date of birth', { reason: 'birthDateLocked' });
    }
    if (!/^\d{4}-\d{2}-\d{2}$/.test(patch.birthDate)) {
      mockError('validation', 'birthDate format', { field: 'birthDate', reason: 'format' });
    }
    if (patch.birthDate > isoDay(new Date())) {
      mockError('validation', 'birthDate in the future', { field: 'birthDate', reason: 'future' });
    }
    user.birthDate = patch.birthDate;
  }
  return clone(user);
});

cmd('profile_stats', (): UserStats => {
  const user = requireUser();
  return user.role === 'guest'
    ? { totalHours: 0, sessionsCount: 0, favoriteGames: [], spent: uzs(0), rank: 0 }
    : clone(STATS);
});

cmd('profile_achievements', (): Achievement[] => {
  const user = requireUser();
  return user.role === 'guest' ? [] : clone(ACHIEVEMENTS);
});

cmd('profile_loyalty', (): Loyalty => {
  const user = requireUser();
  return user.role === 'guest' ? { level: 0, points: 0, nextLevelAt: 500, perks: [] } : clone(LOYALTY);
});

cmd('profile_game_settings', (): PlayerSettingsItem[] => {
  const user = requireUser();
  return user.role === 'guest' ? [] : clone(mockState.gameSettings);
});

cmd('profile_game_settings_reset', (args): PlayerSettingsItem[] => {
  requireUser();
  const gameId = str(args, 'gameId');
  mockState.gameSettings = mockState.gameSettings.filter((g) => g.gameId !== gameId);
  return clone(mockState.gameSettings);
});

// ----- settings / policy ----------------------------------------------------------------------------------------------

cmd('settings_get', (): ShellSettings => clone(mockState.settings));

cmd('settings_set', (args): ShellSettings => {
  const patch = obj<SettingsSetRequest>(args, 'patch');
  if (!patch || Object.values(patch).every((v) => v === null || v === undefined)) {
    mockError('validation', 'patch must set at least one key', { field: 'patch', reason: 'required' });
  }
  const s = mockState.settings;
  if (patch.favorites != null) {
    if (!mockState.user || mockState.user.role === 'guest' || !mockState.deviceSettings) {
      mockError('forbidden', "Favourites need a member's account", { reason: 'noAccount' });
    }
    if (patch.favorites.length > 60 || new Set(patch.favorites).size !== patch.favorites.length) {
      mockError('validation', 'favorites: at most 60 unique ids', { field: 'favorites', reason: 'max' });
    }
    s.favorites = [...patch.favorites];
  }
  if (patch.theme != null) {
    if (!s.availableThemes.includes(patch.theme)) {
      mockError('notFound', 'Theme not found', { name: patch.theme });
    }
    s.theme = patch.theme;
  }
  if (patch.locale != null) {
    s.locale = patch.locale;
  }
  if (patch.volume != null) {
    if (patch.volume < 0 || patch.volume > 100) {
      mockError('validation', 'volume must be 0–100', { field: 'volume', reason: 'max' });
    }
    s.volume = Math.round(patch.volume);
    mockState.volume.level = s.volume;
  }
  if (patch.muted != null) {
    s.muted = patch.muted;
    mockState.volume.muted = patch.muted;
  }
  if (patch.idleTimeoutSec != null) {
    s.idleTimeoutSec = Math.max(0, Math.round(patch.idleTimeoutSec));
  }
  if (patch.showMetricsOverlay != null) {
    s.showMetricsOverlay = patch.showMetricsOverlay;
  }
  if (patch.allowVirtualKeyboard != null) {
    if (!mockState.policy.kiosk.allowVirtualKeyboard && patch.allowVirtualKeyboard) {
      mockError('policyDenied', 'Virtual keyboard disabled by policy', {
        rule: 'allowVirtualKeyboard',
        field: 'allowVirtualKeyboard',
      });
    }
    s.allowVirtualKeyboard = patch.allowVirtualKeyboard;
  }
  if (patch.uiSounds != null) {
    s.uiSounds = patch.uiSounds;
  }
  if (patch.mouse != null) {
    // D-114: the member's pointer settings, kept on their account (the Shell applied them with `pc_mouse_set`).
    if (!mockState.user || mockState.user.role === 'guest' || !mockState.deviceSettings) {
      mockError('forbidden', "Mouse settings need a member's account", { reason: 'noAccount' });
    }
    s.mouse = { ...patch.mouse };
  }
  saveAccount();
  if (patch.theme != null) {
    emitMock('kiosk://themeChanged', clone(builtinThemes[patch.theme] ?? DEFAULT_THEME));
  }
  if (patch.locale != null) {
    emitMock('kiosk://localeChanged', { locale: patch.locale });
  }
  return clone(s);
});

cmd(
  'settings_get_theme',
  (args): Theme => {
    const name = str(args, 'name') ?? mockState.settings.theme;
    return clone(builtinThemes[name] ?? DEFAULT_THEME);
  },
  { fast: true },
);

cmd('settings_list_themes', (): string[] => mockState.settings.availableThemes.slice(), { fast: true });

cmd('settings_get_shell_config', (): ShellConfig => clone(SHELL_CONFIG), { fast: true });

cmd('policy_get', (): Policy => clone(mockState.policy));

cmd('policy_reload', (args): PolicyReloadResponse => {
  const force = bool(args, 'force') ?? false;
  return { policy: clone(mockState.policy), source: force ? 'server' : 'cache', applied: true, changed: [] };
});

// ----- system ---------------------------------------------------------------------------------------------------------

cmd(
  'sys_pc_info',
  (): PcInfo => ({ ...clone(PC_INFO), serverTime: nowIso(), uptimeSec: METRICS.uptimeSec + metricsSeq * 5 }),
);

/**
 * D-127: `?gpu=nvidia|amd|none` — the PC's video card (default NVIDIA). `?gpuPlayers=all` also lets players open AMD's
 * panel (the owner's second switch: AMD settings are not rolled back at boot). `?gpuPanels=none`: no panel is found on
 * the PC and `pc_gpu_panels` answers an empty list (the button still shows for the card; a click says it is not
 * installed).
 */
type MockGpu = 'nvidia' | 'amd' | 'none';
function mockGpu(): MockGpu {
  const raw = typeof window === 'undefined' ? null : new URLSearchParams(window.location.search).get('gpu');
  return raw === 'amd' || raw === 'none' ? raw : 'nvidia';
}
function mockGpuOthersForPlayers(): boolean {
  return typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('gpuPlayers') === 'all';
}
const MOCK_GPU_MODELS: Readonly<Record<MockGpu, string>> = {
  nvidia: 'NVIDIA GeForce RTX 4070',
  amd: 'AMD Radeon RX 6600',
  none: 'Microsoft Basic Display Adapter',
};
function mockGpuPanelsMissing(): boolean {
  return typeof window !== 'undefined' && new URLSearchParams(window.location.search).get('gpuPanels') === 'none';
}
function mockGpuPanels(): MockGpuPanel[] {
  const gpu = mockGpu();
  if (gpu === 'none' || mockGpuPanelsMissing()) {
    return [];
  }
  return gpu === 'amd' ? [{ vendor: 'amd', name: 'AMD Software' }] : clone(PC_GPU_PANELS);
}
function requireAdminToken(args: Record<string, unknown>): void {
  const admin = mockState.adminToken;
  if (!admin || admin.token !== str(args, 'adminToken') || admin.expiresAt <= Date.now()) {
    mockError('unauthorized', 'invalid or expired admin token');
  }
}

cmd('sys_hardware', (): HardwareInfo => {
  const hardware = clone(HARDWARE);
  const model = MOCK_GPU_MODELS[mockGpu()];
  hardware.gpu = hardware.gpu.map((g) => ({ ...g, model }));
  return hardware;
});

cmd(
  'sys_gpu_panels',
  (args): GpuPanelState[] => {
    requireAdminToken(args);
    return mockGpuPanels().map((p) => ({
      kind: p.vendor,
      installed: true,
      open: false,
      players:
        Boolean(mockState.user) && SETTINGS.features.gpuPanel && (p.vendor === 'nvidia' || mockGpuOthersForPlayers()),
      rolledBack: p.vendor === 'nvidia',
    }));
  },
  { fast: true },
);

cmd('sys_open_gpu_panel', (args): SysOpenGpuPanelResponse => {
  requireAdminToken(args);
  const vendor = str(args, 'vendor');
  if (vendor !== 'nvidia' && vendor !== 'amd' && vendor !== 'intel') {
    mockError('validation', 'vendor: must be nvidia, amd or intel', { field: 'vendor', reason: 'format' });
  }
  if (!mockGpuPanels().some((p) => p.vendor === vendor)) {
    mockError('notFound', 'The panel is not installed', { reason: 'notInstalled' });
  }
  console.info(`[mock] sys_open_gpu_panel(${vendor}) — the administrator's panel would open over the shell`);
  return { kind: vendor, alreadyOpen: false, pids: [], byAdmin: true };
});

cmd('sys_save_gpu_baseline', (args): SysSaveGpuBaselineResponse => {
  requireAdminToken(args);
  if (mockGpu() !== 'nvidia') {
    mockError('notFound', 'No NVIDIA video card', { reason: 'noGpu' });
  }
  console.info('[mock] sys_save_gpu_baseline — the agent would save the NVIDIA settings as the PC baseline');
  return { capturedAt: new Date().toISOString(), driverSettings: true, displayValues: 2 };
});

cmd('sys_metrics', (): PcMetrics => metricsSample(), { fast: true });

cmd('sys_call_admin', (args): SysCallAdminResponse => {
  const category = str(args, 'category');
  if (!category || !['help', 'technical', 'order', 'other'].includes(category)) {
    mockError('validation', 'Unknown category', { field: 'category', reason: 'format' });
  }
  const sinceLast = Date.now() - mockState.lastCallAdminAt;
  if (sinceLast < 30_000) {
    mockError('rateLimited', 'Already called recently', { retryAfterSec: Math.ceil((30_000 - sinceLast) / 1000) });
  }
  mockState.lastCallAdminAt = Date.now();
  const ticketId = newId();
  later(3000, () =>
    emitMock('agent://admin.message', {
      id: newId(),
      from: ADMIN_NAME,
      text: 'On my way to your seat.',
      level: 'info',
      requiresAck: false,
      at: nowIso(),
    }),
  );
  return { ticketId, createdAt: nowIso(), queuePosition: 1 };
});

/** As the Agent: refused during a session (`conflict sessionActive`, SHELL_CHANGES 93). */
const power = (args: Record<string, unknown>): ScheduledResult => {
  const s = mockState.session;
  if (s && s.state !== 'ended' && s.state !== 'idle') {
    mockError('conflict', 'A session is open', { reason: 'sessionActive' });
  }
  return { scheduledAt: isoIn(num(args, 'delaySec') ?? 30) };
};
cmd('sys_reboot', power);
cmd('sys_shutdown', power);

cmd('sys_lock_screen', (): OkResponse => {
  const s = mockState.session;
  if (s && s.state === 'active') {
    s.state = 'locked';
    s.pausedAt = nowIso();
    mockState.kiosk.locked = true;
    emitSession();
  }
  emitMock('agent://shell.command', { command: 'lock', args: { reason: 'user', message: null }, commandId: newId() });
  return { ok: true };
});

cmd(
  'sys_set_volume',
  (args): VolumeState => {
    const level = num(args, 'level');
    if (level === undefined || level < 0 || level > 100) {
      mockError('validation', 'level must be 0–100', { field: 'level', reason: 'max' });
    }
    mockState.volume = { level: Math.round(level), muted: bool(args, 'muted') ?? mockState.volume.muted };
    mockState.settings.volume = mockState.volume.level;
    mockState.settings.muted = mockState.volume.muted;
    saveAccount();
    return { ...mockState.volume };
  },
  { fast: true },
);

cmd(
  'sys_set_locale',
  (args): SysSetLocaleResponse => {
    const locale = str(args, 'locale') as Locale | undefined;
    if (!locale || !['en', 'ru', 'uz'].includes(locale)) {
      mockError('validation', 'Unknown locale', { field: 'locale', reason: 'format' });
    }
    mockState.settings.locale = locale;
    emitMock('kiosk://localeChanged', { locale });
    return { locale };
  },
  { fast: true },
);

cmd('sys_unlock_admin', (args): SysUnlockAdminResponse => {
  const now = Date.now();
  mockState.adminAttempts = mockState.adminAttempts.filter((t) => now - t < 60_000);
  if (mockState.adminAttempts.length >= 3) {
    mockError('rateLimited', 'Too many attempts', { retryAfterSec: 60 });
  }
  mockState.adminAttempts.push(now);
  if (str(args, 'pin') !== MOCK_ADMIN_PIN) {
    mockError('unauthorized', 'Wrong admin PIN', { reason: 'wrongPin' });
  }
  mockState.adminAttempts = [];
  const token = newId();
  mockState.adminToken = { token, expiresAt: now + 300_000 };
  return { ok: true, adminToken: token, expiresAt: new Date(now + 300_000).toISOString() };
});

/**
 * A staff member's Windows sign-in: the mock knows the demo staff — owner 0000 (may service PCs) and cashier 1111
 * (without the owner's mark: `forbidden pcService`); anything else is a wrong PIN. Nothing is signed out.
 */
cmd('sys_staff_sign_in', (args): SysStaffSignInResponse => {
  const pin = str(args, 'pin') ?? '';
  if (!/^\d{4,8}$/.test(pin)) {
    mockError('validation', 'PIN must be 4-8 digits', { field: 'pin', reason: 'digits4to8' });
  }
  if (mockState.user || (mockState.session && mockState.session.state !== 'ended')) {
    mockError('conflict', 'A player is on this PC: end the session first', { reason: 'sessionActive' });
  }
  if (pin === '1111') {
    mockError('forbidden', 'This staff member may not sign in to the club PCs', { reason: 'pcService' });
  }
  if (pin !== MOCK_ADMIN_PIN) {
    mockError('unauthorized', 'No active staff member with this PIN', { reason: 'invalidPin' });
  }
  console.info('[mock] sys_staff_sign_in — the agent would sign the kiosk out of Windows now');
  return { staffName: 'Владелец', until: new Date(Date.now() + 4 * 3600_000).toISOString(), signInWithinSec: 600 };
});

cmd('sys_reset_profile', (args): ResetProfileResult => {
  const admin = mockState.adminToken;
  if (!admin || admin.token !== str(args, 'adminToken') || admin.expiresAt <= Date.now()) {
    mockError('unauthorized', 'invalid or expired admin token');
  }
  console.info('[mock] sys_reset_profile — the agent would reset the player profile and restart the shell');
  return { started: true, sessionId: mockState.session?.id };
});

cmd('sys_ack_admin_message', (): OkResponse => ({ ok: true }), { fast: true });

cmd(
  'sys_log_client_error',
  (args): null => {
    const e = obj<{ level: string; message: string; stack?: string | null; route?: string | null }>(args, 'e');
    if (e && import.meta.env.DEV) {
      console.debug(`[mock:logClientError] ${e.level}: ${e.message}`, e.route ?? '');
    }
    return null;
  },
  { fast: true },
);

cmd(
  'update_check',
  (): UpdateCheckResponse => ({
    current: { agent: '1.4.2', shell: '1.0.0' },
    agent: null,
    shell: clone(UPDATE_MANIFEST),
  }),
);

cmd('update_apply', (args): UpdateApplyResponse => {
  const component = str(args, 'component');
  if (component !== 'agent' && component !== 'shell') {
    mockError('validation', 'Unknown component', { field: 'component', reason: 'format' });
  }
  const version = UPDATE_MANIFEST.version;
  const total = UPDATE_MANIFEST.size;
  const phases: UpdateProgress['phase'][] = ['downloading', 'verifying', 'staging', 'applying'];
  let step = 0;
  for (let pct = 10; pct <= 100; pct += 15) {
    const percent = Math.min(100, pct);
    later(500 + step * 500, () => {
      const phase = phases[Math.min(phases.length - 1, Math.floor((percent / 100) * phases.length))] ?? 'downloading';
      emitMock('agent://update.progress', {
        component,
        version,
        phase,
        percent,
        bytesDone: Math.round((total * percent) / 100),
        bytesTotal: total,
        error: null,
      });
    });
    step += 1;
  }
  later(500 + step * 500, () => {
    mockState.updateReady = true;
    emitMock('agent://update.ready', {
      component,
      version,
      restartRequired: component === 'shell',
      mandatory: false,
      applyAt: null,
    });
  });
  return { scheduled: true, at: isoIn(step * 0.5 + 1) };
});

// ----- kiosk (local) --------------------------------------------------------------------------------------------------

function requireAdmin(): void {
  const t = mockState.adminToken;
  if (!t || t.expiresAt < Date.now()) {
    mockError('forbidden', 'Admin unlock required', { reason: 'adminToken' });
  }
}

cmd('kiosk_state', (): KioskState => ({ ...clone(mockState.kiosk), gameMode: mockState.running.length > 0 }), {
  fast: true,
});

cmd(
  'kiosk_set_guard',
  (args): null => {
    const active = bool(args, 'active') ?? true;
    if (
      !active &&
      mockState.running.length === 0 &&
      (!mockState.adminToken || mockState.adminToken.expiresAt < Date.now())
    ) {
      mockError('forbidden', 'Guard may only be released while a game runs or with an admin unlock', {
        reason: 'guard',
      });
    }
    mockState.kiosk.guardActive = active;
    return null;
  },
  { fast: true },
);

cmd(
  'kiosk_set_fullscreen',
  (args): null => {
    requireAdmin();
    mockState.kiosk.fullscreen = bool(args, 'on') ?? true;
    return null;
  },
  { fast: true },
);

cmd(
  'kiosk_show_overlay',
  (args): null => {
    const kind = str(args, 'kind');
    if (
      kind !== 'lock' &&
      kind !== 'ads' &&
      kind !== 'message' &&
      kind !== 'hud' &&
      kind !== 'switcher' &&
      kind !== 'none'
    ) {
      mockError('validation', 'Unknown overlay kind', { field: 'kind', reason: 'format' });
    }
    mockState.kiosk.overlay = kind;
    emitMock('kiosk://overlay', { kind, payload: args['payload'] });
    return null;
  },
  { fast: true },
);

cmd('kiosk_admin_prompt', (): null => null, { fast: true });

cmd('kiosk_monitors', () => clone(MONITORS), { fast: true });

cmd(
  'kiosk_move_to_monitor',
  (args): null => {
    const index = num(args, 'index') ?? -1;
    if (!MONITORS.some((m) => m.index === index)) {
      mockError('notFound', 'Monitor not found', { name: 'monitor' });
    }
    return null;
  },
  { fast: true },
);

cmd(
  'kiosk_virtual_keyboard',
  (): null => {
    if (!SHELL_CONFIG.kiosk.allowVirtualKeyboard) {
      mockError('policyDenied', 'Virtual keyboard disabled', { rule: 'allowVirtualKeyboard' });
    }
    return null;
  },
  { fast: true },
);

cmd('kiosk_focus', (): null => null, { fast: true });

cmd(
  'kiosk_exit',
  (args): null => {
    const token = str(args, 'adminToken');
    const action = str(args, 'action');
    if (action !== 'explorer' && action !== 'quit') {
      mockError('validation', 'action must be explorer|quit', { field: 'action', reason: 'format' });
    }
    if (!token || mockState.adminToken?.token !== token || mockState.adminToken.expiresAt < Date.now()) {
      mockError('unauthorized', 'Invalid admin token', { reason: 'adminToken' });
    }
    console.info(`[mock] kiosk_exit(${action}) — would exit the shell`);
    return null;
  },
  { fast: true },
);

cmd(
  'kiosk_reload',
  (): null => {
    if (typeof window !== 'undefined') {
      setTimeout(() => window.location.reload(), 50);
    }
    return null;
  },
  { fast: true },
);

cmd(
  'kiosk_open_devtools',
  (): null => {
    if (!SHELL_CONFIG.devtools) {
      mockError('forbidden', 'Devtools disabled', { reason: 'devtools' });
    }
    console.info('[mock] kiosk_open_devtools — use the browser devtools');
    return null;
  },
  { fast: true },
);

cmd(
  'kiosk_gamepad_state',
  (): GamepadState[] => {
    const pads: GamepadState[] = [];
    if (typeof navigator !== 'undefined' && typeof navigator.getGamepads === 'function') {
      for (const gp of navigator.getGamepads()) {
        if (gp) {
          let mask = 0;
          gp.buttons.forEach((b, i) => {
            if (b.pressed) {
              mask |= 1 << i;
            }
          });
          pads.push({
            index: gp.index,
            connected: gp.connected,
            buttons: mask,
            leftX: gp.axes[0] ?? 0,
            leftY: gp.axes[1] ?? 0,
            rightX: gp.axes[2] ?? 0,
            rightY: gp.axes[3] ?? 0,
            lt: gp.buttons[6]?.value ?? 0,
            rt: gp.buttons[7]?.value ?? 0,
          });
        }
      }
    }
    mockState.kiosk.gamepadConnected = pads.some((p) => p.connected);
    return pads;
  },
  { fast: true },
);

cmd(
  'kiosk_idle_reset',
  (): null => {
    if (mockState.kiosk.idle) {
      mockState.kiosk.idle = false;
      mockState.kiosk.idleSec = 0;
      emitMock('kiosk://idle', { idle: false, idleSec: 0, stage: 'active' });
    }
    return null;
  },
  { fast: true },
);

cmd('kiosk_i18n_bundle', (): Record<string, string> => ({}), { fast: true });

cmd(
  'kiosk_asset_url',
  (args): string => {
    const path = (str(args, 'path') ?? '').replace(/\\/g, '/');
    if (path.length === 0) {
      mockError('validation', 'path is required', { field: 'path', reason: 'required' });
    }
    if (/^(https?:|data:|blob:)/i.test(path) || path.startsWith('/')) {
      return path;
    }
    const base = path.split('/').pop() ?? path;
    const seed = base.replace(/\.[a-z0-9]+$/i, '');
    if (path.startsWith('themes/')) {
      if (/\.(mp4|webm)$/i.test(path)) {
        return 'https://cdn.jsdelivr.net/gh/mdn/interactive-examples@main/live-examples/media/examples/flower.webm';
      }
      if (seed === 'default-wallpaper') {
        return '/mock-art/default-wallpaper.jpg';
      }
      return `https://picsum.photos/seed/${seed}/1920/1080`;
    }
    if (path.startsWith('cache/media/')) {
      return `https://picsum.photos/seed/${seed}/600/900`;
    }
    mockError('forbidden', 'Path outside themes\\ or cache\\media\\', { reason: 'path' });
  },
  { fast: true },
);

// ----- pc (player PC settings) ----------------------------------------------------------------------------------------

/** Mouse / audio output the mock "PC" currently has; logout and session end put the club's values back, as in Rust. */
const pcMock = { mouse: clone(PC_MOUSE), audio: clone(PC_AUDIO_OUTPUTS) };

function restorePcMock(): void {
  pcMock.mouse = clone(PC_MOUSE);
  pcMock.audio = clone(PC_AUDIO_OUTPUTS);
}

function requirePlayer(): void {
  if (!mockState.user) {
    mockError('forbidden', 'needs a signed-in player');
  }
}

subscribeMock('agent://session.ended', restorePcMock);
subscribeMock('agent://auth.expired', restorePcMock);
const logoutWithoutRestore = registry['auth_logout'];
if (logoutWithoutRestore) {
  registry['auth_logout'] = (args) => {
    restorePcMock();
    return logoutWithoutRestore(args);
  };
}

cmd('pc_mouse_get', (): PcMouseSettings => clone(pcMock.mouse), { fast: true });

cmd('pc_mouse_set', (args): PcMouseSettings => {
  const patch = obj<Partial<PcMouseSettings>>(args, 'patch') ?? {};
  const { speed, enhancePrecision, doubleClickMs } = patch;
  if (speed !== undefined && (!Number.isInteger(speed) || speed < 1 || speed > 20)) {
    mockError('validation', 'speed: must be between 1 and 20', { field: 'speed', reason: 'must be between 1 and 20' });
  }
  if (doubleClickMs !== undefined && (!Number.isInteger(doubleClickMs) || doubleClickMs < 200 || doubleClickMs > 900)) {
    mockError('validation', 'doubleClickMs: must be between 200 and 900', {
      field: 'doubleClickMs',
      reason: 'must be between 200 and 900',
    });
  }
  requirePlayer();
  pcMock.mouse = {
    speed: speed ?? pcMock.mouse.speed,
    enhancePrecision: enhancePrecision ?? pcMock.mouse.enhancePrecision,
    doubleClickMs: doubleClickMs ?? pcMock.mouse.doubleClickMs,
  };
  return clone(pcMock.mouse);
});

cmd('pc_audio_outputs', (): PcAudioOutputs => clone(pcMock.audio));

cmd('pc_audio_set_output', (args): PcAudioOutputs => {
  const deviceId = (str(args, 'deviceId') ?? '').trim();
  if (deviceId.length === 0) {
    mockError('validation', 'deviceId: required', { field: 'deviceId', reason: 'required' });
  }
  requirePlayer();
  if (!pcMock.audio.devices.some((d) => d.id === deviceId)) {
    mockError('notFound', 'audio device not found');
  }
  pcMock.audio.devices = pcMock.audio.devices.map((d) => ({ ...d, isDefault: d.id === deviceId }));
  return clone(pcMock.audio);
});

const MOCK_GPU_VENDORS: readonly GpuVendor[] = ['nvidia', 'amd', 'intel'];

cmd(
  'pc_gpu_panels',
  (): GpuPanelInfo[] => {
    if (mockGpuPanelsMissing()) {
      return [];
    }
    // D-127: every vendor, with what the Agent lets a player open — a session, the club's switch, AMD/Intel only with
    // the second one — and why not.
    const card = mockGpu();
    return MOCK_GPU_VENDORS.map((vendor): GpuPanelInfo => {
      const panel = mockGpuPanels().find((p) => p.vendor === vendor);
      const players =
        Boolean(mockState.user) &&
        SETTINGS.features.gpuPanel &&
        card === vendor &&
        (vendor === 'nvidia' || mockGpuOthersForPlayers());
      const blocked = !mockState.user
        ? 'noSession'
        : !SETTINGS.features.gpuPanel
          ? 'notAllowed'
          : !players
            ? vendor === 'nvidia'
              ? 'notAllowed'
              : 'otherVendors'
            : panel
              ? null
              : 'notInstalled';
      return {
        vendor,
        name: panel?.name ?? MOCK_GPU_PANEL_NAMES[vendor],
        installed: Boolean(panel),
        found: panel ? 'registered' : null,
        players,
        blocked,
      };
    });
  },
  { fast: true },
);

cmd('pc_gpu_panel_open', (args): null => {
  const vendor = str(args, 'vendor');
  if (vendor !== 'nvidia' && vendor !== 'amd' && vendor !== 'intel') {
    mockError('validation', 'vendor: must be nvidia, amd or intel', { field: 'vendor', reason: 'format' });
  }
  requirePlayer();
  if (!SETTINGS.features.gpuPanel) {
    mockError('policyDenied', "Denied by policy rule 'features.gpuPanel'", { rule: 'features.gpuPanel' });
  }
  if (!mockGpuPanels().some((p) => p.vendor === vendor)) {
    mockError('notFound', 'graphics panel not found', { reason: 'notInstalled' });
  }
  if (vendor !== 'nvidia' && !mockGpuOthersForPlayers()) {
    mockError('policyDenied', 'Denied by policy rule', { rule: 'games.gpuPanel.otherVendorsForPlayers' });
  }
  console.info(`[mock] pc_gpu_panel_open(${vendor}) — would open the vendor panel over the shell`);
  return null;
});

// ----- display (refresh rates, local to the Shell: src-tauri/src/commands/display.rs) ----------------------------------

/** Rates each mock monitor offers at its resolution, by monitor index. */
const MOCK_DISPLAY_RATES: Readonly<Record<number, readonly number[]>> = {
  0: [60, 100, 120, 144, 165, 240],
  1: [60, 75, 100, 120, 144],
};
/** Same 15 s as the Shell before an unconfirmed rate is undone. */
const DISPLAY_CONFIRM_MS = 15_000;

let displayPending: { id: number; device: string; previousHz: number; revertAt: string } | null = null;
let displaySeq = 0;

const displayDevice = (index: number): string => `\\\\.\\DISPLAY${index + 1}`;

function displayInfo(index: number): DisplayInfo {
  const m = MONITORS.find((x) => x.index === index);
  if (!m) {
    mockError('notFound', 'display not found', { name: 'display' });
  }
  const device = displayDevice(m.index);
  return {
    index: m.index,
    device,
    primary: m.primary,
    width: m.width,
    height: m.height,
    hz: m.hz,
    rates: [...(MOCK_DISPLAY_RATES[m.index] ?? [m.hz])],
    pending:
      displayPending?.device === device
        ? { previousHz: displayPending.previousHz, revertAt: displayPending.revertAt }
        : null,
  };
}

function displayIndex(args: Record<string, unknown>): number {
  const device = str(args, 'device') ?? '';
  const m = MONITORS.find((x) => displayDevice(x.index) === device);
  if (!m) {
    mockError('notFound', 'display not found', { name: 'display' });
  }
  return m.index;
}

/** Sets the mock monitor's rate everywhere the UI reads it and fires `kiosk://monitorChanged` like the watcher. */
function applyDisplayHz(index: number, hz: number): void {
  for (const list of [MONITORS, mockState.kiosk.monitors]) {
    const m = list.find((x) => x.index === index);
    if (m) {
      m.hz = hz;
    }
  }
  emitMock('kiosk://monitorChanged', { monitors: clone(MONITORS), primaryIndex: 0, reason: 'resolution' });
}

cmd('display_list', (): DisplayInfo[] => MONITORS.map((m) => displayInfo(m.index)));

cmd('display_set_refresh_rate', async (args): Promise<DisplayInfo> => {
  const index = displayIndex(args);
  const hz = num(args, 'hz') ?? 0;
  const device = displayDevice(index);
  const current = displayInfo(index);
  if (displayPending && displayPending.device !== device) {
    mockError('conflict', 'another display change waits for confirmation');
  }
  if (!current.rates.includes(hz)) {
    mockError('validation', 'hz: not offered by this display', { field: 'hz', reason: 'not offered by this display' });
  }
  const previousHz = displayPending?.previousHz ?? current.hz;
  if (hz !== current.hz) {
    await delay(700); // the screen blanks for a moment on a real switch
    applyDisplayHz(index, hz);
  }
  if (hz === previousHz) {
    displayPending = null;
  } else {
    const id = ++displaySeq;
    displayPending = { id, device, previousHz, revertAt: isoIn(DISPLAY_CONFIRM_MS / 1000) };
    later(DISPLAY_CONFIRM_MS, () => {
      if (displayPending?.id === id) {
        displayPending = null;
        applyDisplayHz(index, previousHz);
      }
    });
  }
  return displayInfo(index);
});

cmd('display_confirm', (args): DisplayInfo => {
  const index = displayIndex(args);
  if (displayPending?.device !== displayDevice(index)) {
    mockError('notFound', 'pending display change not found', { name: 'pending display change' });
  }
  displayPending = null;
  return displayInfo(index);
});

cmd('display_revert', (args): DisplayInfo => {
  const index = displayIndex(args);
  if (displayPending?.device === displayDevice(index)) {
    const { previousHz } = displayPending;
    displayPending = null;
    applyDisplayHz(index, previousHz);
  }
  return displayInfo(index);
});

// ----- open programs (status-bar dock) --------------------------------------------------------------------------------

/**
 * The fake programs plus a window per running game (its pid, an exe in its install folder) and per app started through
 * `apps_launch`, front-most first. A fake program of the same exe folder as a started app is that app (one window).
 */
function openWindows(): OpenWindow[] {
  const games = mockState.running
    .filter((r) => r.state === 'running')
    .map((r): OpenWindow => {
      const dir = mockState.games.find((g) => g.id === r.gameId)?.installPath ?? 'D:\\Games';
      return { pid: r.pid, hwnd: r.pid * 16, title: r.title, exePath: `${dir}\\game.exe`, icon: null };
    });
  const folder = (exe: string): string => exe.slice(0, exe.lastIndexOf('\\')).toLowerCase();
  const apps = mockState.apps.map((a): OpenWindow => {
    const app = APPS.find((x) => x.id === a.appId);
    return { pid: a.pid, hwnd: a.pid * 16, title: a.title, exePath: app?.exePath ?? '', icon: app?.iconUrl ?? null };
  });
  const others = clone(OPEN_WINDOWS).filter((w) => !apps.some((a) => folder(w.exePath).startsWith(folder(a.exePath))));
  return [...games, ...apps.reverse(), ...others];
}

cmd('kiosk_open_windows', (): OpenWindow[] => openWindows(), { fast: true });

cmd(
  'kiosk_focus_window',
  (args): boolean => {
    requireSession();
    const target = openWindows().find((w) => w.hwnd === num(args, 'hwnd'));
    if (!target) {
      mockError('notFound', 'window not found', { name: 'window' });
    }
    console.info(`[mock] kiosk_focus_window(${target.title}) — the Shell would go behind it`);
    return true;
  },
  { fast: true },
);

/** Every command name TAURI_COMMANDS.md §4.1 lists; `tests/unit/mock-coverage` compares against this. */
export const MOCKED_COMMANDS: readonly string[] = Object.keys(registry);
