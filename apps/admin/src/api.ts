/**
 * Client of the console routes (`/api/v1/admin/*`: `tools/MockServer/src/routes/admin.ts` for the counter,
 * `routes/club.ts` for everything the owner configures). Staff sign in by PIN; the token is kept in localStorage.
 * A real deployment points `VITE_ADMIN_API` at the operator's own server.
 */
import type {
  HardwareInfo,
  HeartbeatGamesVolume,
  Money,
  PcStatus,
  Policy,
  Product,
  Session,
  ServerErrorEnvelope,
  ShellFeatures,
  Tariff,
  TariffTimeWindow,
  Transaction,
} from '@clubshell/contracts';

const BASE = (import.meta.env['VITE_ADMIN_API'] as string | undefined) ?? 'http://localhost:8080/api/v1';

/**
 * A picture of the club as the console shows it: an uploaded one is a path on the club's server
 * (`/api/v1/media/{id}`, D-93) and gets the server's address; a full URL stays as it is.
 */
export function mediaUrl(url: string | null | undefined): string | null {
  const u = url?.trim();
  if (!u) return null;
  if (u.startsWith('/') && !u.startsWith('//')) return new URL(u, new URL(BASE, window.location.href)).toString();
  return u;
}

/** What the server keeps of an upload: the path the settings store. */
export interface UploadedMedia {
  id: string;
  url: string;
  contentType: string;
  size: number;
}

/** Uploads a PNG / JPEG / WebP / GIF of at most 5 MB as the owner (D-93); the server checks the bytes. */
export async function uploadMedia(
  file: Blob,
  kind: 'logo' | 'wallpaper' | 'banner' | 'screensaver' | 'other',
): Promise<UploadedMedia> {
  return call<UploadedMedia>(`/admin/media?kind=${kind}`, {
    method: 'POST',
    body: file,
    headers: { 'Content-Type': file.type || 'application/octet-stream' },
  });
}

/**
 * A game's trailer as the club server keeps it (D-97): `searching` — the server is looking for one in the Steam store,
 * `downloading` — fetching the link once, `ready` — `url` is the stored copy the PCs play, `failed` — see `reason`.
 */
export interface AdminTrailer {
  status: 'searching' | 'downloading' | 'ready' | 'failed';
  /** `link` — the card's link, `found` — found in the Steam store, `upload` — uploaded here. */
  origin: 'link' | 'found' | 'upload';
  sourceUrl: string | null;
  url: string | null;
  contentType: string | null;
  size: number | null;
  /** `notAVideo`, `streamingFormat`, `tooLarge`, `unavailable`, `unreachable`, `notFound`, `fileLost`. */
  reason:
    | string
    | null /** The card's link that gave no trailer, when the server looks in the Steam store instead (a file found replaces it). */;
  failedLink?: string | null;
  /** Why that link failed: a `reason` as above. */
  failedReason?: string | null;
}

/** The biggest trailer the club server takes (D-97). */
export const TRAILER_MAX_BYTES = 500 * 1024 * 1024;

/**
 * Uploads an MP4 (H.264) or WebM trailer of a game as the owner (D-97), reporting the share sent (0..1). XHR, not
 * fetch: fetch tells nothing of an upload's progress. The server checks the bytes.
 */
export function uploadGameTrailer(
  gameId: string,
  file: Blob,
  onProgress?: (share: number) => void,
): Promise<{ trailer: AdminTrailer }> {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `${BASE}/admin/games/${encodeURIComponent(gameId)}/trailer`);
    xhr.setRequestHeader('Content-Type', file.type || 'application/octet-stream');
    if (token) xhr.setRequestHeader('Authorization', `Bearer ${token}`);
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable && e.total > 0) onProgress?.(e.loaded / e.total);
    };
    xhr.onerror = () => reject(new AdminError('network', 'Network error', null));
    xhr.onload = () => {
      let parsed: unknown = null;
      try {
        parsed = JSON.parse(xhr.responseText);
      } catch {
        // not JSON: the status says enough
      }
      if (xhr.status >= 200 && xhr.status < 300) {
        resolve(parsed as { trailer: AdminTrailer });
        return;
      }
      const err = (parsed as ServerErrorEnvelope | null)?.error;
      if (xhr.status === 401) {
        setToken(null);
        window.dispatchEvent(new Event('admin:signed-out'));
      }
      reject(new AdminError(err?.code ?? 'internal', err?.message ?? xhr.statusText, err?.details ?? null, xhr.status));
    };
    xhr.send(file);
  });
}

/** The server's origin, what the PC installer takes as `SERVERURL` (the API base without `/api/v1`). */
export const SERVER_ORIGIN = new URL(BASE, window.location.href).origin;
const TOKEN_KEY = 'clubshell.admin.token';
const CLUB_CODE_KEY = 'clubshell.admin.clubCode';
const DEVICE_KEY = 'clubshell.admin.device';

let token: string | null = (() => {
  try {
    return localStorage.getItem(TOKEN_KEY);
  } catch {
    return null;
  }
})();

export function setToken(value: string | null): void {
  token = value;
  try {
    if (value) localStorage.setItem(TOKEN_KEY, value);
    else localStorage.removeItem(TOKEN_KEY);
  } catch {
    // private mode: the session just does not survive a reload
  }
}

/** The club code of this console (a server may hold several clubs; the PIN is looked up in the club of the code). */
export function getClubCode(): string {
  try {
    return localStorage.getItem(CLUB_CODE_KEY) ?? '';
  } catch {
    return '';
  }
}

export function setClubCode(value: string): void {
  try {
    if (value) localStorage.setItem(CLUB_CODE_KEY, value);
    else localStorage.removeItem(CLUB_CODE_KEY);
  } catch {
    // private mode: the code is typed again next time
  }
}

export function hasToken(): boolean {
  return token !== null;
}

let device: string | null = null;

/**
 * This browser's id, sent with the PIN (D-76): 32 random bytes in base64url, made once and kept in localStorage, also
 * across sign-outs. A club trusts a browser that signed in with it, so outsiders' wrong PINs (a player on the club's
 * Wi-Fi) do not lock out the desk. Without storage (private mode) the id lasts as long as the page and the browser is
 * simply never trusted.
 */
export function deviceId(): string {
  if (device) return device;
  try {
    const kept = localStorage.getItem(DEVICE_KEY);
    if (kept && /^[A-Za-z0-9_-]{22,86}$/.test(kept)) return (device = kept);
  } catch {
    // no storage: a new id for this page
  }
  const bytes = crypto.getRandomValues(new Uint8Array(32));
  device = btoa(String.fromCharCode(...bytes))
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
  try {
    localStorage.setItem(DEVICE_KEY, device);
  } catch {
    // private mode: the id is not kept
  }
  return device;
}

export interface SeatUser {
  id: string;
  displayName: string;
  role: string;
  balance: Money;
  /** The bonus account (D-106: play time only); absent from an older server. */
  bonus?: Money;
  /** D-108: true — a minor by the club's age (the «до 18» badge); absent otherwise. */
  minor?: boolean | null;
  /** D-107: true — a member whose date of birth is not known yet; absent otherwise. */
  noBirthDate?: boolean | null;
}

/**
 * The minors' night curfew on a seat (D-108): the open session the server ends at `at`, or the one it ended at `at` in the
 * last 30 minutes (`ended`).
 */
export interface SeatCurfew {
  at: string;
  ended: boolean;
  userName: string;
}

export type KioskAlert = 'logonLost' | 'profileResetFailed';

export interface Seat {
  pc: {
    id: string;
    name: string;
    zone: string;
    number: number;
    status: 'free' | 'busy' | 'locked' | 'maintenance' | 'booked' | 'offline';
    /** Versions the PC reported in its last heartbeat (absent from an older server). */
    agentVersion?: string;
    shellVersion?: string;
  };
  /**
   * What went wrong with the PC's player account after a session (SHELL_CHANGES 76–77): `logonLost` — it sits on the
   * Windows sign-in screen; `profileResetFailed` — the player's profile could not be deleted. null — nothing (absent from
   * an older server).
   */
  kioskAlert?: KioskAlert | null;
  session: Session | null;
  user: SeatUser | null;
  /**
   * The session's player holds a live sign-in on this PC; false — a desk session nobody has signed in to yet (its clock
   * already runs); null — no session (absent from an older server).
   */
  signedIn?: boolean | null;
  /**
   * The game the PC's agent reports running for this session (D-71, from its heartbeat, up to 30 s late): its catalog
   * title and art (an empty cover is null). null — none, no session, or the PC is not busy or locked; absent from an
   * older server — the map shows no game.
   */
  game?: SeatGame | null;
  /** Where the PC stands on the hall plan (SHELL_CHANGES 94); absent from an older server — the map shows zones. */
  place?: HallPlace;
  /** D-108: the minors' curfew note of the seat; null — nothing to say (absent from an older server). */
  curfew?: SeatCurfew | null;
}

/** A running game on a seat (`Seat.game`). */
export interface SeatGame {
  id: string;
  title: string;
  coverUrl: string | null;
  heroUrl: string | null;
}

export interface Member extends SeatUser {
  username: string;
}

/** A player left with a negative balance (a postpaid bill): an exact `settleDebt` top-up of `debt` clears it. */
export interface GuestDebt {
  userId: string;
  displayName: string;
  debt: Money;
  pc: string | null;
  endedAt: string | null;
  /** `guest` | `member` | `vip`; absent from an older server, which lists guests only. */
  role?: string;
}

/** A walk-in guest with money left on the account: `payable` of it may be given back in cash (`payout`). */
export interface GuestRefund {
  userId: string;
  displayName: string;
  balance: Money;
  payable: Money;
  pc: string | null;
  endedAt: string | null;
}

export interface Overview {
  at: string;
  club: { free: number; total: number };
  seats: Seat[];
  tariffs: Tariff[];
  users: Member[];
  zones: Zone[];
  /** PCs with an open repair ticket and its worst severity. */
  repairs?: { pcId: string; severity: 'high' | 'medium' }[];
  /** Unpaid postpaid bills of guests and members («Расчёт с гостями и долги»). */
  guestDebts?: GuestDebt[];
  /** Walk-in guests with an unused refund on the account (beyond the contract). */
  guestRefunds?: GuestRefund[];
  /**
   * Players' calls the desk has not closed: open and answered ones of the last 12 hours, newest first (cash desk part 3).
   * Absent from an older server: no inbox then.
   */
  calls?: Call[];
  /** The club's hall plan (SHELL_CHANGES 94); null — none drawn; absent from an older server. */
  hallPlan?: HallPlan | null;
  /** D-108: the club's age of majority (`limits.minorAge`) for the seat's «до 18»; absent from an older server. */
  minorAge?: number;
}

export type CallCategory = 'help' | 'technical' | 'order' | 'other' | 'problem';

/** A player's call to the desk: the PC's «Позвать администратора», its telemetry copy, or a «report a problem» text. */
export interface Call {
  id: string;
  pcId: string;
  pcName: string;
  pcNumber: number;
  user: { id: string; displayName: string } | null;
  category: CallCategory;
  message: string | null;
  source: 'direct' | 'telemetry' | 'report';
  /** When the server got it. */
  at: string;
  status: 'open' | 'acked' | 'resolved';
  /** Came within 10 minutes of an answered call of the same PC: shown, never rung again. */
  repeat: boolean;
  ackedBy: string | null;
  ackedAt: string | null;
}

/** Error carrying the server's `ErrorCode` so screens can map `insufficientFunds` and friends to copy. */
export class AdminError extends Error {
  constructor(
    readonly code: string,
    message: string,
    readonly details: Record<string, unknown> | null,
    /** HTTP status; 0 when no answer came back. */
    readonly status = 0,
  ) {
    super(message);
    this.name = 'AdminError';
  }
}

/**
 * A money request with no answer in this time is a lost answer (status 0): a dropped club link can otherwise hold a
 * payment "in progress" for minutes. The money screens then offer the same payment again under the same key. Other
 * requests wait as long as the browser does (a PC command waits up to 30 s for the PC's answer).
 */
const MONEY_TIMEOUT_MS = 20_000;

async function call<T>(path: string, init?: RequestInit, timeoutMs?: number): Promise<T> {
  let res: Response;
  const abort = new AbortController();
  const timer = timeoutMs ? window.setTimeout(() => abort.abort(), timeoutMs) : 0;
  try {
    res = await fetch(`${BASE}${path}`, {
      ...init,
      signal: abort.signal,
      headers: {
        'Content-Type': 'application/json',
        ...(token ? { Authorization: `Bearer ${token}` } : {}),
        ...(init?.headers ?? {}),
      },
    });
  } catch (e) {
    throw new AdminError('network', e instanceof Error ? e.message : 'Network error', null);
  } finally {
    window.clearTimeout(timer);
  }
  if (!res.ok) {
    const envelope = (await res.json().catch(() => null)) as ServerErrorEnvelope | null;
    const err = envelope?.error;
    if (res.status === 401 && path !== '/admin/login') {
      setToken(null);
      window.dispatchEvent(new Event('admin:signed-out'));
    }
    throw new AdminError(err?.code ?? 'internal', err?.message ?? res.statusText, err?.details ?? null, res.status);
  }
  return (await res.json()) as T;
}

/**
 * A UUID for `Idempotency-Key`; `crypto.randomUUID` exists only on https/localhost, a LAN console may be plain http.
 * A money sheet takes one when the cashier starts an action and keeps it until a definite answer (D-46).
 */
export function newKey(): string {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = ((b[6] ?? 0) & 0x0f) | 0x40;
  b[8] = ((b[8] ?? 0) & 0x3f) | 0x80;
  const h = Array.from(b, (x) => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/** Keys of money actions still waiting for a definite answer, by path + body. */
const pendingKeys = new Map<string, { key: string; at: number }>();

/**
 * How long a lost answer may be retried under the same key. Later, an identical body (the same top-up, `end` of the
 * same PC) is a new cashier action: reusing the key would replay the old result and silently skip it.
 */
const RETRY_WINDOW_MS = 2 * 60_000;

/**
 * POST of a money action with an `Idempotency-Key`. A sheet that holds its own key for the action (`held`) keeps it
 * frozen until a definite answer, however late the cashier retries (D-46). Either way the key of a lost answer (no
 * response or 5xx) is also remembered by path + body: when the cashier closes the frozen sheet and enters the same
 * action again shortly after, the same key goes out, so the server replays the first result instead of charging twice;
 * a success, a refusal (4xx) or {@link RETRY_WINDOW_MS} ends the action, and the next identical request is a new one.
 */
async function postMoney<T>(path: string, payload: unknown, held?: string, timeoutMs = MONEY_TIMEOUT_MS): Promise<T> {
  const body = JSON.stringify(payload);
  const action = `${path} ${body}`;
  const now = Date.now();
  const pending = pendingKeys.get(action);
  const key = pending && now - pending.at < RETRY_WINDOW_MS ? pending.key : (held ?? newKey());
  pendingKeys.set(action, { key, at: now });
  try {
    const r = await call<T>(path, { method: 'POST', body, headers: { 'Idempotency-Key': key } }, timeoutMs);
    pendingKeys.delete(action);
    return r;
  } catch (e) {
    if (e instanceof AdminError && e.status >= 400 && e.status < 500) pendingKeys.delete(action);
    throw e;
  }
}

const post = <T>(path: string, payload: unknown): Promise<T> =>
  call<T>(path, { method: 'POST', body: JSON.stringify(payload) });
const patch = <T>(path: string, payload: unknown): Promise<T> =>
  call<T>(path, { method: 'PATCH', body: JSON.stringify(payload) });
const put = <T>(path: string, payload: unknown): Promise<T> =>
  call<T>(path, { method: 'PUT', body: JSON.stringify(payload) });
const del = <T>(path: string): Promise<T> => call<T>(path, { method: 'DELETE' });

/** The top-up booked with an open or extend (for the receipt); `bonus` is 0 for a guest. */
export interface SessionPaid {
  transaction: Transaction;
  bonus: Money;
}

export interface SessionResult {
  session: Session;
  charged: Money;
  /** After the action; after an end it is the settled balance (negative — a debt). */
  balance?: Money;
  refunded?: Money;
  /** Whose session it is (absent from an older server). */
  user?: { id: string; displayName: string; role: string };
  payment?: SessionPaid | null;
  /** End of a walk-in guest's session: the cash that may be given back now (D-37); null for members. */
  payable?: Money | null;
  /**
   * A walk-in guest's seat (D-96): the four digits the guest types on the PC to sign in. Sent once, in this answer
   * only (the server keeps just its hash): the console shows it to the cashier, who names it to the guest.
   */
  guestCode?: string;
}

export interface TopUpResult {
  balance: Money;
  transaction: Transaction;
  bonus?: Money;
}

/** Why a desk top-up is taken back (D-91). */
export type TopUpCancelReason = 'wrongAmount' | 'wrongClient' | 'other';

/**
 * A desk top-up taken back (D-91): the reversal row `id`, the top-up it cancels and what went back by its method.
 * Amounts in tiyin.
 */
export interface TopUpCancelled {
  id: string;
  at: string;
  transactionId: string;
  topUpAt: string;
  amount: number;
  bonus: number;
  method: PayMethod;
  reasonCode: TopUpCancelReason;
  note: string | null;
  staffName: string;
}

export interface TopUpCancelResult {
  cancelled: TopUpCancelled;
  balance: Money;
  /** The right top-up booked in the same step (`amount` sent), else null. */
  topUp: TopUpResult | null;
  expectedCash: number;
}

export interface PayoutResult {
  balance: Money;
  /** What is still payable after this payout (normally 0). */
  payable: Money;
  transaction: Transaction;
}

/** How the client paid at the counter; the server books the top-up under it and splits the X / Z reports by it. */
export type PayMethod = 'cash' | 'card' | 'payme' | 'click' | 'uzum';

/** One row of the counter's client search (`GET /admin/clients/lookup`): the 8 best matches, recent clients when empty. */
export interface ClientHit {
  id: string;
  displayName: string;
  username: string;
  /** Last 4 digits of the phone; null when the client left none. */
  phoneTail: string | null;
  balance: Money;
  bonus: Money;
  cardId: string | null;
  /** The PC the client is playing on right now. */
  playing: { pcId: string; pcName: string } | null;
  /** In this club's blacklist: the club refuses them a session. */
  blacklisted?: boolean;
  /** D-107: `YYYY-MM-DD`; null — not given yet; absent from an older server. */
  birthDate?: string | null;
  /** D-108: a minor by the club's age; null — no date of birth. */
  minor?: boolean | null;
}

/** Money taken with opening or extending: the server tops up and opens in one transaction (a refusal books nothing). */
export interface SessionPayment {
  amount: number;
  method: PayMethod;
}

// ---------------------------------------------------------------------------------------------------------------------
// Cash desk part 3 (beyond the contract): the bar, moves, bulk commands
// ---------------------------------------------------------------------------------------------------------------------

/** How a bar sale was paid: a counter method, or the buyer's balance (D-52). */
export type SaleMethod = PayMethod | 'balance';

/**
 * A bar sale as the desk sends it (D-52): `saleId` is made once per cart and becomes the sale's id, so one cart is never
 * booked twice; `total` is what the desk shows (409 `priceChanged` when the server's differs). With `payment` (exactly
 * the total) a method sale — `userId` only names the buyer; without it a balance sale of `userId`.
 */
export interface SaleInput {
  saleId: string;
  items: { productId: string; qty: number }[];
  total: number;
  userId?: string;
  pcId?: string;
  payment?: { method: PayMethod; amount: number };
}

/** One line as sold: the title and the price of that moment (tiyin). */
export interface SaleLine {
  productId: string;
  title: string;
  qty: number;
  price: number;
  amount: number;
}

export interface Sale {
  id: string;
  at: string;
  /** Null: the owner's own sale (D-101), in no shift. */
  shiftId: string | null;
  method: SaleMethod;
  total: number;
  staffName: string;
  user: { id: string; displayName: string; role: string } | null;
  pc: { id: string; name: string } | null;
  lines: SaleLine[];
}

export interface SaleResponse {
  sale: Sale;
  /** The buyer's balance after a balance sale; null for a method sale. */
  balance: Money | null;
  /** Each line's product after the sale. */
  products: Product[];
  expectedCash: number;
}

/** Why a sale is taken back (D-56): a defect does not go back on the shelf; «other» needs a note. */
export type VoidReason = 'mistake' | 'returned' | 'defect' | 'other';

export interface SaleVoid {
  id: string;
  at: string;
  saleId: string;
  saleAt: string;
  method: SaleMethod;
  total: number;
  reasonCode: VoidReason;
  note: string | null;
  staffName: string;
}

export interface SaleVoidResponse {
  void: SaleVoid;
  balance: Money | null;
  products: Product[];
  expectedCash: number;
}

/** The PC the desk sees the session on (`fromPcId`), the target, and an hourly tariff when the target's zone needs one. */
export interface MoveInput {
  fromPcId: string;
  sessionId?: string;
  toPcId: string;
  tariffId?: string;
}

export interface MoveResponse {
  session: Session;
  from: { pcId: string; name: string };
  to: { pcId: string; name: string };
  tariffChanged: boolean;
  user: { id: string; displayName: string; role: string };
  /** False: the player signs in on the target. */
  signedIn: boolean;
  /** A walk-in guest moved (D-96): the new code the guest types on the target PC, in this answer only. */
  guestCode?: string;
}

/** `wake` powers an off PC on: a PC that is on sends the Wake-on-LAN packet (`via`). */
export type PcCommandKind = 'message' | 'lock' | 'unlock' | 'reboot' | 'shutdown' | 'wake';

/** A command of one PC: the bulk ones and `resetProfile` (SHELL_CHANGES 76: never queued for an offline PC; an older agent answers `notFound`). */
export type OnePcCommandKind = Exclude<PcCommandKind, 'wake'> | 'resetProfile';

/** A PC's answer to a command; `agentOffline` — not connected (queued), `timeout` — no answer in time. */
export interface CommandAck {
  ok: boolean;
  error?: { code: string; message: string } | null;
}

/** What one PC of a bulk command did (D-65). Amounts of `ended` are minor units, a `Money` from some servers. */
export interface BulkResult {
  pcId: string;
  pcName: string | null;
  outcome: 'done' | 'queued' | 'noAnswer' | 'failed' | 'skipped';
  /** `online` — a wake to a PC that is on; `noMac` — the PC never reported its MAC; `noRelay` — no PC on to send the packet. */
  skipped: 'sessionOpen' | 'offline' | 'notFound' | 'online' | 'noMac' | 'noRelay' | null;
  /** `wake`: the PC that sent the packet (its command and its answer). */
  via?: string | null;
  ack: CommandAck | null;
  ended: {
    sessionId: string;
    user: { id: string; displayName: string; role: string } | null;
    charged: Money | number | null;
    refunded: Money | number | null;
  } | null;
}

/**
 * One command to several PCs (D-65). `includeBusy` (reboot, shutdown) ends busy PCs' sessions first — only those in
 * `sessionIds`, the ones the confirm listed: a player who sat down after it is left alone (`skipped sessionOpen`).
 */
export interface BulkInput {
  pcIds: string[];
  kind: PcCommandKind;
  text?: string;
  level?: 'info' | 'warning';
  includeBusy?: boolean;
  sessionIds?: string[];
}

export interface BulkResponse {
  batchId: string;
  results: BulkResult[];
}

/** A bulk command may wait for every PC's answer (30 s) before it answers. */
const BULK_TIMEOUT_MS = 45_000;

export const adminApi = {
  overview: (): Promise<Overview> => call<Overview>('/admin/overview'),
  /**
   * A member's seat. `minutes` stays required by the contract: 60 for a package or postpaid, which the server ignores
   * there. `prepaid: false` — postpaid (no payment with it).
   */
  openSession: (
    input: {
      pcId: string;
      userId: string;
      tariffId: string;
      minutes: number;
      prepaid?: boolean;
      payment?: SessionPayment;
      /** Time «по сумме» (D-90): the server sells the minutes this buys and ignores `minutes`. */
      amount?: number;
    },
    key?: string,
  ): Promise<SessionResult> => postMoney<SessionResult>('/admin/sessions', input, key),
  /**
   * A walk-in guest's seat (beyond the contract): the server creates the guest account with the session and answers
   * the seat's four-digit code (`guestCode`, D-96) that the guest types on that PC. Prepaid needs a payment of exactly
   * the price; the key is required (a replay answers a new code: the old one stops working).
   */
  openGuestSession: (
    input: {
      pcId: string;
      tariffId: string;
      minutes: number;
      prepaid: boolean;
      displayName?: string;
      payment?: SessionPayment;
      amount?: number;
    },
    key: string,
  ): Promise<SessionResult> => postMoney<SessionResult>('/admin/sessions/guest', input, key),
  extend: (
    input: {
      pcId: string;
      minutes: number;
      tariffId?: string;
      payment?: SessionPayment;
      amount?: number;
    },
    key?: string,
  ): Promise<SessionResult> => postMoney<SessionResult>('/admin/sessions/extend', input, key),
  end: (input: { pcId: string }): Promise<SessionResult> => postMoney<SessionResult>('/admin/sessions/end', input),
  topUp: (
    input: {
      userId: string;
      amount: number;
      method: PayMethod;
    },
    key?: string,
  ): Promise<TopUpResult> => postMoney('/admin/wallet/topup', input, key),
  /** Takes a debt to the tiyin: `amount` must equal the debt (409 `debtChanged {debt}` otherwise); no bonus. */
  settle: (input: { userId: string; amount: number; method: PayMethod }, key: string): Promise<TopUpResult> =>
    postMoney('/admin/wallet/topup', { ...input, settleDebt: true }, key),
  /**
   * Takes a desk top-up back (D-91): by its method, with the bonus it gave; `amount` books the right top-up in the same
   * step. Refused once spent (`409 topUpSpent {spendable, required}`), outside its open shift (`topUpShiftClosed`), for a
   * cashier after 15 minutes (`403 cancelWindow`) or for someone else's top-up (`403 notOwnTopUp`).
   */
  cancelTopUp: (
    input: { transactionId: string; reasonCode: TopUpCancelReason; note?: string; amount?: number },
    key: string,
  ): Promise<TopUpCancelResult> => postMoney('/admin/wallet/topup/cancel', input, key),
  /** Gives a walk-in guest's refund back in cash: `amount` must equal what is payable now (beyond the contract). */
  payout: (input: { userId: string; amount: number }, key: string): Promise<PayoutResult> =>
    postMoney('/admin/wallet/payout', { ...input, method: 'cash' }, key),
  /**
   * Writes a debt off without money (SHELL_CHANGES 90): exactly the debt (`409 debtChanged {debt}`), with a reason; the
   * owner, or a cashier with the owner's mark (`403 writeOffNotAllowed`); never during a session (`409 sessionOpen`).
   */
  writeOff: (
    input: { userId: string; amount: number; reason: string },
    key: string,
  ): Promise<{ balance: Money; writtenOff: Money; transactionId: string }> =>
    postMoney('/admin/wallet/write-off', input, key),
  /**
   * A bonus credited by hand (D-129, beyond the contract): `amount` tiyin on the bonus account (play time only), no money,
   * with a reason; `withdraw` takes it back, never below zero (`402 insufficientFunds {account: bonus}`). The owner always;
   * a cashier only with `limits.cashierManualBonus` (`403 ownerOnly`), up to `limits.cashierManualBonusLimit`
   * (`400 validation {reason: limit, limit}`), in an open shift.
   */
  manualBonus: (
    input: { userId: string; amount: number; reason: string; withdraw?: boolean },
    key: string,
  ): Promise<{ balance: Money; bonusBalance: Money; transaction: Transaction }> =>
    postMoney('/admin/wallet/bonus', input, key),
  command: (pcId: string, input: { kind: OnePcCommandKind; text?: string }): Promise<{ ack: CommandAck }> =>
    post(`/admin/pcs/${pcId}/command`, input),
  /** Name or login substring, any part of the phone digits, or the exact card; under 2 characters — recent clients. */
  lookupClients: (q: string): Promise<{ items: ClientHit[] }> =>
    call(`/admin/clients/lookup?q=${encodeURIComponent(q)}`),
  /** A bar sale (D-52); the key is required and never goes out with another body (D-70). */
  shopSale: (input: SaleInput, key: string): Promise<SaleResponse> => postMoney('/admin/shop/sales', input, key),
  /** Takes a bar sale back with a reason (D-56). */
  shopVoid: (id: string, input: { reasonCode: VoidReason; note?: string }, key: string): Promise<SaleVoidResponse> =>
    postMoney(`/admin/shop/sales/${id}/void`, input, key),
  /** «Пересадить»: the open session of `fromPcId` to `toPcId`, with its time and money (D-59). */
  moveSession: (input: MoveInput, key: string): Promise<MoveResponse> => postMoney('/admin/sessions/move', input, key),
  /**
   * «Иду»: answers the call and the older open calls of its PC; `notified` — the player got «Администратор идёт к вам»
   * (false: the PC is not connected); null — someone had answered it already, nothing was sent.
   */
  callAck: (id: string, notify = true): Promise<{ call: Call; notified: boolean | null }> =>
    post(`/admin/calls/${id}/ack`, { notify }),
  /** «Закрыть»: closes the call and the older ones of its PC. */
  callResolve: (id: string): Promise<{ call: Call }> => post(`/admin/calls/${id}/resolve`, {}),
  /** One command to several PCs, a result per PC (D-65); `includeBusy` ends busy PCs' sessions before a reboot. */
  pcCommands: (input: BulkInput, key: string): Promise<BulkResponse> =>
    postMoney('/admin/pcs/commands', input, key, BULK_TIMEOUT_MS),
};

// ---------------------------------------------------------------------------------------------------------------------
// Club configuration (routes/club.ts)
// ---------------------------------------------------------------------------------------------------------------------

export type StaffRole = 'owner' | 'cashier';
export interface StaffMember {
  id: string;
  name: string;
  role: StaffRole;
  active: boolean;
  /**
   * May sign in to their own Windows account on the club's PCs with their PIN («Вход для персонала» on the lock screen),
   * to install games, launchers and programs; always true for an owner. Absent from an older server.
   */
  pcService?: boolean;
  /** May write a debt off (SHELL_CHANGES 90); always true for an owner. Absent from an older server. */
  debtWriteOff?: boolean;
}

/** A ClubShell release published to this server (UPDATES.md §8). */
export interface UpdateRelease {
  channel: 'stable' | 'beta';
  version: string;
  publishedAt: string;
  agent: string | null;
  shell: string | null;
  notes: string;
  mandatory: boolean;
}

/** A PC and the ClubShell it runs. */
export interface UpdatePc {
  id: string;
  name: string;
  number: number;
  online: boolean;
  busy: boolean;
  agentVersion: string;
  shellVersion: string;
}

export interface UpdatesState {
  /** The club's PCs check for a new release by themselves and install it at night with nobody on them. */
  auto: boolean;
  /**
   * «Автоочистка» (D-122): the PCs delete what old ClubShell versions left behind — processes, update packages, old logs
   * (absent from an older server, which never cleans: shown as on, the PCs' own default).
   */
  autoCleanup?: boolean;
  releases: UpdateRelease[];
  pcs: UpdatePc[];
  /** «Проверить обновления» is on: the server takes new releases from GitHub itself (absent from an older server). */
  canCheck?: boolean;
  /** How the last check went. */
  check?: UpdateCheck;
}

/** The server's last look for a new ClubShell release on GitHub. */
export interface UpdateCheck {
  state: 'idle' | 'running' | 'imported' | 'upToDate' | 'failed';
  version: string | null;
  error: string | null;
  at: string | null;
}

/** What «Обновить ClubShell» did on one PC. */
export type UpdateResult = 'sent' | 'afterSession' | 'upToDate' | 'offline' | 'manual';

export interface ShiftTotals {
  topUpCash: number;
  topUpOther: number;
  /** Top-ups by payment method (absent from an older server, which has only cash / other). */
  topUpByMethod?: Record<PayMethod | 'other', number>;
  sessions: number;
  shop: number;
  refunds: number;
  bonuses: number;
  count: number;
  /** Cash put into / taken out of the drawer (beyond the contract; absent from an older server and old Z reports). */
  cashIn?: number;
  cashOut?: number;
  /** Cash given back to walk-in guests. */
  payouts?: number;
  /** Debts written off in the shift, without money (SHELL_CHANGES 90), and how many. */
  writeOffs?: number;
  writeOffCount?: number;
  /** Cash top-ups booked with the club API key: not in the drawer, so not in the expected cash. */
  apiCash?: number;
  /**
   * The bar by method, net of the voids booked in the shift (D-57); `balance` may be negative when the shift voids an
   * earlier shift's balance sale. Absent from an older server and from a Z saved before cash desk part 3.
   */
  shopByMethod?: Record<SaleMethod, number>;
  /** What the shift's voids gave back, and how many there were. */
  shopVoids?: number;
  shopVoidCount?: number;
  /** Desk top-ups taken back in the shift (D-91; already out of the top-up sums), and how many. */
  topUpCancels?: number;
  topUpCancelCount?: number;
  /** D-106: the play time the bonus account paid (inside `sessions`, never cash); absent from an older server. */
  bonusSpent?: number;
  /** D-129: the part of `bonuses` credited by hand at the desk, how many, and the bonus taken back by hand. */
  manualBonuses?: number;
  manualBonusCount?: number;
  manualBonusWithdrawn?: number;
}
export interface Shift {
  id: string;
  staffId: string;
  staffName: string;
  openedAt: string;
  closedAt: string | null;
  openingCash: number;
  closingCash: number | null;
  totals: ShiftTotals | null;
  /** What the drawer should have held at the close (the server's formula); null while open, absent from an older server. */
  expectedCash?: number | null;
  /** Who closed it. */
  closedBy?: string | null;
}

/** Cash expected in the drawer of a shift, the server's formula (D-41, D-57); for old rows without the server's figure. */
export function expectedOf(openingCash: number, x: ShiftTotals): number {
  return (
    openingCash +
    x.topUpCash -
    (x.apiCash ?? 0) +
    (x.cashIn ?? 0) -
    (x.cashOut ?? 0) -
    (x.payouts ?? 0) +
    (x.shopByMethod?.cash ?? 0)
  );
}

export type CashMoveKind = 'in' | 'out';
export type CashReason = 'change' | 'collection' | 'expenses' | 'other';

export interface CashMovement {
  id: string;
  kind: CashMoveKind;
  amount: number;
  reasonCode: CashReason;
  note: string | null;
  at: string;
  staffName: string;
}

export type OperationKind =
  | 'topUp'
  | 'debtPaid'
  | 'sessionOpen'
  | 'sessionExtend'
  | 'sessionEnd'
  | 'payout'
  | 'cashIn'
  | 'cashOut'
  | 'shiftOpen'
  | 'shiftClose'
  | 'promoRedeem'
  // Cash desk part 3 (D-68)
  | 'shopSale'
  | 'shopVoid'
  | 'sessionMove'
  // D-91: a desk top-up taken back
  | 'topUpCancel';

/** One row of the shift's operations feed: a paid open is one row with its payment merged in (D-43). */
export interface Operation {
  id: string;
  at: string;
  kind: OperationKind;
  staffName: string;
  client: { id: string; displayName: string; role: string } | null;
  pc: { id: string; name: string } | null;
  tariff: string | null;
  minutes: number | null;
  prepaid: boolean | null;
  amount: number;
  charged: number | null;
  quote: { base: number; dayPct: number; discountPct: number } | null;
  paid: { amount: number; method: string; transactionId: string | null } | null;
  /** Signed effect on the drawer (cash in +, cash out −). */
  drawer: number;
  reasonCode: string | null;
  note: string | null;
  sessionId: string | null;
  /** A seat or an extension sold a package (its time is not refunded); absent from an older server. */
  package?: boolean | null;
  /** A cash move's own id, the № of its slip (the entry's `id` is the journal's). */
  movementId?: string | null;
  /** A bar sale (of a void: the sale it took back), how it was paid and its lines as sold (cash desk part 3). */
  saleId?: string | null;
  method?: SaleMethod | null;
  lines?: { title: string; qty: number; price: number }[] | null;
  /** A bar sale taken back since, or a desk top-up taken back since (D-91). */
  voided?: boolean | null;
  /** A void: when the sale was. */
  voidOfAt?: string | null;
  /** A move: the PC the session came from (`pc` is where it went). */
  fromPc?: { id: string; name: string } | null;
  /** The owner's own operation (D-101): in no shift; `drawer` is cash the owner took or gave in person. */
  owner?: boolean | null;
}

/**
 * Money taken in the open shift (D-83; zero with no shift open): top-ups by method, and the bar's method sales net of voids (`shopByMethod`,
 * absent from an older server); `taken` is both, `taken − payouts` the headline; `shop` the goods sold either way.
 */
export interface Today {
  date: string;
  from: string;
  byMethod: Record<PayMethod | 'other', number>;
  taken: number;
  payouts: number;
  sessions: number;
  shop: number;
  shopByMethod?: Record<PayMethod, number>;
}

export interface OperationsPage {
  shift: { id: string; staffName: string; openedAt: string; closedAt: string | null; closedBy: string | null } | null;
  items: Operation[];
  next: string | null;
  today: Today;
}

/** A client of the shift report (D-116), with the login the desk searches by. */
export interface ReportClient {
  id: string;
  displayName: string;
  username: string;
  role: string;
}

/** A desk top-up of the shift (D-116): `bonus` — credited to the bonus account with it (D-106). */
export interface ReportTopUp {
  id: string;
  at: string;
  transactionId: string | null;
  client: ReportClient | null;
  amount: number;
  method: string;
  bonus: number;
  staffName: string;
  /** `session` — paid with a seat; `correction` — the right amount of a corrected top-up (D-91); `api` — the club API key. */
  purpose: 'topUp' | 'session' | 'debt' | 'correction' | 'api';
  cancelled: boolean;
  correctionOf: string | null;
}

/** Money given back in the shift (D-116); `id` is the row of `operations`. */
export interface ReportRefund {
  id: string;
  at: string;
  kind: 'session' | 'topUpCancel' | 'shopVoid' | 'payout';
  client: ReportClient | null;
  pc: string | null;
  amount: number;
  /** How: `balance` (back to the client's balance), or the payment method. */
  method: string;
  reasonCode: string | null;
  note: string | null;
  staffName: string;
  bonus: number | null;
  correctedTo: number | null;
}

/** The full report of a shift (beyond the contract, D-116: `GET /admin/shift/{id}/report`). */
export interface ShiftFullReport {
  shift: Shift;
  open: boolean;
  /** The Z saved at the close, or the live X of an open shift. */
  totals: ShiftTotals;
  expectedCash: number;
  /** Counted − expected; null while open. */
  difference: number | null;
  at: string;
  topUps: ReportTopUp[];
  refunds: ReportRefund[];
  sessions: {
    opened: number;
    extended: number;
    ended: number;
    moved: number;
    postpaid: number;
    packages: number;
    guests: number;
    members: number;
    charged: number;
    refunded: number;
    net: number;
    bonusSpent: number;
  };
  bar: {
    sales: number;
    voids: number;
    sold: number;
    voided: number;
    items: { title: string; qty: number; total: number }[];
  };
  writeOffs: {
    id: string;
    at: string;
    client: ReportClient | null;
    amount: number;
    reason: string | null;
    staffName: string;
  }[];
  /** D-129: bonuses credited (or, `withdraw`, taken back) by hand in the shift; absent from an older server. */
  manualBonuses?: {
    id: string;
    at: string;
    client: ReportClient | null;
    amount: number;
    withdraw: boolean;
    reason: string | null;
    staffName: string;
  }[];
  /**
   * The owner's own operations while the shift ran (D-101; owner only, else null); `bonuses` — bonuses by hand net of
   * those taken back (D-129).
   */
  ownerOps: { count: number; topUps: number; shop: number; payouts: number; bonuses?: number } | null;
  /** The feed of the whole shift, oldest first. */
  operations: Operation[];
}

export interface Zone {
  name: string;
  color: string;
}
export interface ClientGroup {
  id: string;
  name: string;
  discountPct: number;
  color: string;
}
export interface BonusTier {
  minAmount: number;
  bonusPct: number;
}
/**
 * The top-up promotion «x2» (D-84, beyond the contract): on, a desk top-up of at least `minAmount` gets `bonusPct` % on
 * top (100 = x2) on `days` (0 = Sunday; empty — every day), `from`–`to` club time (both null — all day; `to` < `from`
 * runs past midnight), until `until` (null — no end). The larger of it and the tier bonus is credited, not both.
 */
/** The free PCs' screensaver (D-87): after `afterMinutes` without input the PC plays `items` (none — built-in slides). */
export interface ScreensaverSettings {
  enabled: boolean;
  afterMinutes: number;
  items: { url: string; type: 'image' | 'video'; durationSec: number }[];
}
export interface TopUpPromo {
  enabled: boolean;
  bonusPct: number;
  minAmount: number;
  days: number[];
  from: string | null;
  to: string | null;
  until: string | null;
}
export interface PromoCode {
  code: string;
  kind: 'bonus' | 'discountPct';
  value: number;
  usesLeft: number | null;
  expiresAt: string | null;
  used: number;
}
export interface HappyHour {
  id: string;
  name: string;
  days: number[];
  from: string;
  to: string;
  discountPct: number;
  zones: string[];
}
export interface LoyaltyLevel {
  level: number;
  name: string;
  minSpent: number;
  discountPct: number;
}
export type RuleTrigger =
  | { kind: 'minutesLeft'; value: number }
  | { kind: 'pcIdleMinutes'; value: number }
  | { kind: 'visitCount'; value: number }
  | { kind: 'topupAtLeast'; value: number }
  | { kind: 'sessionStarted' };
export type RuleAction =
  | { kind: 'message'; text: string }
  | { kind: 'bonus'; amount: number }
  | { kind: 'lockPc' }
  | { kind: 'shutdownPc' }
  | { kind: 'notifyOwner'; text: string };
export interface AutomationRule {
  id: string;
  name: string;
  enabled: boolean;
  trigger: RuleTrigger;
  action: RuleAction;
  fired: number;
  lastFiredAt: string | null;
}
export interface Banner {
  id: string;
  title: string;
  imageUrl: string;
  from: string | null;
  to: string | null;
  enabled: boolean;
}
export type ClubEvent =
  | 'shiftClosed'
  | 'pcOffline'
  | 'bigTopup'
  | 'lowStock'
  | 'ruleFired'
  | 'sessionOpened'
  | 'suspicious'
  | 'hardware';
export interface Webhook {
  id: string;
  url: string;
  events: ClubEvent[];
  enabled: boolean;
  lastStatus: number | null;
  lastAt: string | null;
}

/** The settings document the owner edits (`GET/PATCH /admin/club`). Amounts are minor units (tiyin). */
/** `branding.pcLabel` (D-95): what the PC's label says, the large number and the screens it shows on. */
export interface PcLabelSettings {
  format: 'nameZone' | 'name' | 'number';
  large: boolean;
  lock: boolean;
  idle: boolean;
  topBar: boolean;
}

/** Where the club logo stands on a player screen (D-105); each screen allows its own (see `screenDesigner.tsx`). */
export type LogoPosition = 'topLeft' | 'topCenter' | 'topRight' | 'center' | 'bottomLeft' | 'bottomRight';
export type LogoSize = 's' | 'm' | 'l' | 'xl';

/** An owner's line per player language; empty — the shell's own line. */
export interface LookText {
  ru?: string;
  uz?: string;
  en?: string;
}

/**
 * `branding.lock` / `.idle` / `.desktop` (D-105): the player-screen designer. Every field optional, absent — today's
 * look; the flags a screen does not have are ignored.
 */
export interface ScreenLookSettings {
  logo?: { show?: boolean; position?: LogoPosition; size?: LogoSize; name?: boolean };
  /** This screen's own picture; absent — the club wallpaper (lock, desktop) or the screensaver slides (idle). */
  wallpaperUrl?: string | null;
  /** Dimming 0–80 %; absent — the screen's own. */
  dim?: number | null;
  /** Blur the picture; absent — the theme's. */
  blur?: boolean | null;
  clock?: boolean;
  language?: boolean;
  prices?: boolean;
  freeBadge?: boolean;
  title?: LookText;
  subtitle?: LookText;
  cta?: LookText;
}

export interface ClubSettings {
  branding: {
    clubName: string;
    accent: string;
    logoUrl: string | null;
    wallpaperUrl: string | null;
    /** The shell theme of the club's PCs (D-93): `default` (Obsidian), `light` (Daylight) or `neon`; absent — default. */
    theme?: 'default' | 'light' | 'neon';
    /** How the PC's name or number shows on the player screen (D-95); absent — the name and zone everywhere. */
    pcLabel?: PcLabelSettings;
    /** The player-screen designer (D-105): each screen's layout; absent — today's. */
    lock?: ScreenLookSettings;
    idle?: ScreenLookSettings;
    desktop?: ScreenLookSettings;
    /** Headings font on the PCs, one of the bundled ones; absent — Unbounded. */
    font?: 'unbounded' | 'inter' | 'mono';
    /** `#RRGGBB` tint of the plates on the lock and idle screens; absent — the theme's background. */
    tint?: string | null;
  };
  features: ShellFeatures;
  zones: Zone[];
  pricing: { weekdayPct: number[]; holidays: string[]; holidayPct: number };
  groups: ClientGroup[];
  bonusTiers: BonusTier[];
  /** Absent from an older server: the console hides the promotion. */
  topUpPromo?: TopUpPromo;
  /** The free PCs' screensaver (D-87); absent from an older server: the console hides it. */
  screensaver?: ScreensaverSettings;
  promoCodes: PromoCode[];
  happyHours: HappyHour[];
  loyalty: LoyaltyLevel[];
  /**
   * Postpaid is the desk's (a player at the kiosk buys time in advance). `guestPostpaid` (absent = on) lets the desk seat
   * guests postpaid, paid at the counter afterwards; their unpaid bills come back in `Overview.guestDebts`.
   * `guestDebtLimit` / `memberDebtLimit` (tiyin): how far a desk postpaid session may run up a bill (guests) or below
   * zero (members); `null` or 0 — no cap. The caps apply to desk sessions only.
   */
  limits: {
    minorAge: number;
    minorCurfew: string;
    guestPostpaid?: boolean;
    guestDebtLimit?: number | null;
    memberDebtLimit?: number | null;
    /** Only the owner takes cash out of the drawer (D-40). */
    cashOutOwnerOnly?: boolean;
    /** Minutes the server extends a prepaid session by when it runs out and the balance pays; 0 — off. */
    autoExtendMinutes?: number;
    /** Players create their own account on the lock screen (D-92); absent or false — off, registration at the desk. */
    selfSignup?: boolean;
    /**
     * Minutes left at which the player is warned that the time — prepaid, or what the balance still pays for — runs out
     * (D-109), whole minutes 1..120, at most 8; absent or null — 10, 7, 5. The last minute is always warned too.
     */
    warningMinutes?: number[] | null;
    /** D-108: the minors' night curfew is on (absent from an older server — on). */
    minorCurfewEnabled?: boolean;
    /** D-108: the end of the forbidden hours, `HH:mm` (absent — 06:00). */
    minorCurfewEnd?: string;
    /** D-112: the PCs' browsers (Chrome, Edge, Yandex) always private; absent — on. */
    browserIncognito?: boolean;
    /** D-127: players may open AMD's and Intel's panels too (their settings are not rolled back); absent — off. */
    gpuPanelOtherVendors?: boolean;
    /** D-129: a cashier may credit a bonus by hand at the desk; absent — no. */
    cashierManualBonus?: boolean;
    /** D-129: the cap of one cashier's manual bonus, tiyin; 0 — no cap; absent — 50 000 сум. */
    cashierManualBonusLimit?: number | null;
  };
  /** D-107: the birthday gift («День рождения» of «Автоматизация»); absent from an older server. */
  birthdayGift?: BirthdayGift;
  catalog: { order: string[]; hidden: string[]; featured: string[] };
  banners: Banner[];
  rulesText: { ru: string; uz: string; en: string };
  stock: { lowAt: number };
  automation: AutomationRule[];
  /** Threshold of the `bigTopup` event, minor units. Telegram fields an older server still sends are ignored. */
  notifications?: { bigTopupAt: number };
  webhooks: Webhook[];
  control: ControlSettings;
  /** Only from an older server; the key is read by the owner from `GET /admin/club/api-key`. */
  apiKey?: string;
  events: ClubEvent[];
}

/** Thresholds of the cashier-control rules. Money in minor units. */
export interface ControlSettings {
  earlyEndMinutes: number;
  earlyEndsPerShift: number;
  discountPct: number;
  sameClientTopups: number;
  shortfallFrom: number;
}

export type AuditAction =
  | 'shiftOpen'
  | 'shiftClose'
  | 'topUp'
  | 'sessionOpen'
  | 'sessionExtend'
  | 'sessionEnd'
  | 'promoRedeem'
  | 'clientGroup'
  | 'blacklist'
  | 'stockReceive'
  | 'stockEdit'
  | 'pcCommand'
  | 'clientPassword'
  | 'clientCard'
  // Beyond the contract enum (D-44): the Control page has their labels, the server does not send them there yet.
  | 'cashIn'
  | 'cashOut'
  | 'payout'
  | 'topUpCancel'
  // D-107: a date of birth set (`ControlReport.birthDates`, not in `log`).
  | 'clientBirthDate';

export interface AuditEntry {
  id: string;
  at: string;
  staffId: string;
  staffName: string;
  shiftId: string | null;
  action: AuditAction;
  userId: string | null;
  pcId: string | null;
  amount: number;
  detail: string;
  /** Facts of the entry; a session's `quote` is an object. */
  meta: Record<string, unknown>;
  /** The owner's own money operation (D-101): in no shift; absent from an older server. */
  owner?: boolean;
}

export type FlagKind = 'shortfall' | 'earlyEnds' | 'earlyEnd' | 'discount' | 'sameClient' | 'noShift' | 'bigCash';
export type Severity = 'high' | 'medium' | 'low';

export interface ControlFlag {
  id: string;
  kind: FlagKind;
  severity: Severity;
  at: string;
  staffId: string;
  staffName: string;
  shiftId: string | null;
  userId: string | null;
  pcId: string | null;
  amount: number;
  params: Record<string, string | number>;
}

export interface StaffSummary {
  staffId: string;
  staffName: string;
  operations: number;
  topUps: number;
  refunds: number;
  earlyEnds: number;
  discounts: number;
  shortfall: number;
  flags: Record<Severity, number>;
  /** Desk top-ups this cashier took back in the period, how many and how much (D-91; absent from an older server). */
  topUpCancels?: number;
  topUpCancelled?: number;
}

export type HealthKind = 'cpuHot' | 'gpuHot' | 'cpuTrend' | 'gpuTrend' | 'fpsDrop' | 'unstable';
export type HealthSeverity = 'high' | 'medium';
export type TicketStatus = 'open' | 'inWork' | 'resolved';

export interface HealthIssue {
  kind: HealthKind;
  severity: HealthSeverity;
  params: Record<string, number>;
}

export interface HealthTicket {
  id: string;
  pcId: string;
  pcName: string;
  kind: HealthKind;
  severity: HealthSeverity;
  params: Record<string, number>;
  status: TicketStatus;
  openedAt: string;
  updatedAt: string;
  resolvedAt: string | null;
  note: string;
  autoMaintenance: boolean;
}

export interface HealthSettings {
  cpuHotC: number;
  gpuHotC: number;
  trendC: number;
  fpsDropPct: number;
  offlinePerDay: number;
  autoMaintenance: boolean;
}

export interface PcHealth {
  id: string;
  name: string;
  zone: string;
  status: PcStatus;
  score: number;
  live: { cpu: number | null; gpu: number | null; fps: number | null };
  baseline: { cpu: number | null; gpu: number | null; fps: number | null };
  hourly: { cpu: (number | null)[]; gpu: (number | null)[]; fps: (number | null)[] };
  issues: HealthIssue[];
  ticket: HealthTicket | null;
  /** The games disk of the PC's last heartbeat (D-73); null — never reported; absent from an older server. */
  gamesVolume?: HeartbeatGamesVolume | null;
  /** The PC's link to the server over the last 24 h (D-118); absent from an older server. */
  link?: PcLink;
  /** The agent's last automatic cleanup (D-122); null — none yet or an older agent; absent from an older server. */
  cleanup?: PcCleanup | null;
}

/** D-122: what the agent's last automatic cleanup of old ClubShell versions freed, as its heartbeat carried it. */
export interface PcCleanup {
  at: string;
  freedBytes: number;
  files: number;
  processes: number;
  /** The system drive was low on space (under 5 GB): it cleaned harder. */
  lowDisk: boolean;
  freeBytes?: number | null;
}

/**
 * D-118: unplanned drops of the PC's WebSocket in the last 24 h (a server restart, a stop or reboot of the PC and the
 * hourly socket swap for a fresh token are not counted), times it went offline, and the last drop: when, who ended it
 * (`server`, `agent`, `network`), why, and the agent's own account (`down=ms;attempts=n;reason=…`).
 */
export interface PcLink {
  drops: number;
  offline: number;
  lastAt: string | null;
  lastBy: string | null;
  lastReason: string | null;
  lastAgent: string | null;
}

export interface HealthReport {
  settings: HealthSettings;
  pcs: PcHealth[];
  tickets: HealthTicket[];
}

export interface NetworkClubReport {
  id: string;
  name: string;
  city: string;
  address: string;
  /** The club this server runs (real numbers). */
  local: boolean;
  /** Played by the demo simulator, not by real Agents. */
  simulated: boolean;
  pcs: number;
  busyNow: number;
  revenueToday: number;
  revenue: number;
  sessions: number;
  avgCheck: number;
  byDay: number[];
  hourly: number[];
  repairs: number;
  signals: number;
  shift: { staffName: string; since: string } | null;
}

export interface NetworkReport {
  name: string;
  days: number;
  clubs: NetworkClubReport[];
  totals: { clubs: number; pcs: number; busyNow: number; revenue: number; revenueToday: number; sessions: number };
  players: { total: number; balance: number; multiClub: number };
}

export interface ControlReport {
  from: string;
  to: string;
  settings: ControlSettings;
  staff: StaffSummary[];
  flags: ControlFlag[];
  log: AuditEntry[];
  /** Desk top-ups taken back in the period (D-91; not in `log`), newest first; absent from an older server. */
  corrections?: AuditEntry[];
  /** D-107: dates of birth set in the period (desk changes, a player's own once), newest first; absent from an older server. */
  birthDates?: AuditEntry[];
}

export interface Client {
  id: string;
  username: string;
  displayName: string;
  role: string;
  balance: Money;
  bonus: Money;
  groupId: string | null;
  note: string;
  blacklisted: boolean;
  phone: string;
  birthYear: number | null;
  /** Club card the client signs in with; absent from an older server. */
  cardId?: string | null;
  spent: number;
  visits: number;
  level: number;
  levelName: string;
  /** D-104: required for a new account; null — an older account the desk has not set yet; absent from an older server. */
  gender?: Gender | null;
  /** D-107: `YYYY-MM-DD`, required for a new account; null — an older account without one; absent from an older server. */
  birthDate?: string | null;
  /** D-107: the age on the club's date; null — no date of birth. */
  age?: number | null;
  /** D-108: a minor by the club's `limits.minorAge`; null — no date of birth. */
  minor?: boolean | null;
}

/** A player's gender (D-104). */
export type Gender = 'male' | 'female';

/**
 * The birthday gift (D-107): `amount` (minor units) on the bonus account once per birthday year, within `windowDays` of
 * the birthday, with the message `text` on the PC (`{bonus}` — the amount; empty — the server's «С днём рождения! +N
 * бонусов»). `fired`/`lastFiredAt`: the server's count of the last 365 days, ignored on save.
 */
export interface BirthdayGift {
  enabled: boolean;
  amount: number;
  windowDays: number;
  text: string;
  fired?: number;
  lastFiredAt?: string | null;
}

export type DeviceKind = 'pc' | 'console' | 'vr' | 'other';

/** Where a PC's monitor faces on the hall plan: 0 up, 90 right, 180 down, 270 left. */
export type Rotation = 0 | 90 | 180 | 270;

export type HallObjectKind = 'wall' | 'bar' | 'entrance' | 'aisle' | 'label';

/** An object on the hall plan, `w` × `h` cells from (x, y). */
export interface HallObject {
  id: string;
  kind: HallObjectKind;
  x: number;
  y: number;
  w: number;
  h: number;
  text?: string | null;
}

/** A zone's area on the hall plan: a rectangle in the zone's colour with its name. */
export interface HallArea {
  id: string;
  zone: string;
  x: number;
  y: number;
  w: number;
  h: number;
}

/** The club's hall plan (SHELL_CHANGES 94): grid size in cells, objects and zone areas. */
export interface HallPlan {
  width: number;
  height: number;
  objects: HallObject[];
  areas: HallArea[];
}

/** Where a PC stands on the hall plan (`Seat.place`). */
export interface HallPlace {
  x: number;
  y: number;
  rotation: Rotation;
}
export interface HallPc {
  id: string;
  name: string;
  zone: string;
  number: number;
  status: Seat['pc']['status'];
  ipAddress: string;
  x: number;
  y: number;
  /** Where the monitor faces on the plan, degrees clockwise from «up» (SHELL_CHANGES 94); absent from an older server. */
  rotation?: Rotation;
  device: DeviceKind;
  /** What the Agent reported at registration and on every change since; null — no Agent has run on this seat. */
  hardware: HardwareInfo | null;
  metrics: {
    cpuPct: number;
    gpuPct: number;
    ramUsedMb: number;
    temps: { cpu?: number | null; gpu?: number | null };
    fps?: number | null;
  } | null;
  /** The games disk of the PC's last heartbeat (D-73); null — never reported; absent from an older server. */
  gamesVolume?: HeartbeatGamesVolume | null;
  /** Marked as without persistent storage: it re-registers at every boot (SHELL_CHANGES 25); absent from an older server. */
  stateless?: boolean;
  /** As on {@link Seat}: the sign-in screen, or a profile that could not be deleted (SHELL_CHANGES 76–77). */
  kioskAlert?: KioskAlert | null;
  /** D-110: false while the PC waits for the owner's approval (shown as maintenance); absent from an older server. */
  approved?: boolean;
  /**
   * D-110: the PC this one probably duplicates — the same machine registered twice (it shares a network card with it but
   * could not prove to be it): merge it into that PC or delete it. Null or absent — no hint.
   */
  duplicateOf?: string | null;
  /** D-110: the MAC its Agent reported; null — none yet. */
  macAddress?: string | null;
}

export interface AdminGame {
  id: string;
  title: string;
  coverUrl: string | null;
  installed: boolean;
  launcher: string;
  category: string[];
  hidden: boolean;
  featured: boolean;
  /** Where the game keeps a player's own settings (carried from PC to PC per player). */
  settingsPaths: string[];
  /** Steam app id (the number in the store link) or the game's code in its launcher; null for an exe game. */
  launcherAppId?: string | null;
  /** Full path of the game's .exe on the PCs; null for a launcher game. */
  exePath?: string | null;
  args?: string | null;
  description?: string;
  /** The club's own game (added or changed here): server updates of the starter catalogue leave it alone. */
  custom?: boolean;
  /** Trailer the player shell plays behind the game's art: a direct https link to an .mp4/.webm file. */
  videoUrl?: string | null;
  /** The club server's copy of the trailer and how far it got (D-97); null — none; absent from an older server. */
  trailer?: AdminTrailer | null;
  /** Zones whose PCs offer the game; empty = every zone. */
  zones?: string[];
  /** Values the agent writes under the player's HKCU before every launch (SHELL_CHANGES 82); absent from an older server. */
  registryValues?: GameRegistryValue[];
  /** Start the exe without administrator rights though its manifest asks for them (SHELL_CHANGES 96); absent from an older server. */
  runAsInvoker?: boolean;
  /** «Запускать с правами администратора»: the exe starts elevated in the player's session; absent from an older server. */
  runAsAdmin?: boolean;
  /** The game's own processes a launcher hands over to (`war3.exe`); absent from an older server. */
  gameProcessNames?: string[];
  /** The newest launch refused for want of administrator rights since the card was saved: on which PC and when. */
  elevationFailure?: { pc: string; at: string } | null;
  /**
   * D-117: the newest exit since the card was saved came within two minutes of the start (it "starts, then shows an
   * error and quits"): on which PC, when, after how many seconds, the exit code (null — unknown).
   */
  earlyExit?: { pc: string; at: string; playedSec: number; exitCode: number | null } | null;
  /** D-114: `settingsPaths` are the preset of the game (the owner never set their own); absent from an older server. */
  settingsPathsPreset?: boolean;
  /**
   * D-126: a setup known to fail (Warcraft III / iCCup: `iccupBypassed`, `iccupNotElevated`, `iccupNoGameProcess`);
   * absent from an older server or the mock.
   */
  advice?: string[];
}

/**
 * A preset of `settingsPaths` (D-114, `GET /admin/games/settings-presets`): `verified` — the place is well known; otherwise
 * to check on a club PC. `cloud` — the game also keeps settings on the player's launcher account. A preset with a
 * launcher app id applies by itself to a game the owner never set paths for.
 */
export interface SettingsPreset {
  key: string;
  title: string;
  launcher: string;
  launcherAppId: string | null;
  paths: string[];
  verified: boolean;
  cloud: boolean;
}

/** One registry value of a game: `key` under `HKCU\Software`, a `dword` (0..4294967295) or a `string`. */
export interface GameRegistryValue {
  key: string;
  name: string;
  type: 'dword' | 'string';
  value: number | string;
}

/** What the owner sets for a game of the club (`POST /admin/games`, `PUT /admin/games/{id}`). */
export interface GameInput {
  title: string;
  launcher: string;
  exePath?: string | null;
  args?: string | null;
  launcherAppId?: string | null;
  coverUrl?: string | null;
  category: string[];
  description?: string | null;
  /** https only; null — no trailer (a save replaces the game's card, so send the current one to keep it). */
  videoUrl?: string | null;
  /** Absent — the game keeps its values; empty — none. */
  registryValues?: GameRegistryValue[];
  /** «Запускать без прав администратора» (SHELL_CHANGES 96); absent — the game keeps it. */
  runAsInvoker?: boolean;
  /** «Запускать с правами администратора» (exe games only; never together with `runAsInvoker`); absent — the game keeps it. */
  runAsAdmin?: boolean;
  /** Image names of the game's real process (`war3.exe`), at most 10; absent — the game keeps them, empty — none. */
  gameProcessNames?: string[];
}

export interface PriceQuote {
  base: Money;
  dayPct: number;
  discountPct: number;
  discountReason: string | null;
  total: Money;
  /** Why the tariff cannot be sold on this PC now (its zone, its time window); null — it can (absent: older server). */
  rule?: 'tariffZone' | 'tariffTime' | null;
  /** Minutes priced: the package's own for a package. */
  minutes?: number;
}

export interface Reports {
  days: number;
  totals: {
    sessions: number;
    shop: number;
    topUps: number;
    sessionsCount: number;
    /** Debts written off in the period (not revenue, SHELL_CHANGES 90); absent from an older server. */
    writeOffs?: number;
    writeOffCount?: number;
    /** D-106: the play time the bonus account paid (inside `sessions`, no money came in) and the bonus credited. */
    bonusSpent?: number;
    bonuses?: number;
    /** D-129: the part of `bonuses` credited by hand at the desk, and the bonus taken back by hand. */
    manualBonuses?: number;
    manualBonusWithdrawn?: number;
  };
  byDay: { date: string; sessions: number; shop: number; topUps: number }[];
  /** Seat-hours per weekday (0 = Sunday) × hour. */
  heat: number[][];
  topGames: { id: string; title: string; players: number }[];
  topProducts: { title: string; qty: number; amount: number }[];
  shifts: Shift[];
}

export type TariffInput = Omit<Tariff, 'id' | 'pricePerHour' | 'packagePrice'> & {
  pricePerHour: number;
  packagePrice: number | null;
  timeWindows: TariffTimeWindow[];
};

/** `GET /admin/policy`: the club's PC policy; `custom` once the owner saved one (the server's seed no longer replaces it). */
export interface ClubPolicy {
  policy: Policy;
  custom: boolean;
}

export const clubApi = {
  login: (pin: string, clubCode?: string): Promise<{ token: string; staff: StaffMember; shift: Shift | null }> =>
    post('/admin/login', clubCode ? { pin, clubCode, deviceId: deviceId() } : { pin, deviceId: deviceId() }),
  me: (): Promise<{ staff: StaffMember; shift: Shift | null }> => call('/admin/me'),
  /** Revokes the staff token on the server; the caller drops it locally. */
  logout: (): Promise<unknown> => post('/admin/logout', {}),

  staff: (): Promise<{ items: StaffMember[] }> => call('/admin/staff'),
  addStaff: (input: {
    name: string;
    role: StaffRole;
    pin: string;
    pcService?: boolean;
    debtWriteOff?: boolean;
  }): Promise<{ id: string }> => post('/admin/staff', input),
  updateStaff: (
    id: string,
    input: Partial<{ name: string; active: boolean; pin: string; pcService: boolean; debtWriteOff: boolean }>,
  ): Promise<unknown> => patch(`/admin/staff/${id}`, input),

  /** ClubShell updates (owner only, beyond the contract). */
  updates: (): Promise<UpdatesState> => call('/admin/updates'),
  setAutoUpdate: (auto: boolean): Promise<unknown> => patch('/admin/updates', { auto }),
  setAutoCleanup: (autoCleanup: boolean): Promise<unknown> => patch('/admin/updates', { autoCleanup }),
  /** The server looks for a new release on GitHub and takes it, in the background (`check` of {@link UpdatesState}). */
  checkUpdates: (): Promise<{ started: boolean; check: UpdateCheck }> => post('/admin/updates/check', {}),
  applyUpdate: (input: {
    channel?: 'stable' | 'beta';
    pcIds?: string[];
  }): Promise<{
    channel: string;
    version: string;
    results: { pcId: string; name: string; result: UpdateResult; agentManual?: boolean }[];
  }> => post('/admin/updates/apply', input),

  /** `expectedCash` — what the open shift's drawer should hold now (absent from an older server). */
  shift: (): Promise<{ shift: Shift | null; x: ShiftTotals | null; history: Shift[]; expectedCash?: number | null }> =>
    call('/admin/shift'),
  openShift: (openingCash: number): Promise<{ shift: Shift }> => post('/admin/shift/open', { openingCash }),
  closeShift: (closingCash: number): Promise<{ shift: Shift; expectedCash: number }> =>
    postMoney('/admin/shift/close', { closingCash }),
  /** Cash put into or taken out of the drawer (beyond the contract); the key is required. */
  cashMove: (
    input: { kind: CashMoveKind; amount: number; reasonCode: CashReason; note?: string | null },
    key: string,
  ): Promise<{ movement: CashMovement; expectedCash: number }> => postMoney('/admin/shift/cash', input, key),
  /**
   * The shift's journal, newest first (the open shift by default), and today's money by method; `owner` — the owner's own
   * operations instead (D-101, owner only), which no shift has.
   */
  operations: (
    q: {
      shiftId?: string | null;
      before?: string | null;
      kinds?: OperationKind[];
      limit?: number;
      owner?: boolean;
    } = {},
  ): Promise<OperationsPage> => {
    const params = new URLSearchParams();
    if (q.owner) params.set('owner', 'true');
    else if (q.shiftId) params.set('shiftId', q.shiftId);
    if (q.before) params.set('before', q.before);
    if (q.kinds && q.kinds.length > 0) params.set('kinds', q.kinds.join(','));
    if (q.limit) params.set('limit', String(q.limit));
    const qs = params.toString();
    return call(`/admin/shift/operations${qs ? `?${qs}` : ''}`);
  },
  /** The shift's full report (D-116): the feed's access rule (a cashier the open and the last closed shift). */
  shiftReport: (shiftId: string): Promise<ShiftFullReport> =>
    call(`/admin/shift/${encodeURIComponent(shiftId)}/report`),

  settings: (): Promise<ClubSettings> => call('/admin/club'),
  saveSettings: (partial: Partial<ClubSettings>): Promise<unknown> => patch('/admin/club', partial),
  apiKey: (): Promise<{ apiKey: string }> => call('/admin/club/api-key'),
  rotateApiKey: (): Promise<{ apiKey: string }> => post('/admin/club/api-key', {}),

  tariffs: (): Promise<{ items: Tariff[] }> => call('/admin/tariffs'),
  addTariff: (t: TariffInput): Promise<{ tariff: Tariff }> => post('/admin/tariffs', t),
  saveTariff: (id: string, t: TariffInput): Promise<{ tariff: Tariff }> => put(`/admin/tariffs/${id}`, t),
  deleteTariff: (id: string): Promise<unknown> => del(`/admin/tariffs/${id}`),
  /**
   * `amount` (D-90): the most whole minutes it buys, priced (`minutes` of the answer); 409 `amountTooLow {minutes, total}`
   * when it does not reach the shortest purchase. `sessionId`: of an extension (the tariff's maximum counts its minutes).
   */
  quote: (input: {
    tariffId: string;
    pcId: string;
    minutes: number;
    userId?: string | null;
    amount?: number;
    sessionId?: string;
  }): Promise<PriceQuote> => post('/admin/quote', input),

  clients: (q = ''): Promise<{ items: Client[] }> => call(`/admin/clients?q=${encodeURIComponent(q)}`),
  /** `username` absent — the server makes a unique Latin login (D-92), returned in `client.username`. */
  addClient: (input: {
    displayName: string;
    username?: string;
    phone?: string;
    birthYear?: number | null;
    groupId?: string | null;
    password?: string;
    cardId?: string | null;
    /** D-104: required. */
    gender: Gender;
    /** D-107: required, `YYYY-MM-DD`. */
    birthDate: string;
  }): Promise<{ client: Client }> => post('/admin/clients', input),
  setClientPassword: (id: string, password: string): Promise<unknown> =>
    post(`/admin/clients/${id}/password`, { password }),
  bindCard: (id: string, cardId: string | null): Promise<{ client: Client }> =>
    post(`/admin/clients/${id}/card`, { cardId }),
  updateClient: (id: string, input: Partial<Client>): Promise<{ client: Client }> =>
    patch(`/admin/clients/${id}`, input),
  /**
   * D-94, owner only: `409 {reason: playing}` while it plays, `409 {reason: balance, balance}` with money or a debt left.
   * `writeOff` (D-102): the balance shown (minor units, a debt negative) is written off in the same step.
   */
  deleteClient: (id: string, writeOff?: number): Promise<unknown> =>
    del(`/admin/clients/${id}${writeOff ? `?writeOff=${writeOff}` : ''}`),
  clientTransactions: (id: string): Promise<{ items: Transaction[] }> => call(`/admin/clients/${id}/transactions`),
  /** `bonusBalance` (D-106): the bonus account the code went to; absent from an older server. */
  redeemPromo: (userId: string, code: string): Promise<{ balance: Money; bonusBalance?: Money }> =>
    postMoney('/admin/promo/redeem', { userId, code }),

  pcs: (): Promise<{ items: HallPc[]; zones: Zone[]; plan?: HallPlan | null }> => call('/admin/pcs'),
  /** One save for a moved group (SHELL_CHANGES 94); `409 cellTaken {pcId}` — a cell is held by another PC. */
  layoutPcs: (items: { id: string; x: number; y: number; rotation?: Rotation }[]): Promise<unknown> =>
    patch('/admin/pcs/layout', { items }),
  saveHallPlan: (plan: HallPlan): Promise<unknown> => put('/admin/pcs/plan', plan),
  clearHallPlan: (): Promise<unknown> => del('/admin/pcs/plan'),
  updatePc: (
    id: string,
    input: Partial<{
      zone: string;
      name: string;
      number: number;
      x: number;
      y: number;
      rotation: Rotation;
      device: DeviceKind;
      maintenance: boolean;
      stateless: boolean;
    }>,
  ): Promise<unknown> => patch(`/admin/pcs/${id}`, input),
  addPc: (input: {
    zone: string;
    number: number;
    device: DeviceKind;
    name?: string;
    x?: number;
    y?: number;
  }): Promise<unknown> => post('/admin/pcs', input),
  deletePc: (id: string): Promise<unknown> => del(`/admin/pcs/${id}`),
  /** D-110: `duplicate` is the same machine as `into`: `into` keeps its seat and takes the duplicate's Agent; the duplicate goes. */
  mergePc: (duplicate: string, into: string): Promise<unknown> =>
    post(`/admin/pcs/${duplicate}/merge`, { intoPcId: into }),

  /** The PC policy the club's Agents enforce (beyond the contract, SHELL_CHANGES 27). */
  policy: (): Promise<ClubPolicy> => call('/admin/policy'),
  /** Makes `policy` the club's own (the server sets `version` and `updatedAt`); the startup seed then leaves it. */
  savePolicy: (policy: Policy): Promise<ClubPolicy> => put('/admin/policy', policy),
  /** Back to the policy every club is seeded with. */
  resetPolicy: (): Promise<ClubPolicy> => del('/admin/policy'),

  products: (): Promise<{ items: Product[]; lowAt: number }> => call('/admin/products'),
  /**
   * Only the keys that changed (D-54): a `stockQty` goes with the quantity the panel read (`expectedStockQty`), so a bar
   * sale meanwhile is not overwritten (409 `stockChanged {stockQty}`).
   */
  updateProduct: (
    id: string,
    input: Partial<{
      title: string;
      price: number;
      inStock: boolean;
      stockQty: number | null;
      expectedStockQty: number | null;
    }>,
  ): Promise<unknown> => patch(`/admin/products/${id}`, input),
  /** A product the owner adds at the desk (beyond the contract, D-58); `stockQty` null — not tracked. */
  createProduct: (input: {
    title: string;
    category: string;
    price: number;
    stockQty: number | null;
    inStock?: boolean;
  }): Promise<{ product: Product }> => post('/admin/products', input),
  /** Archives a product: gone from every list; past sales keep their lines. */
  archiveProduct: (id: string): Promise<unknown> => del(`/admin/products/${id}`),
  receiveProduct: (id: string, qty: number): Promise<unknown> => postMoney(`/admin/products/${id}/receive`, { qty }),

  games: (): Promise<{ items: AdminGame[]; order: string[] }> => call('/admin/games'),
  saveGameSettingsPaths: (id: string, settingsPaths: string[]): Promise<{ settingsPaths: string[] }> =>
    patch(`/admin/games/${id}`, { settingsPaths }),
  /** Forgets the owner's paths: the game takes its preset again (none when no preset matches). */
  resetGameSettingsPaths: (id: string): Promise<{ settingsPaths: string[]; settingsPathsPreset?: boolean }> =>
    patch(`/admin/games/${id}`, { resetToPreset: true }),
  gameSettingsPresets: (): Promise<{ items: SettingsPreset[] }> => call('/admin/games/settings-presets'),
  addGame: (input: GameInput): Promise<{ game: AdminGame }> => post('/admin/games', input),
  saveGame: (id: string, input: GameInput): Promise<{ game: AdminGame }> => put(`/admin/games/${id}`, input),
  deleteGame: (id: string): Promise<unknown> => del(`/admin/games/${id}`),
  /** Takes the game's trailer off (the link and the stored copy); the server does not look for another (D-97). */
  removeGameTrailer: (id: string): Promise<unknown> => del(`/admin/games/${id}/trailer`),
  /** «Найти трейлеры»: the server looks in the Steam store for every game without a trailer (D-97). */
  findTrailers: (): Promise<{ queued: number; gameIds: string[] }> => post('/admin/games/trailers/find', {}),
  /** Zones whose PCs offer the game; an empty list offers it in every zone. */
  saveGameZones: (id: string, zones: string[]): Promise<{ zones: string[] }> =>
    put(`/admin/games/${id}/zones`, { zones }),

  reports: (days: number): Promise<Reports> => call(`/admin/reports?days=${days}`),
  network: (days: number): Promise<NetworkReport> => call(`/admin/network?days=${days}`),
  addNetworkClub: (input: { name: string; city: string; address: string; pcs: number }): Promise<unknown> =>
    post('/admin/network/clubs', input),
  health: (): Promise<HealthReport> => call('/admin/health'),
  updateTicket: (id: string, status: TicketStatus, note?: string): Promise<{ ticket: HealthTicket }> =>
    patch(`/admin/health/tickets/${id}`, { status, note: note ?? null }),
  saveHealthSettings: (settings: HealthSettings): Promise<{ settings: HealthSettings }> =>
    patch('/admin/health/settings', settings),
  control: (days: number, staffId: string | null): Promise<ControlReport> =>
    call(`/admin/control?days=${days}${staffId ? `&staffId=${encodeURIComponent(staffId)}` : ''}`),
};
