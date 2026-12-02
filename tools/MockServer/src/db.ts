/**
 * In-memory store of the mock server: typed records seeded with realistic club data, shared helpers (ids, time,
 * money, paging, validation, ETag, idempotency, auth context) and debounced persistence to `./.mock-db.json`.
 * `--reset` on the command line discards the persisted file and reseeds.
 */
import { createCipheriv, createHash, createHmac, hkdfSync, randomBytes, randomInt, randomUUID } from 'node:crypto';
import { existsSync, readFileSync, unlinkSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { lookForShell } from './look.js';
import type { FastifyReply, FastifyRequest } from 'fastify';
import {
  ERROR_CODE_HTTP_STATUS,
  SESSION_OPEN_ENDED,
  tariffPriceFor,
  type Achievement,
  type AgentServerConfig,
  type App,
  type Balance,
  type Booking,
  type ChatMessage,
  type CommandAck,
  type ErrorCode,
  type Game,
  type HardwareInfo,
  type HeartbeatAntiCheat,
  type HeartbeatGamesVolume,
  type JsonObject,
  type LauncherType,
  type LeaderboardEntry,
  type Loyalty,
  type Money,
  type Order,
  type PagedResult,
  type Pc,
  type PcMetrics,
  type Policy,
  type Product,
  type ServerCommandEnvelope,
  type ShellClub,
  type Session,
  type SessionEndReason,
  type SessionEvent,
  type SessionState,
  type Tariff,
  type TopupIntent,
  type Tournament,
  type Transaction,
  type TransactionType,
  type UpdateChannel,
  type UpdateComponent,
  type UpdateManifest,
  type User,
  type UserStats,
} from '@clubshell/contracts';

// ---------------------------------------------------------------------------------------------------------------------
// Errors
// ---------------------------------------------------------------------------------------------------------------------

/** Error that the global handler renders as the SERVER_API.md §3 envelope. */
export class ApiError extends Error {
  readonly status: number;

  constructor(
    readonly code: ErrorCode,
    message: string,
    readonly details: JsonObject | null = null,
    status?: number,
  ) {
    super(message);
    this.name = 'ApiError';
    this.status = status ?? ERROR_CODE_HTTP_STATUS[code];
  }
}

export const errors = {
  validation: (field: string, reason: string): ApiError =>
    new ApiError('validation', `Invalid ${field}: ${reason}`, { field, reason }),
  notFound: (what: string): ApiError => new ApiError('notFound', `${what} not found`, { what }),
  unauthorized: (reason: string, extra: JsonObject = {}): ApiError =>
    new ApiError('unauthorized', `Unauthorized (${reason})`, { reason, ...extra }),
  forbidden: (reason: string): ApiError => new ApiError('forbidden', `Forbidden (${reason})`, { reason }),
  conflict: (reason: string, extra: JsonObject = {}): ApiError =>
    new ApiError('conflict', `Conflict (${reason})`, { reason, ...extra }),
  policyDenied: (rule: string): ApiError => new ApiError('policyDenied', `Denied by policy rule '${rule}'`, { rule }),
  insufficientFunds: (required: Money, available: Money): ApiError =>
    new ApiError('insufficientFunds', 'Balance too low', { required, available }),
  sessionNotActive: (session: Session | null): ApiError =>
    new ApiError('sessionNotActive', 'Session is not active', session ? { session } : null),
};

// ---------------------------------------------------------------------------------------------------------------------
// Records
// ---------------------------------------------------------------------------------------------------------------------

export interface UserRecord extends User {
  password: string;
  pin: string | null;
  cardId: string | null;
  loginToken: string | null;
  bonus: Money;
  muted: boolean;
  transient: boolean;
  /** D-104: required on a new account; absent or null — an older one. */
  gender?: 'male' | 'female' | null;
}

/** D-104: the given gender, else `400 gender required` (none) or `enum` (anything else). */
export function genderOf(b: Record<string, unknown>): 'male' | 'female' {
  const g = b['gender'];
  if (g === 'male' || g === 'female') return g;
  throw errors.validation('gender', g === undefined || g === null || g === '' ? 'required' : 'enum');
}

export interface PcRecord extends Pc {
  hwid: string | null;
  x: number;
  y: number;
  /** Where the monitor faces on the plan, degrees (SHELL_CHANGES 94); absent — 0. */
  rotation?: number;
  machineName: string | null;
  macAddress: string | null;
  signingSecret: string | null;
  hardware: HardwareInfo | null;
  metrics: PcMetrics[];
  /**
   * Came through `/agents/register`: its status is derived as the server derives it ({@link settleStatus}) — offline
   * until its first heartbeat or socket. The seeded demo hall has no Agent behind it and keeps its stored status.
   */
  registered?: boolean;
  /** A registered PC has sent a heartbeat or opened its socket. */
  seen?: boolean;
  /** `offlineQueue` and `currentSessionId` of its last heartbeat (what a move onto it is checked against). */
  offlineQueue?: number;
  reportedSessionId?: string | null;
  /** `runningGames` of its last heartbeat: the game the hall map shows on the seat (D-71). */
  runningGames?: RunningGame[];
  /** `gamesVolume` of its last heartbeat: the games disk «Состояние ПК» and the hall editor show (D-73). */
  gamesVolume?: HeartbeatGamesVolume | null;
  /** Marked by the owner as a PC without persistent storage, which re-registers at every boot (SHELL_CHANGES 25). */
  stateless?: boolean;
  /** D-110: false while the PC waits for the owner's approval (it shows as `maintenance`); absent — approved. */
  approved?: boolean;
  /** D-110: the Windows MachineGuid and the physical adapters' MACs the Agent reported (its machine identity). */
  machineGuid?: string | null;
  macAddresses?: string[];
  /** D-110: the PC this one probably duplicates (shares a MAC with it, could not prove to be it): merge or delete. */
  duplicateOf?: string | null;
  /** Vanguard's and FACEIT's state in its last heartbeat: `GET /games` leaves out what this PC cannot start (D-74, SHELL_CHANGES 43). */
  antiCheat?: Pick<HeartbeatAntiCheat, 'vanguardInstalled' | 'vanguardLoaded' | 'faceitInstalled'> | null;
}

/** A game the Agent reports running (`HeartbeatRequest.runningGames[]`). */
export interface RunningGame {
  gameId: string;
  pid: number;
  startedAt: string;
}

/** A product of the club's shop; the desk creates and archives its own (D-58). */
export interface ProductRecord extends Product {
  /** `seed` (the demo catalogue) or `desk` (created by the owner at the desk). */
  source?: 'seed' | 'desk';
  /** Archived (soft delete): gone from every list, kept for the lines of past sales. */
  deletedAt?: string | null;
  deletedBy?: 'seed' | 'desk' | null;
}

/** One line of a bar sale: title and price as sold. */
export interface ShopSaleLine {
  productId: string;
  title: string;
  qty: number;
  price: number;
}

/**
 * A bar sale or its void, append-only like the server's `shop_sales` (D-52, D-56). A method sale moves no wallet; a
 * balance sale is a `purchase` row of −total (`ledgerId`), its void a +total `purchase` row.
 */
export interface ShopSaleRecord {
  /** The desk's `saleId` for a sale; made here for a void. */
  id: string;
  kind: 'sale' | 'void';
  voidOf: string | null;
  /** Null for the owner's own sale and its void (D-101): in no shift. */
  shiftId: string | null;
  /** The owner's own sale or its void (D-101): out of every shift, X/Z, drawer and cashier's feed. */
  owner?: boolean;
  staffId: string;
  staffName: string;
  userId: string | null;
  pcId: string | null;
  method: 'cash' | 'card' | 'payme' | 'click' | 'uzum' | 'balance';
  total: number;
  ledgerId: string | null;
  reasonCode: 'mistake' | 'returned' | 'defect' | 'other' | null;
  note: string | null;
  createdAt: string;
  lines: ShopSaleLine[];
}

/** A player's call to the desk (D-62): from the PC's button, the telemetry copy, or a «report a problem» text. */
export interface CallRecord {
  id: string;
  pcId: string;
  pcName: string;
  pcNumber: number;
  userId: string | null;
  userName: string | null;
  category: 'help' | 'technical' | 'order' | 'other' | 'problem';
  message: string | null;
  source: 'direct' | 'telemetry' | 'report';
  /** The PC's own time of the call: one call per (pcId, at). */
  at: string;
  receivedAt: string;
  status: 'open' | 'acked' | 'resolved';
  repeat: boolean;
  ackedAt: string | null;
  ackedBy: string | null;
  resolvedAt: string | null;
  resolvedBy: string | null;
}

export interface SessionRecord {
  id: string;
  userId: string;
  pcId: string;
  tariffId: string;
  state: SessionState;
  startedAt: string;
  isPrepaid: boolean;
  /** Seconds bought (prepaid); 0 for postpaid. */
  purchasedSec: number;
  /** Amount charged up front (prepaid) or at settlement (postpaid). */
  paidAmount: Money;
  /** Seconds consumed before the current run segment. */
  usedBeforeSec: number;
  /** Start of the current run segment; null while paused/ended. */
  runningSince: string | null;
  pausedAt: string | null;
  endedAt: string | null;
  endReason: SessionEndReason | null;
  warningsSent: number[];
  lastPushAt: number;
  /** Who opened it: the counter (`cashier`, with the staff member) or the kiosk; absent on older records (kiosk). */
  origin?: 'cashier' | 'kiosk';
  createdByStaffId?: string | null;
  /**
   * What each purchase of time paid, oldest first: a refund walks them newest first, pro rata, packages excluded (as
   * the server does). Absent on older records: one purchase of everything then.
   */
  purchases?: Purchase[];
  /** The desk moved it from PC to PC (D-59): the old PC's `/end` and `/events` then change nothing. */
  moves?: { fromPcId: string; toPcId: string; at: string; staffId: string }[];
  /** The id the PC gave a session it opened offline (`POST /sessions` `clientSessionId`), as the server keeps it. */
  clientSessionId?: string | null;
  /**
   * A walk-in guest's seat the desk opened or moved (D-96): the sha256 of the four digits the guest types on the PC.
   * The plain code is answered to the desk once and kept nowhere.
   */
  guestCodeHash?: string | null;
}

export interface Purchase {
  paid: number;
  sec: number;
  pkg: boolean;
}

export interface AgentTokenRecord {
  pcId: string;
  expiresAt: string;
}

export interface RefreshTokenRecord {
  pcId: string;
  expiresAt: string;
  used: boolean;
}

export interface UserTokenRecord {
  userId: string;
  pcId: string;
  expiresAt: string;
}

export interface QrRecord {
  token: string;
  pcId: string;
  createdAt: string;
  expiresAt: string;
  userId: string | null;
  confirmedAt: string | null;
  consumed: boolean;
}

export interface CommandRecord {
  pcId: string;
  envelope: ServerCommandEnvelope;
  ack: CommandAck | null;
  ackedAt: string | null;
}

export interface PoolAccount {
  launcher: LauncherType;
  username: string;
  password: string;
  extra: JsonObject | null;
}

export interface LeaseRecord {
  leaseId: string;
  gameId: string;
  userId: string;
  sessionId: string;
  pcId: string;
  launcher: LauncherType;
  username: string;
  createdAt: string;
  expiresAt: string;
  releasedAt: string | null;
}

export interface TopupIntentRecord extends TopupIntent {
  userId: string;
}

export interface ChatReadMarker {
  upTo: string;
  at: string;
}

export interface ChatRoomRecord {
  id: string;
  messages: ChatMessage[];
  /** Last read message id (and when) per user. */
  reads: Record<string, ChatReadMarker>;
}

export interface TournamentRecord extends Omit<Tournament, 'joined' | 'players'> {
  participants: string[];
  leaderboard: LeaderboardEntry[];
  leaderboardUpdatedAt: string;
}

export interface IdempotencyRecord {
  status: number;
  body: unknown;
  at: string;
  /** sha256 of the request body, for the routes that refuse a key reused with another body (D-70). */
  hash?: string;
}

export interface Db {
  seedVersion: number;
  configVersion: number;
  catalogVersion: string;
  policy: Policy;
  /** The owner saved the club's own policy (SHELL_CHANGES 27); a reseed leaves it alone. Absent in older files: false. */
  policyCustom?: boolean;
  pcs: PcRecord[];
  users: UserRecord[];
  games: Game[];
  /** Zones a game is offered in, by game id (SHELL_CHANGES 43); a game without an entry is offered in every zone. */
  gameZones?: Record<string, string[]>;
  apps: App[];
  tariffs: Tariff[];
  products: ProductRecord[];
  orders: Order[];
  transactions: Transaction[];
  topupIntents: TopupIntentRecord[];
  sessions: SessionRecord[];
  sessionEvents: SessionEvent[];
  chatRooms: ChatRoomRecord[];
  bookings: Booking[];
  tournaments: TournamentRecord[];
  achievements: Record<string, Achievement[]>;
  stats: Record<string, UserStats>;
  lastPlayed: Record<string, Record<string, string>>;
  updateManifests: Record<Known<UpdateChannel>, Record<Known<UpdateComponent>, UpdateManifest>>;
  agentTokens: Record<string, AgentTokenRecord>;
  refreshTokens: Record<string, RefreshTokenRecord>;
  userTokens: Record<string, UserTokenRecord>;
  qrLogins: Record<string, QrRecord>;
  commands: CommandRecord[];
  accountPool: PoolAccount[];
  leases: LeaseRecord[];
  /** Players' calls to the desk (open, acked, resolved), oldest first. */
  calls: CallRecord[];
  /** Bar sales and their voids, oldest first. */
  shopSales: ShopSaleRecord[];
  anticheatReports: JsonObject[];
  launchReports: JsonObject[];
  idempotency: Record<string, IdempotencyRecord>;
  guestCounter: number;
}

// ---------------------------------------------------------------------------------------------------------------------
// Primitive helpers
// ---------------------------------------------------------------------------------------------------------------------

export const uuid = (): string => randomUUID();
export const now = (): string => new Date().toISOString();
export const addSec = (iso: string, sec: number): string => new Date(Date.parse(iso) + sec * 1000).toISOString();
export const inSec = (sec: number): string => new Date(Date.now() + sec * 1000).toISOString();
export const secondsBetween = (fromIso: string, toMs: number): number =>
  Math.max(0, Math.floor((toMs - Date.parse(fromIso)) / 1000));

/** Deterministic UUID v4-shaped id derived from a seed name (stable across reseeds). */
export function sid(name: string): string {
  const h = createHash('sha256').update(name).digest('hex');
  const variant = ((parseInt(h[16] ?? '0', 16) & 0x3) | 0x8).toString(16);
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-4${h.slice(13, 16)}-${variant}${h.slice(17, 20)}-${h.slice(20, 32)}`;
}

export const uzs = (amount: number): Money => ({ amount, currency: 'UZS' });
export const addMoney = (a: Money, b: Money): Money => uzs(a.amount + b.amount);
export const subMoney = (a: Money, b: Money): Money => uzs(a.amount - b.amount);
export const mulMoney = (a: Money, factor: number): Money => uzs(a.amount * factor);
export const zero = (): Money => uzs(0);

export function paginate<T>(items: T[], q: { page?: string; pageSize?: string }, max = 200): PagedResult<T> {
  const page = Math.max(1, Number.parseInt(q.page ?? '1', 10) || 1);
  const pageSize = Math.min(max, Math.max(1, Number.parseInt(q.pageSize ?? '50', 10) || 50));
  return { items: items.slice((page - 1) * pageSize, page * pageSize), total: items.length, page, pageSize };
}

export function compareSemver(a: string, b: string): number {
  const pa =
    a
      .split('-')[0]
      ?.split('.')
      .map((n) => Number.parseInt(n, 10) || 0) ?? [];
  const pb =
    b
      .split('-')[0]
      ?.split('.')
      .map((n) => Number.parseInt(n, 10) || 0) ?? [];
  for (let i = 0; i < 3; i += 1) {
    const d = (pa[i] ?? 0) - (pb[i] ?? 0);
    if (d !== 0) return d;
  }
  return 0;
}

export const sha256Hex = (data: string | Buffer): string => createHash('sha256').update(data).digest('hex');

/** A fresh four-digit code for a desk guest's seat (D-96), from the crypto generator, as the server. */
export const newGuestCode = (): string => String(randomInt(0, 10_000)).padStart(4, '0');

/** Gives a desk guest's seat a new code (D-96): only its sha256 is kept; the plain code is answered once. */
export function setGuestCode(rec: SessionRecord): string {
  const code = newGuestCode();
  rec.guestCodeHash = sha256Hex(code);
  return code;
}

/**
 * The replay of a desk guest's seat (`idempotent`'s `replayed`): the stored answer has no code, so the seat gets a new
 * one (the first answer was lost, the cashier never saw it) and the answer carries that; the old code stops working, as
 * on the server. A seat that ended meanwhile, or a member's, is answered as stored.
 */
export function replayGuestCode(stored: unknown): unknown {
  const body = stored as { session?: { id?: string } } | null;
  const rec = body?.session?.id ? findSession(body.session.id) : undefined;
  if (!rec || rec.state === 'ended' || !rec.guestCodeHash) return stored;
  const code = setGuestCode(rec);
  markDirty();
  return { ...(stored as Record<string, unknown>), guestCode: code };
}
export const hmacHex = (key: Buffer, message: string): string =>
  createHmac('sha256', key).update(message).digest('hex');

/** AES-256-GCM encryption of an account-pool secret with the per-agent key (HKDF-SHA256(signingSecret, "account-pool")). */
export function encryptPoolSecret(signingSecretBase64: string, plaintext: string): string {
  const key = Buffer.from(
    hkdfSync('sha256', Buffer.from(signingSecretBase64, 'base64'), Buffer.alloc(0), 'account-pool', 32),
  );
  const nonce = randomBytes(12);
  const cipher = createCipheriv('aes-256-gcm', key, nonce);
  const body = Buffer.concat([cipher.update(plaintext, 'utf8'), cipher.final()]);
  return Buffer.concat([nonce, body, cipher.getAuthTag()]).toString('base64');
}

/** Compact HS256 JWT (the Agent only reads `expiresAt`; the token is looked up as opaque). */
export function makeJwt(claims: JsonObject): string {
  const b64 = (v: unknown): string => Buffer.from(JSON.stringify(v)).toString('base64url');
  const head = `${b64({ alg: 'HS256', typ: 'JWT' })}.${b64(claims)}`;
  return `${head}.${createHmac('sha256', 'mock-server-key').update(head).digest('base64url')}`;
}

// ---------------------------------------------------------------------------------------------------------------------
// Validation helpers (throw `validation` errors)
// ---------------------------------------------------------------------------------------------------------------------

export const isObject = (v: unknown): v is JsonObject => typeof v === 'object' && v !== null && !Array.isArray(v);

export function body(req: FastifyRequest): JsonObject {
  if (!isObject(req.body)) throw errors.validation('body', 'required');
  return req.body;
}

export function str(o: JsonObject, key: string, max = 4096): string {
  const v = o[key];
  if (typeof v !== 'string' || v.length === 0) throw errors.validation(key, 'required');
  if (v.length > max) throw errors.validation(key, 'max');
  return v;
}

export function optStr(o: JsonObject, key: string, max = 4096): string | null {
  const v = o[key];
  if (v === undefined || v === null) return null;
  if (typeof v !== 'string') throw errors.validation(key, 'format');
  if (v.length > max) throw errors.validation(key, 'max');
  return v;
}

export function int(o: JsonObject, key: string, min = Number.MIN_SAFE_INTEGER, max = Number.MAX_SAFE_INTEGER): number {
  const v = o[key];
  if (typeof v !== 'number' || !Number.isInteger(v)) throw errors.validation(key, 'required');
  if (v < min) throw errors.validation(key, 'min');
  if (v > max) throw errors.validation(key, 'max');
  return v;
}

export function optInt(o: JsonObject, key: string, min?: number, max?: number): number | null {
  return o[key] === undefined || o[key] === null ? null : int(o, key, min, max);
}

export function bool(o: JsonObject, key: string): boolean {
  const v = o[key];
  if (typeof v !== 'boolean') throw errors.validation(key, 'required');
  return v;
}

export function optBool(o: JsonObject, key: string): boolean | null {
  const v = o[key];
  if (v === undefined || v === null) return null;
  if (typeof v !== 'boolean') throw errors.validation(key, 'format');
  return v;
}

/** An enum's wire values without the read-side `unknown` sentinel, which the mock never accepts or stores. */
export type Known<T extends string> = Exclude<T, 'unknown'>;

/** `Object.values(e)` minus `unknown`, for request validation lists. */
export function knownValues<T extends string>(e: Readonly<Record<string, T>>): Known<T>[] {
  return Object.values(e).filter((v): v is Known<T> => v !== 'unknown');
}

export function oneOf<T extends string>(o: JsonObject, key: string, values: readonly T[]): T {
  const v = o[key];
  if (typeof v !== 'string' || !(values as readonly string[]).includes(v)) throw errors.validation(key, 'enum');
  return v as T;
}

/** Like {@link oneOf}, but a missing value is `required` and a wrong one `enum` (the server's reasons). */
export function enumOf<T extends string>(o: JsonObject, key: string, values: readonly T[]): T {
  const v = o[key];
  if (v === undefined || v === null || v === '') throw errors.validation(key, 'required');
  if (typeof v !== 'string' || !(values as readonly string[]).includes(v)) throw errors.validation(key, 'enum');
  return v as T;
}

export function optOneOf<T extends string>(o: JsonObject, key: string, values: readonly T[]): T | null {
  return o[key] === undefined || o[key] === null ? null : oneOf(o, key, values);
}

export function obj(o: JsonObject, key: string): JsonObject {
  const v = o[key];
  if (!isObject(v)) throw errors.validation(key, 'required');
  return v;
}

export function optObj(o: JsonObject, key: string): JsonObject | null {
  return o[key] === undefined || o[key] === null ? null : obj(o, key);
}

export function arr(o: JsonObject, key: string, max = 1000): unknown[] {
  const v = o[key];
  if (!Array.isArray(v)) throw errors.validation(key, 'required');
  if (v.length > max) throw errors.validation(key, 'max');
  return v;
}

export function moneyOf(o: JsonObject, key: string): Money {
  const m = obj(o, key);
  const amount = int(m, 'amount', 0);
  const currency = typeof m['currency'] === 'string' ? m['currency'] : 'UZS';
  if (currency !== 'UZS') throw errors.validation(`${key}.currency`, 'unsupported');
  return uzs(amount);
}

export function isoDate(o: JsonObject, key: string): string {
  const v = str(o, key, 64);
  if (Number.isNaN(Date.parse(v))) throw errors.validation(key, 'format');
  return new Date(v).toISOString();
}

// ---------------------------------------------------------------------------------------------------------------------
// Request context, auth, ETag, idempotency
// ---------------------------------------------------------------------------------------------------------------------

export interface AuthContext {
  pc: PcRecord | null;
  user: UserRecord | null;
  /** Why the user token was rejected, when one was sent. */
  userTokenProblem: string | null;
}

declare module 'fastify' {
  interface FastifyRequest {
    auth: AuthContext;
    rawBody: string;
    traceId: string;
  }
}

export function requireAgent(req: FastifyRequest, pcId?: string): PcRecord {
  const pc = req.auth.pc;
  if (!pc) throw errors.unauthorized('missing');
  if (pcId !== undefined && pcId !== pc.id) throw errors.forbidden('pcMismatch');
  return pc;
}

export function requireUser(req: FastifyRequest, userId?: string): { pc: PcRecord; user: UserRecord } {
  const pc = requireAgent(req);
  const user = req.auth.user;
  if (!user)
    throw errors.unauthorized('userToken', req.auth.userTokenProblem ? { problem: req.auth.userTokenProblem } : {});
  if (userId !== undefined && userId !== user.id) throw errors.forbidden('notOwner');
  return { pc, user };
}

/** Optional user context (endpoints where `X-User-Token` only enriches the response). */
export function optionalUser(req: FastifyRequest): UserRecord | null {
  return req.auth.user;
}

/** Sends `body` with an ETag computed over `key ?? body`; replies 304 when `If-None-Match` matches. */
export function sendCached(req: FastifyRequest, reply: FastifyReply, payload: unknown, key?: unknown): FastifyReply {
  const tag = `"${createHash('sha1')
    .update(JSON.stringify(key ?? payload))
    .digest('hex')}"`;
  reply.header('ETag', tag);
  reply.header('Cache-Control', 'private, must-revalidate');
  const sent = req.headers['if-none-match'];
  const list: string[] = Array.isArray(sent) ? sent : sent ? [sent] : [];
  const tags = list.flatMap((h) => h.split(',').map((t) => t.trim()));
  if (tags.includes(tag) || tags.includes(`W/${tag}`)) return reply.code(304).send();
  return reply.send(payload);
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * Replays the stored response when the request carries an `Idempotency-Key` seen in the last 24 h (scoped by
 * method+path), otherwise runs `run` and stores its result. Errors are not stored, so a retry re-executes.
 * `keyRequired` (the money routes beyond the contract: a guest's seat, a payout, a cash move) refuses a request without
 * a key (400 `Idempotency-Key` / `required`) or with one that is not a UUID (`format`), as the server does.
 * `strictBody` (the bar, a void, a move, bulk commands — D-70): a known key sent with another body is 409 `conflict` /
 * `idempotencyKeyReused` and replays nothing. `run` may give a `stored` body for replays other than the one it answers
 * (bulk commands replay their results before the acks).
 */
export async function idempotent(
  req: FastifyRequest,
  reply: FastifyReply,
  run: () => Promise<{ status: number; body: unknown; stored?: unknown }>,
  options: { keyRequired?: boolean; strictBody?: boolean; replayed?: (stored: unknown) => unknown } = {},
): Promise<unknown> {
  const header = req.headers['idempotency-key'];
  if (options.keyRequired) {
    if (typeof header !== 'string' || header.length === 0) throw errors.validation('Idempotency-Key', 'required');
    if (!UUID.test(header)) throw errors.validation('Idempotency-Key', 'format');
  }
  const key = typeof header === 'string' && header.length > 0 ? `${req.method} ${req.url} ${header}` : null;
  const hash = sha256Hex(JSON.stringify(req.body ?? null));
  if (key) {
    const hit = db.idempotency[key];
    if (hit && Date.now() - Date.parse(hit.at) < 24 * 3600 * 1000) {
      if (options.strictBody && hit.hash !== undefined && hit.hash !== hash)
        throw errors.conflict('idempotencyKeyReused');
      reply.header('Idempotent-Replayed', 'true');
      return reply.code(hit.status).send(options.replayed ? options.replayed(hit.body) : hit.body);
    }
  }
  const result = await run();
  if (key) {
    db.idempotency[key] = {
      status: result.status,
      body: result.stored === undefined ? result.body : result.stored,
      at: now(),
      hash,
    };
    markDirty();
  }
  return reply.code(result.status).send(result.body);
}

// ---------------------------------------------------------------------------------------------------------------------
// Domain helpers
// ---------------------------------------------------------------------------------------------------------------------

export function findUser(id: string): UserRecord | undefined {
  return db.users.find((u) => u.id === id);
}

export function findPc(id: string): PcRecord | undefined {
  return db.pcs.find((p) => p.id === id);
}

export function findTariff(id: string): Tariff | undefined {
  return db.tariffs.find((t) => t.id === id);
}

export function findGame(id: string): Game | undefined {
  return db.games.find((g) => g.id === id);
}

export function findSession(id: string): SessionRecord | undefined {
  return db.sessions.find((s) => s.id === id);
}

export function openSessionForPc(pcId: string): SessionRecord | undefined {
  return db.sessions.find((s) => s.pcId === pcId && s.state !== 'ended' && s.state !== 'idle');
}

export function openSessionForUser(userId: string): SessionRecord | undefined {
  return db.sessions.find((s) => s.userId === userId && s.state !== 'ended' && s.state !== 'idle');
}

/**
 * A PC's status after a change (a seat, an end, a heartbeat, back from maintenance), as the server derives it
 * (PcRepository.Status): maintenance stays; a registered PC not heard from yet is offline whatever it holds; else locked
 * or busy by its open session, else free. The seeded demo hall (no Agent behind it) is busy or free by its session.
 */
export function settleStatus(pc: PcRecord): PcRecord['status'] {
  if (pc.status === 'maintenance') return pc.status;
  const open = openSessionForPc(pc.id);
  if (pc.registered && !pc.seen) pc.status = 'offline';
  else if (open) pc.status = pc.registered && open.state === 'locked' ? 'locked' : 'busy';
  else pc.status = 'free';
  pc.currentSessionId = open?.id ?? null;
  return pc.status;
}

/** True when the desk moved `s` off `pcId` (D-61): that PC's `/end` and `/events` then change nothing. */
export function movedOff(s: SessionRecord, pcId: string): boolean {
  return s.pcId !== pcId && (s.moves ?? []).some((m) => m.fromPcId === pcId);
}

/** What the PC a session was moved off is told (D-61): the same id, ended there at the move, nothing charged. */
export function endedView(s: SessionRecord, pcId: string): Session {
  const move = [...(s.moves ?? [])].reverse().find((m) => m.fromPcId === pcId);
  const at = move?.at ?? now();
  return {
    ...viewSession(s),
    pcId,
    state: 'ended',
    endsAt: at,
    pausedAt: null,
    secondsLeft: 0,
    cost: uzs(0),
  };
}

/** Public `User` view (strips credentials and internal fields). */
export function publicUser(u: UserRecord): User {
  return {
    id: u.id,
    username: u.username,
    displayName: u.displayName,
    avatarUrl: u.avatarUrl ?? null,
    role: u.role,
    balance: u.balance,
    loyaltyLevel: u.loyaltyLevel,
    loyaltyPoints: u.loyaltyPoints,
    createdAt: u.createdAt,
    lastSeenAt: u.lastSeenAt ?? null,
    locale: u.locale,
    flags: u.flags,
    // D-106: the bonus account, play time only (beyond the contract).
    bonus: u.bonus,
    // D-107: the date of birth (beyond the contract); null — not given yet, the Shell asks for it.
    birthDate: u.birthDate ?? null,
  };
}

/** Public `Pc` view; `hwid` only for the caller's own PC. */
/** D-110: a MAC as the server keeps it (lower case, colons); null when it is not six bytes. */
export function normalMac(mac: string | null | undefined): string | null {
  const hex = (mac ?? '').replace(/[^0-9a-f]/gi, '').toLowerCase();
  if (hex.length !== 12 || /^0+$/.test(hex) || /^f+$/.test(hex)) return null;
  return (hex.match(/../g) ?? []).join(':');
}

/** D-110: the MACs that name a PC: its primary one and its reported list. */
export function macsOf(p: Pick<PcRecord, 'macAddress' | 'macAddresses'>): string[] {
  return [...new Set([p.macAddress, ...(p.macAddresses ?? [])].map(normalMac).filter((m): m is string => m !== null))];
}

/** D-110: as the server's generated name of a seat (`PC-07`). */
export function generatedName(number: number): string {
  return `PC-${String(number).padStart(2, '0')}`;
}

/**
 * D-110 (M0032): no two PCs with one number or one name (any case), a pending one included — `400 number|name taken`, as
 * the server's PATCH/POST answer (the contract declares no 409 there).
 */
export function ensureSeatFree(number: number | null, name: string | null, exceptId?: string): void {
  if (number !== null && db.pcs.some((p) => p.id !== exceptId && p.number === number))
    throw errors.validation('number', 'taken');
  if (name !== null && db.pcs.some((p) => p.id !== exceptId && p.name.toLowerCase() === name.toLowerCase()))
    throw errors.validation('name', 'taken');
}

/** D-110: a number no PC holds whose generated name no PC carries: `wanted` when free, else the next above the highest. */
export function freeNumber(wanted: number | null): number {
  const free = (n: number): boolean =>
    !db.pcs.some((p) => p.number === n || p.name.toLowerCase() === generatedName(n).toLowerCase());
  if (wanted !== null && free(wanted)) return wanted;
  let n = Math.max(0, ...db.pcs.map((p) => p.number)) + 1;
  while (!free(n)) n++;
  return n;
}

export function publicPc(p: PcRecord, own = false): Pc {
  return {
    id: p.id,
    name: p.name,
    zone: p.zone,
    number: p.number,
    hwid: own ? p.hwid : null,
    ipAddress: p.ipAddress,
    status: p.status,
    currentSessionId: p.currentSessionId ?? null,
    agentVersion: p.agentVersion,
    shellVersion: p.shellVersion,
    lastHeartbeatAt: p.lastHeartbeatAt,
  };
}

export function balanceOf(u: UserRecord): Balance {
  return { userId: u.id, amount: u.balance, bonus: u.bonus, currency: 'UZS', updatedAt: now() };
}

/** What `user` can spend on play time (D-106): the main balance plus the bonus account. */
export function timeFunds(user: UserRecord): number {
  return user.balance.amount + Math.max(0, user.bonus.amount);
}

/** Which account a ledger entry moves (D-106): `auto` — by its type, as the server's ledger. */
export type LedgerAccount = 'auto' | 'main' | 'bonus';

/** What session `ref` took from the bonus account and has not given back yet (its bonus charges less bonus refunds). */
export function bonusTaken(ref: string): number {
  const net = db.transactions
    .filter((t) => t.ref === ref && t.bonus === true && (t.type === 'charge' || t.type === 'refund'))
    .reduce((a, t) => a + t.amount.amount, 0);
  return Math.max(0, -net);
}

/**
 * Applies a signed ledger entry and records it, as the server's ledger does (D-106): a `bonus` entry moves the bonus
 * account; a `charge` (play time, the only thing bonus money buys) takes the bonus first and the main balance for the rest
 * (two rows, the bonus one marked `bonus` and described «· бонусы»); a `refund` of a session's time (`ref` = the session)
 * gives the bonus back first, up to what the session took from it. Everything else moves the main balance only; the bonus
 * never goes below zero. Returns the main row (or the only one).
 */
export function applyTransaction(
  user: UserRecord,
  type: TransactionType,
  amount: Money,
  description: string,
  ref: string | null,
  account: LedgerAccount = 'auto',
): Transaction {
  const a = amount.amount;
  const fromBonus =
    account === 'bonus'
      ? a
      : account === 'main'
        ? 0
        : type === 'bonus'
          ? a
          : type === 'charge' && a < 0
            ? -Math.min(Math.max(0, user.bonus.amount), -a)
            : type === 'refund' && a > 0 && ref !== null
              ? Math.min(a, bonusTaken(ref))
              : 0;
  const fromMain = a - fromBonus;
  const at = now();
  let main: Transaction | null = null;
  let bonus: Transaction | null = null;
  if (fromBonus !== 0) {
    user.bonus = uzs(Math.max(0, user.bonus.amount + fromBonus));
    bonus = {
      id: uuid(),
      userId: user.id,
      type,
      amount: uzs(fromBonus),
      balanceAfter: user.bonus,
      description: type === 'charge' || type === 'refund' ? `${description} · бонусы` : description,
      createdAt: at,
      ref,
      bonus: true,
    };
    db.transactions.unshift(bonus);
  }
  if (fromMain !== 0 || fromBonus === 0) {
    user.balance = addMoney(user.balance, uzs(fromMain));
    main = {
      id: uuid(),
      userId: user.id,
      type,
      amount: uzs(fromMain),
      balanceAfter: user.balance,
      description,
      createdAt: at,
      ref,
    };
    db.transactions.unshift(main);
  }
  markDirty();
  return (main ?? bonus)!;
}

/** Wall-clock view of a session record. */
export function viewSession(s: SessionRecord, nowMs = Date.now()): Session {
  const running = s.runningSince !== null && (s.state === 'active' || s.state === 'locked' || s.state === 'ending');
  const used = s.usedBeforeSec + (running && s.runningSince ? secondsBetween(s.runningSince, nowMs) : 0);
  const left = s.isPrepaid ? Math.max(0, s.purchasedSec - used) : SESSION_OPEN_ENDED;
  let endsAt: string | null = null;
  if (s.state === 'ended') endsAt = s.endedAt;
  else if (s.isPrepaid) endsAt = new Date(nowMs + left * 1000).toISOString();
  const tariff = findTariff(s.tariffId);
  const cost =
    s.isPrepaid || s.state === 'ended' || !tariff ? s.paidAmount : tariffPriceFor(tariff, Math.ceil(used / 60));
  return {
    id: s.id,
    userId: s.userId,
    pcId: s.pcId,
    state: s.state,
    startedAt: s.startedAt,
    endsAt,
    pausedAt: s.pausedAt,
    tariffId: s.tariffId,
    secondsLeft: s.state === 'ended' ? 0 : left,
    secondsUsed: used,
    cost,
    isPrepaid: s.isPrepaid,
    warningsSent: s.warningsSent,
    ...(s.guestCodeHash ? { guestCode: true } : {}),
  };
}

/** The slice of `db.club` the kiosk sees, read without importing the club module (it imports this one). */
interface ClubForShell {
  features?: Record<string, boolean>;
  branding?: {
    clubName: string;
    accent: string;
    logoUrl: string | null;
    wallpaperUrl: string | null;
    theme?: string;
  } & Record<string, unknown>;
  banners?: { id: string; title: string; imageUrl: string; from: string | null; to: string | null; enabled: boolean }[];
  rulesText?: { ru: string; uz: string; en: string };
  screensaver?: {
    enabled: boolean;
    afterMinutes: number;
    items: { url: string; type: 'image' | 'video'; durationSec: number }[];
  };
  limits?: {
    selfSignup?: boolean;
    warningMinutes?: number[] | null;
    browserIncognito?: boolean;
    gpuPanelOtherVendors?: boolean;
  };
}

/** The low-time marks without the owner's choice (D-109). */
export const DEFAULT_WARNING_MINUTES = [10, 7, 5];

/**
 * `session.warningMinutes` of the PCs' config, as the server sends it (`ClubPricing.WarningMinutesOf`): the owner's
 * marks, descending, distinct, 2..120 (the agent adds the last minute itself); unset — the default.
 */
export function warningMinutesOf(marks: unknown): number[] {
  if (!Array.isArray(marks) || marks.some((m) => typeof m !== 'number' || !Number.isInteger(m))) {
    return [...DEFAULT_WARNING_MINUTES];
  }
  return [...new Set(marks as number[])].filter((m) => m > 1 && m <= 120).sort((a, b) => b - a);
}

function clubDoc(): ClubForShell | null {
  return (db as unknown as { club?: ClubForShell }).club ?? null;
}

/** Player-facing features set in the admin console. */
function clubFeatures(): Record<string, boolean> | null {
  return clubDoc()?.features ?? null;
}

/** Branding, banners live right now and rules, as pushed into `shell.json → club`. */
function clubForShell(): ShellClub | null {
  const c = clubDoc();
  if (!c?.branding) return null;
  const nowMs = Date.now();
  const live = (c.banners ?? []).filter(
    (b) =>
      b.enabled &&
      b.imageUrl.trim() !== '' &&
      (!b.from || Date.parse(b.from) <= nowMs) &&
      (!b.to || Date.parse(b.to) + 86_400_000 > nowMs),
  );
  return {
    name: c.branding.clubName || null,
    accent: c.branding.accent || null,
    logoUrl: c.branding.logoUrl,
    wallpaperUrl: c.branding.wallpaperUrl,
    // The owner's player-screen designer (D-105); none — today's screens.
    look: lookForShell(c.branding),
    banners: live.map((b) => ({ id: b.id, title: b.title, imageUrl: b.imageUrl })),
    rules: c.rulesText ?? null,
    selfSignup: c.limits?.selfSignup === true,
    // Only once the owner saved one (D-87), as the server.
    ...(c.screensaver
      ? {
          screensaver: {
            enabled: c.screensaver.enabled,
            afterSec: c.screensaver.afterMinutes * 60,
            items: c.screensaver.items,
          },
        }
      : {}),
  };
}

export function agentConfigFor(pc: PcRecord): AgentServerConfig {
  return {
    version: db.configVersion,
    pcName: pc.name,
    zone: pc.zone,
    number: pc.number,
    session: { warningMinutes: warningMinutesOf(clubDoc()?.limits?.warningMinutes), heartbeatSec: 30, graceSec: 60 },
    offline: { allowNewSessions: true, maxOfflineMinutes: 240 },
    games: {
      accountPool: { enabled: true, leaseTtlSec: 14400, releaseOnExit: true },
      cloudSave: { enabled: true, maxMb: 512 },
      // D-112: as the server (AgentConfig.GamesOf), beyond the contract.
      browser: { incognito: clubDoc()?.limits?.browserIncognito !== false },
      // D-127: as the server, beyond the contract: AMD's and Intel's panels for players.
      gpuPanel: { otherVendorsForPlayers: clubDoc()?.limits?.gpuPanelOtherVendors === true },
    },
    storage: null,
    updates: { channel: 'stable', checkIntervalSec: 3600, applyWindow: { from: '04:00', to: '07:00' } },
    telemetry: { metricsIntervalSec: 5, uploadIntervalSec: 60 },
    remoteAdmin: { allowScreenCapture: true, allowRemoteInput: true, showIndicator: true },
    shell: {
      locale: 'ru',
      // The owner's choice (D-93) when made, else the demo's own split.
      theme: clubDoc()?.branding?.theme ?? (pc.zone === 'VIP' ? 'neon' : 'default'),
      // The owner's switches from the admin console (`db.club.features`) win over the defaults.
      features: {
        shop: clubFeatures()?.shop ?? true,
        chat: clubFeatures()?.chat ?? true,
        booking: clubFeatures()?.booking ?? true,
        tournaments: clubFeatures()?.tournaments ?? true,
        profile: clubFeatures()?.profile ?? true,
        topup: clubFeatures()?.topup ?? true,
        apps: clubFeatures()?.apps ?? true,
        callAdmin: clubFeatures()?.callAdmin ?? true,
        // D-127: as the server, players may open the video card panel unless the owner turned it off.
        gpuPanel: clubFeatures()?.gpuPanel !== false,
        ads: pc.zone !== 'VIP',
      },
      club: clubForShell(),
      ads: { enabled: pc.zone !== 'VIP', intervalSec: 900 },
      idle: { timeoutSec: 300 },
    },
    themes: [],
    wsUrl: null,
  };
}

export function createAgentTokens(pc: PcRecord): { accessToken: string; refreshToken: string; expiresAt: string } {
  const expiresAt = inSec(3600);
  const accessToken = makeJwt({
    sub: pc.id,
    club: sid('club:demo'),
    hwid: pc.hwid,
    role: 'agent',
    iat: Math.floor(Date.now() / 1000),
    exp: Math.floor(Date.parse(expiresAt) / 1000),
    jti: uuid(),
  });
  const refreshToken = `rt_${randomBytes(24).toString('base64url')}`;
  db.agentTokens[accessToken] = { pcId: pc.id, expiresAt };
  db.refreshTokens[refreshToken] = { pcId: pc.id, expiresAt: inSec(30 * 24 * 3600), used: false };
  markDirty();
  return { accessToken, refreshToken, expiresAt };
}

export function createUserToken(
  user: UserRecord,
  pcId: string,
): { accessToken: string; refreshToken: string; expiresAt: string } {
  // One user binding per PC: drop older tokens bound to this PC.
  for (const [token, rec] of Object.entries(db.userTokens)) {
    if (rec.pcId === pcId) delete db.userTokens[token];
  }
  const expiresAt = inSec(12 * 3600);
  const accessToken = `ut_${randomBytes(24).toString('base64url')}`;
  db.userTokens[accessToken] = { userId: user.id, pcId, expiresAt };
  user.lastSeenAt = now();
  markDirty();
  return { accessToken, refreshToken: `ur_${randomBytes(24).toString('base64url')}`, expiresAt };
}

export function resolveAgentToken(token: string): { pc: PcRecord | null; problem: string | null } {
  const rec = db.agentTokens[token];
  if (!rec) return { pc: null, problem: 'invalid' };
  if (Date.parse(rec.expiresAt) <= Date.now()) return { pc: null, problem: 'expired' };
  const pc = findPc(rec.pcId);
  return pc ? { pc, problem: null } : { pc: null, problem: 'revoked' };
}

export function resolveUserToken(token: string, pcId: string): { user: UserRecord | null; problem: string | null } {
  const rec = db.userTokens[token];
  if (!rec) return { user: null, problem: 'invalid' };
  if (Date.parse(rec.expiresAt) <= Date.now()) return { user: null, problem: 'expired' };
  if (rec.pcId !== pcId) return { user: null, problem: 'boundElsewhere' };
  const user = findUser(rec.userId);
  return user ? { user, problem: null } : { user: null, problem: 'revoked' };
}

/** PCs a user is currently bound to (targets of user-scoped pushes). */
export function pcIdsForUser(userId: string): string[] {
  return Object.values(db.userTokens)
    .filter((t) => t.userId === userId && Date.parse(t.expiresAt) > Date.now())
    .map((t) => t.pcId);
}

export function revokeUserTokens(userId: string, pcId?: string): void {
  for (const [token, rec] of Object.entries(db.userTokens)) {
    if (rec.userId === userId && (pcId === undefined || rec.pcId === pcId)) delete db.userTokens[token];
  }
  markDirty();
}

/** True when `userId` holds a live sign-in on `pcId` (the seat's `signedIn`). */
export function signedInOn(userId: string, pcId: string): boolean {
  const t = Date.now();
  return Object.values(db.userTokens).some(
    (x) => x.userId === userId && x.pcId === pcId && Date.parse(x.expiresAt) > t,
  );
}

/** Every user other than `userId` signed in on `pcId`. */
export function othersSignedInOn(pcId: string, userId: string): string[] {
  return [
    ...new Set(
      Object.values(db.userTokens)
        .filter((x) => x.pcId === pcId && x.userId !== userId)
        .map((x) => x.userId),
    ),
  ];
}

/** The purchases of a session for its refund: the record's own, or one purchase of everything on an older record. */
export function purchasesOf(s: SessionRecord): Purchase[] {
  if (s.purchases) return s.purchases;
  return s.purchasedSec > 0
    ? [{ paid: s.paidAmount.amount, sec: s.purchasedSec, pkg: findTariff(s.tariffId)?.isPackage ?? false }]
    : [];
}

/** Records one more purchase of time on a session (before its totals grow). */
export function addPurchase(s: SessionRecord, p: Purchase): void {
  s.purchases = [...purchasesOf(s), p];
}

export function viewTournament(t: TournamentRecord, userId: string | null): Tournament {
  return {
    id: t.id,
    title: t.title,
    gameId: t.gameId,
    startsAt: t.startsAt,
    state: t.state,
    prizePool: t.prizePool,
    maxPlayers: t.maxPlayers,
    players: t.participants.length,
    joined: userId !== null && t.participants.includes(userId),
    bracket: t.bracket ?? null,
  };
}

export function roomFor(roomId: string): ChatRoomRecord {
  let room = db.chatRooms.find((r) => r.id === roomId);
  if (!room) {
    room = { id: roomId, messages: [], reads: {} };
    db.chatRooms.push(room);
    markDirty();
  }
  return room;
}

export function unreadCount(room: ChatRoomRecord, userId: string): number {
  const marker = room.reads[userId];
  const idx = marker ? room.messages.findIndex((m) => m.id === marker.upTo) : -1;
  return room.messages.slice(idx + 1).filter((m) => m.senderId !== userId).length;
}

export function loyaltyOf(u: UserRecord): Loyalty {
  const levels = [0, 500, 1500, 4000, 10000];
  const nextLevelAt = levels[u.loyaltyLevel + 1] ?? levels[levels.length - 1] ?? 0;
  const perks = [
    ['Welcome bonus 5%'],
    ['Welcome bonus 5%', 'Free drink every 10 hours'],
    ['Bonus 10% on top-ups', 'Free drink every 10 hours', 'Priority booking'],
    ['Bonus 15% on top-ups', 'VIP zone at Standard price on weekdays', 'Priority booking'],
    ['Bonus 20% on top-ups', 'Personal locker', 'Tournament seed'],
  ];
  return { level: u.loyaltyLevel, points: u.loyaltyPoints, nextLevelAt, perks: perks[u.loyaltyLevel] ?? [] };
}

// ---------------------------------------------------------------------------------------------------------------------
// Seed
// ---------------------------------------------------------------------------------------------------------------------

const SEED_VERSION = 3;

const ZONES: { zone: string; from: number; to: number; cols: number; x0: number; y0: number }[] = [
  { zone: 'Standard', from: 1, to: 12, cols: 6, x0: 0, y0: 0 },
  { zone: 'VIP', from: 13, to: 18, cols: 3, x0: 0, y0: 3 },
  { zone: 'Bootcamp', from: 19, to: 24, cols: 6, x0: 0, y0: 6 },
];

function seedPcs(t0: number): PcRecord[] {
  const list: PcRecord[] = [];
  for (const z of ZONES) {
    for (let n = z.from; n <= z.to; n += 1) {
      const idx = n - z.from;
      const name = `PC-${String(n).padStart(2, '0')}`;
      let status: PcRecord['status'] = 'free';
      if (n === 3) status = 'maintenance';
      if (n === 20 || n === 22) status = 'offline';
      if (n === 8) status = 'locked';
      if (n === 11 || n === 16) status = 'booked';
      if (n === 14) status = 'busy';
      list.push({
        id: sid(`pc:${name}`),
        name,
        zone: z.zone,
        number: n,
        hwid: null,
        x: z.x0 + (idx % z.cols),
        y: z.y0 + Math.floor(idx / z.cols),
        ipAddress: `10.0.1.${10 + n}`,
        status,
        currentSessionId: n === 14 ? sid('session:seed-dilnoza') : null,
        agentVersion: '1.4.2',
        shellVersion: '1.4.2',
        lastHeartbeatAt: new Date(t0 - (status === 'offline' ? 3600_000 : 15_000)).toISOString(),
        machineName: null,
        macAddress: `02:42:AC:11:00:${(n + 16).toString(16).padStart(2, '0').toUpperCase()}`,
        signingSecret: null,
        hardware: null,
        metrics: [],
      });
    }
  }
  return list;
}

function seedUsers(t0: number): UserRecord[] {
  const mk = (
    key: string,
    username: string,
    displayName: string,
    role: UserRecord['role'],
    balance: number,
    extra: Partial<UserRecord> = {},
  ): UserRecord => ({
    id: sid(`user:${key}`),
    username,
    displayName,
    avatarUrl: `https://picsum.photos/seed/avatar-${key}/200/200`,
    role,
    balance: uzs(balance),
    loyaltyLevel: 1,
    loyaltyPoints: 620,
    createdAt: new Date(t0 - 120 * 86400_000).toISOString(),
    lastSeenAt: new Date(t0 - 86400_000).toISOString(),
    locale: 'ru',
    flags: [],
    password: 'demo',
    pin: '1234',
    cardId: null,
    loginToken: null,
    bonus: zero(),
    muted: false,
    transient: false,
    // D-107: every account has its date of birth; the demo players are adults.
    birthDate: '1998-04-12',
    ...extra,
  });
  return [
    mk('admin', 'admin', 'Администратор', 'admin', 0, {
      password: 'admin',
      flags: ['staff'],
      loyaltyLevel: 0,
      loyaltyPoints: 0,
      locale: 'ru',
    }),
    mk('alisher', 'alisher', 'Alisher K.', 'member', 4_500_000, {
      cardId: 'CARD-0001',
      loginToken: 'tok-alisher',
      bonus: uzs(50_000),
      loyaltyPoints: 620,
    }),
    mk('dilnoza', 'dilnoza', 'Dilnoza R.', 'vip', 12_000_000, {
      cardId: 'CARD-0002',
      loginToken: 'tok-dilnoza',
      loyaltyLevel: 3,
      loyaltyPoints: 4_820,
      locale: 'uz',
      bonus: uzs(200_000),
    }),
    mk('bekzod', 'bekzod', 'Bekzod T.', 'member', 300_000, {
      cardId: 'CARD-0003',
      loyaltyLevel: 0,
      loyaltyPoints: 140,
      locale: 'en',
    }),
    mk('guest', 'guest', 'Guest', 'guest', 0, { pin: null, loyaltyLevel: 0, loyaltyPoints: 0, password: 'guest' }),
  ];
}

function seedGames(): Game[] {
  type G = [
    slug: string,
    title: string,
    launcher: LauncherType,
    appId: string | null,
    ac: Game['antiCheat'],
    account: boolean,
    age: number,
    cats: string[],
    tags: string[],
    size: number,
    pop: number,
    desc: string,
  ];
  const rows: G[] = [
    [
      'cs2',
      'Counter-Strike 2',
      'steam',
      '730',
      'none',
      false,
      16,
      ['shooter', 'competitive'],
      ['fps', 'esports', 'team'],
      35.2,
      98,
      'The definitive competitive tactical shooter. 5v5 bomb defusal on the Source 2 engine.',
    ],
    [
      'dota2',
      'Dota 2',
      'steam',
      '570',
      'none',
      false,
      12,
      ['moba', 'competitive'],
      ['moba', 'esports', 'strategy'],
      48.7,
      95,
      'Every day, millions of players worldwide enter battle as one of over a hundred Dota heroes.',
    ],
    [
      'valorant',
      'VALORANT',
      'riot',
      'valorant',
      'vanguard',
      true,
      16,
      ['shooter', 'competitive'],
      ['fps', 'hero', 'esports'],
      30.1,
      94,
      'A 5v5 character-based tactical shooter where precise gunplay meets unique agent abilities.',
    ],
    [
      'lol',
      'League of Legends',
      'riot',
      'league_of_legends',
      'vanguard',
      true,
      12,
      ['moba', 'competitive'],
      ['moba', 'esports'],
      22.4,
      88,
      'Team up with friends and test your skills in 5v5 MOBA combat.',
    ],
    [
      'fortnite',
      'Fortnite',
      'epic',
      'fn',
      'eac',
      true,
      12,
      ['battle-royale', 'shooter'],
      ['br', 'building', 'crossplay'],
      42.0,
      91,
      'Drop in, build up, and be the last one standing in the battle royale that started it all.',
    ],
    [
      'apex',
      'Apex Legends',
      'steam',
      '1172470',
      'eac',
      true,
      16,
      ['battle-royale', 'shooter'],
      ['br', 'hero', 'squad'],
      75.3,
      86,
      'Master an ever-growing roster of legendary characters in a squad-based battle royale.',
    ],
    [
      'pubg',
      'PUBG: BATTLEGROUNDS',
      'steam',
      '578080',
      'battlEye',
      false,
      16,
      ['battle-royale', 'shooter'],
      ['br', 'realistic'],
      40.0,
      80,
      'Land on strategic locations, loot weapons and supplies, and survive to become the last team standing.',
    ],
    [
      'gta5',
      'Grand Theft Auto V',
      'steam',
      '271590',
      'battlEye',
      true,
      18,
      ['action', 'open-world'],
      ['open-world', 'story', 'online'],
      105.0,
      84,
      'Explore the sprawling city of Los Santos and Blaine County in the ultimate open-world experience.',
    ],
    [
      'minecraft',
      'Minecraft',
      'exe',
      null,
      'none',
      true,
      6,
      ['sandbox', 'survival'],
      ['sandbox', 'creative', 'family'],
      1.2,
      82,
      'Build, explore and survive in a blocky, procedurally generated 3D world.',
    ],
    [
      'rocketleague',
      'Rocket League',
      'epic',
      'rl',
      'none',
      false,
      6,
      ['sports', 'arcade'],
      ['cars', 'football', 'crossplay'],
      20.5,
      76,
      'Soccer meets driving in this high-octane hybrid of arcade-style sports and vehicular mayhem.',
    ],
    [
      'overwatch2',
      'Overwatch 2',
      'battleNet',
      'pro',
      'none',
      true,
      12,
      ['shooter', 'hero'],
      ['fps', 'hero', 'team'],
      50.0,
      78,
      'Team-based action with a diverse cast of heroes, each with unique abilities.',
    ],
    [
      'fc24',
      'EA SPORTS FC 24',
      'ea',
      'fc24',
      'eac',
      true,
      3,
      ['sports'],
      ['football', 'sim'],
      100.0,
      79,
      "The next chapter in the world's game with HyperMotionV technology and over 19 000 players.",
    ],
    [
      'warzone',
      'Call of Duty: Warzone',
      'battleNet',
      'auks',
      'ricochet',
      true,
      18,
      ['battle-royale', 'shooter'],
      ['br', 'fps'],
      125.0,
      83,
      'Massive combat arenas, Resurgence and Plunder modes in the free-to-play battle royale.',
    ],
    [
      'rust',
      'Rust',
      'steam',
      '252490',
      'eac',
      false,
      18,
      ['survival', 'open-world'],
      ['survival', 'pvp', 'crafting'],
      25.0,
      70,
      'The only aim in Rust is to survive. Overcome struggles such as hunger, thirst and cold.',
    ],
    [
      'thefinals',
      'THE FINALS',
      'steam',
      '2073850',
      'eac',
      false,
      16,
      ['shooter', 'competitive'],
      ['fps', 'destruction', 'team'],
      32.0,
      72,
      'Fight alongside your teammates in a virtual game show with fully destructible arenas.',
    ],
  ];
  return rows.map(
    (
      [
        slug,
        title,
        launcher,
        launcherAppId,
        antiCheat,
        requiresAccount,
        ageRating,
        category,
        tags,
        sizeGb,
        popularity,
        description,
      ],
      i,
    ) => ({
      id: sid(`game:${slug}`),
      title,
      launcher,
      launcherAppId,
      exePath: launcher === 'exe' ? 'D:\\Games\\Minecraft\\MinecraftLauncher.exe' : null,
      args: null,
      installPath: null,
      installed: false,
      category,
      tags,
      coverUrl: `https://picsum.photos/seed/${slug}/600/900`,
      heroUrl: `https://picsum.photos/seed/${slug}-hero/1600/900`,
      videoUrl: slug === 'cs2' ? 'https://cdn.example.uz/trailers/cs2.mp4' : null,
      description,
      ageRating,
      popularity,
      lastPlayedAt: null,
      requiresAccount,
      antiCheat,
      minSpec: { cpu: 'Intel Core i5-9400F', gpu: 'NVIDIA GeForce GTX 1660', ramMb: 8192 },
      sizeGb,
      version: `1.${(i * 7) % 40}.${(i * 13) % 100}`,
    }),
  );
}

function seedApps(): App[] {
  const rows: [slug: string, title: string, exe: string, category: string][] = [
    ['chrome', 'Google Chrome', 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', 'browser'],
    ['discord', 'Discord', 'C:\\Users\\club\\AppData\\Local\\Discord\\Update.exe', 'voice'],
    ['spotify', 'Spotify', 'C:\\Users\\club\\AppData\\Roaming\\Spotify\\Spotify.exe', 'media'],
    ['obs', 'OBS Studio', 'C:\\Program Files\\obs-studio\\bin\\64bit\\obs64.exe', 'tool'],
    ['vlc', 'VLC media player', 'C:\\Program Files\\VideoLAN\\VLC\\vlc.exe', 'media'],
  ];
  return rows.map(([slug, title, exePath, category]) => ({
    id: sid(`app:${slug}`),
    title,
    exePath,
    iconUrl: `https://picsum.photos/seed/app-${slug}/128/128`,
    category,
    allowed: slug !== 'obs',
  }));
}

function seedTariffs(): Tariff[] {
  const allDays: Tariff['timeWindows'][number]['days'] = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];
  return [
    {
      id: sid('tariff:standard'),
      name: 'Standard',
      pricePerHour: uzs(1_200_000),
      minMinutes: 30,
      maxMinutes: 720,
      zones: ['Standard', 'Bootcamp'],
      timeWindows: [],
      isPackage: false,
      packageMinutes: null,
      packagePrice: null,
    },
    {
      id: sid('tariff:vip'),
      name: 'VIP',
      pricePerHour: uzs(2_000_000),
      minMinutes: 30,
      maxMinutes: 720,
      zones: ['VIP'],
      timeWindows: [],
      isPackage: false,
      packageMinutes: null,
      packagePrice: null,
    },
    {
      id: sid('tariff:night'),
      name: 'Night Pack (5h)',
      pricePerHour: uzs(800_000),
      minMinutes: 300,
      maxMinutes: 300,
      zones: [],
      timeWindows: [{ days: allDays, from: '22:00', to: '08:00' }],
      isPackage: true,
      packageMinutes: 300,
      packagePrice: uzs(4_000_000),
    },
  ];
}

function seedProducts(): Product[] {
  const rows: [
    slug: string,
    title: string,
    category: Product['category'],
    price: number,
    stock: number | null,
    tags: string[],
  ][] = [
    ['cola', 'Coca-Cola 0.5L', 'drink', 800_000, 48, ['cold', 'popular']],
    ['redbull', 'Red Bull 0.25L', 'drink', 1_800_000, 20, ['energy']],
    ['water', 'Still water 0.5L', 'drink', 400_000, 100, ['cold']],
    ['americano', 'Americano', 'drink', 1_200_000, null, ['hot', 'coffee']],
    ['lays', "Lay's Crab 90g", 'snack', 1_000_000, 30, ['chips']],
    ['snickers', 'Snickers', 'snack', 700_000, 0, ['chocolate']],
    ['popcorn', 'Popcorn (salted)', 'snack', 900_000, 15, ['popular']],
    ['lavash', 'Lavash with chicken', 'food', 2_800_000, 12, ['hot', 'popular']],
    ['burger', 'Club Burger', 'food', 3_200_000, 8, ['hot']],
    ['somsa', 'Somsa (beef)', 'food', 800_000, 25, ['hot', 'local']],
    ['headset', 'Headset rental (session)', 'service', 1_000_000, null, ['rental']],
    ['tshirt', 'Club T-shirt', 'merch', 12_000_000, 5, ['merch']],
  ];
  return rows.map(([slug, title, category, price, stockQty, tags]) => ({
    id: sid(`product:${slug}`),
    title,
    category,
    price: uzs(price),
    imageUrl: `https://picsum.photos/seed/product-${slug}/400/400`,
    inStock: stockQty === null || stockQty > 0,
    stockQty,
    tags,
  }));
}

function seedTournaments(t0: number, users: UserRecord[]): TournamentRecord[] {
  const ids = users.map((u) => u.id);
  const names = users.map((u) => u.displayName);
  const entry = (rank: number, i: number, score: number): LeaderboardEntry => ({
    rank,
    userId: ids[i] ?? uuid(),
    name: names[i] ?? `Player ${i}`,
    score,
    avatarUrl: users[i]?.avatarUrl ?? null,
  });
  return [
    {
      id: sid('tournament:cs2-cup'),
      title: 'CS2 Weekend Cup',
      gameId: sid('game:cs2'),
      startsAt: new Date(t0 - 3600_000).toISOString(),
      state: 'live',
      prizePool: uzs(150_000_000),
      maxPlayers: 8,
      participants: [ids[1] ?? '', ids[2] ?? '', ids[3] ?? '', ids[4] ?? ''].filter(Boolean),
      bracket: {
        rounds: [
          {
            matches: [
              { id: sid('match:1'), a: ids[1], b: ids[3], winner: ids[1], score: '2-0' },
              { id: sid('match:2'), a: ids[2], b: ids[4], winner: ids[2], score: '2-1' },
            ],
          },
          { matches: [{ id: sid('match:3'), a: ids[1], b: ids[2], winner: null, score: '1-1' }] },
        ],
      },
      leaderboard: [entry(1, 1, 2450), entry(2, 2, 2380), entry(3, 3, 1910), entry(4, 4, 1500)],
      leaderboardUpdatedAt: new Date(t0 - 60_000).toISOString(),
    },
    {
      id: sid('tournament:dota-open'),
      title: 'Dota 2 Open Qualifier',
      gameId: sid('game:dota2'),
      startsAt: new Date(t0 + 2 * 86400_000).toISOString(),
      state: 'registration',
      prizePool: uzs(300_000_000),
      maxPlayers: 40,
      participants: [ids[2] ?? ''].filter(Boolean),
      bracket: null,
      leaderboard: [],
      leaderboardUpdatedAt: new Date(t0).toISOString(),
    },
    {
      id: sid('tournament:valorant-night'),
      title: 'VALORANT Night Clash',
      gameId: sid('game:valorant'),
      startsAt: new Date(t0 + 7 * 86400_000).toISOString(),
      state: 'upcoming',
      prizePool: uzs(80_000_000),
      maxPlayers: 20,
      participants: [],
      bracket: null,
      leaderboard: [],
      leaderboardUpdatedAt: new Date(t0).toISOString(),
    },
  ];
}

function seedManifests(t0: number): Db['updateManifests'] {
  const mk = (channel: Known<UpdateChannel>, component: Known<UpdateComponent>, version: string): UpdateManifest => ({
    channel,
    component,
    version,
    url: `http://localhost:8080/mock/packages/${component}-${version}.zip`,
    sha256: sha256Hex(`${channel}:${component}:${version}`),
    size: component === 'agent' ? 18_450_112 : 42_118_400,
    signature: Buffer.from(`sig:${component}:${version}`).toString('base64'),
    releaseNotes: `## ${component} ${version}\n\n- Mock release for the ${channel} channel.\n- No functional changes.`,
    mandatory: false,
    publishedAt: new Date(t0 - 5 * 86400_000).toISOString(),
    minAgentVersion: component === 'shell' ? '1.4.0' : null,
  });
  return {
    stable: { agent: mk('stable', 'agent', '1.4.3'), shell: mk('stable', 'shell', '1.4.3') },
    beta: { agent: mk('beta', 'agent', '1.5.0-beta.2'), shell: mk('beta', 'shell', '1.5.0-beta.2') },
  };
}

function seedChat(t0: number, users: UserRecord[], pcs: PcRecord[]): ChatRoomRecord[] {
  const admin = users[0] as UserRecord;
  const alisher = users[1] as UserRecord;
  const dilnoza = users[2] as UserRecord;
  const msg = (
    roomId: string,
    sender: UserRecord,
    text: string,
    minutesAgo: number,
    kind: ChatMessage['kind'] = 'text',
  ): ChatMessage => ({
    id: sid(`msg:${roomId}:${text}`),
    roomId,
    senderId: sender.id,
    senderName: sender.displayName,
    senderRole: sender.role,
    text,
    createdAt: new Date(t0 - minutesAgo * 60_000).toISOString(),
    readAt: null,
    kind,
  });
  const pc01 = pcs[0] as PcRecord;
  return [
    {
      id: 'club',
      messages: [
        msg('club', admin, 'Welcome to the club chat! Be nice.', 240, 'system'),
        msg('club', dilnoza, 'Anyone up for a CS2 5v5 tonight?', 95),
        msg('club', alisher, 'Count me in, PC-05 after 20:00', 90),
        msg('club', admin, 'Reminder: the Weekend Cup finals start at 21:00 in the VIP zone.', 60, 'admin'),
        msg('club', dilnoza, 'GL HF everyone', 30),
      ],
      reads: {},
    },
    {
      id: 'zone:VIP',
      messages: [msg('zone:VIP', admin, 'VIP zone: new headsets installed today.', 120, 'admin')],
      reads: {},
    },
    {
      id: `pc:${pc01.id}`,
      messages: [
        msg(`pc:${pc01.id}`, admin, 'Hi! This is the support chat of your seat. Ask anything.', 180, 'admin'),
        msg(`pc:${pc01.id}`, alisher, 'Hello, can I get a headset?', 170),
        msg(`pc:${pc01.id}`, admin, 'Sure, bringing it over.', 168, 'admin'),
      ],
      reads: {},
    },
  ];
}

function seedAchievements(t0: number, users: UserRecord[]): Record<string, Achievement[]> {
  const defs: [slug: string, title: string, description: string, target: number][] = [
    ['first-blood', 'First Blood', 'Play your first session', 1],
    ['night-owl', 'Night Owl', 'Play 5 sessions after midnight', 5],
    ['marathon', 'Marathon', 'Play 100 hours in total', 100],
    ['big-spender', 'Big Spender', 'Spend 1 000 000 UZS in the shop', 1_000_000],
    ['team-player', 'Team Player', 'Join 3 tournaments', 3],
    ['regular', 'Regular', 'Visit the club 30 days', 30],
  ];
  const out: Record<string, Achievement[]> = {};
  users.forEach((u, ui) => {
    out[u.id] = defs.map(([slug, title, description, target], i) => {
      const current = Math.min(target, Math.floor((target * ((ui + 1) * (i + 2))) / 12));
      return {
        id: sid(`ach:${slug}`),
        title,
        description,
        iconUrl: `https://picsum.photos/seed/ach-${slug}/96/96`,
        unlockedAt: current >= target ? new Date(t0 - (i + 1) * 86400_000).toISOString() : null,
        progress: { current, target },
      };
    });
  });
  return out;
}

export function seedPolicy(): Policy {
  const file = new URL('../../../config/policies.example.json', import.meta.url);
  return JSON.parse(readFileSync(file, 'utf8')) as Policy;
}

function seed(): Db {
  const t0 = Date.now();
  const pcs = seedPcs(t0);
  const users = seedUsers(t0);
  const games = seedGames();
  const products = seedProducts();
  const alisher = users[1] as UserRecord;
  const dilnoza = users[2] as UserRecord;
  const bekzod = users[3] as UserRecord;
  const pc05 = pcs[4] as PcRecord;
  const pc14 = pcs[13] as PcRecord;
  const pc11 = pcs[10] as PcRecord;
  const pc16 = pcs[15] as PcRecord;
  const cola = products[0] as Product;
  const lavash = products[7] as Product;
  const tx = (
    userId: string,
    type: TransactionType,
    amount: number,
    after: number,
    description: string,
    hoursAgo: number,
    ref: string | null = null,
  ): Transaction => ({
    id: sid(`tx:${userId}:${hoursAgo}:${description}`),
    userId,
    type,
    amount: uzs(amount),
    balanceAfter: uzs(after),
    description,
    createdAt: new Date(t0 - hoursAgo * 3600_000).toISOString(),
    ref,
  });
  const orderDone: Order = {
    id: sid('order:seed-1'),
    userId: alisher.id,
    pcId: pc05.id,
    items: [
      { productId: cola.id, title: cola.title, qty: 2, price: cola.price },
      { productId: lavash.id, title: lavash.title, qty: 1, price: lavash.price },
    ],
    total: uzs(cola.price.amount * 2 + lavash.price.amount),
    status: 'done',
    createdAt: new Date(t0 - 26 * 3600_000).toISOString(),
    updatedAt: new Date(t0 - 25.5 * 3600_000).toISOString(),
    note: null,
  };
  const orderActive: Order = {
    id: sid('order:seed-2'),
    userId: dilnoza.id,
    pcId: pc14.id,
    items: [{ productId: cola.id, title: cola.title, qty: 1, price: cola.price }],
    total: cola.price,
    status: 'preparing',
    createdAt: new Date(t0 - 4 * 60_000).toISOString(),
    updatedAt: new Date(t0 - 10_000).toISOString(),
    note: 'No ice please',
  };
  const seededSession: SessionRecord = {
    id: sid('session:seed-dilnoza'),
    userId: dilnoza.id,
    pcId: pc14.id,
    tariffId: sid('tariff:vip'),
    state: 'active',
    startedAt: new Date(t0 - 93 * 60_000).toISOString(),
    isPrepaid: true,
    purchasedSec: 180 * 60,
    paidAmount: uzs(6_000_000),
    usedBeforeSec: 0,
    runningSince: new Date(t0 - 93 * 60_000).toISOString(),
    pausedAt: null,
    endedAt: null,
    endReason: null,
    warningsSent: [],
    lastPushAt: 0,
  };
  const day = new Date(t0);
  const slot = (h: number, m = 0): string =>
    new Date(Date.UTC(day.getUTCFullYear(), day.getUTCMonth(), day.getUTCDate(), h, m)).toISOString();
  const pool: PoolAccount[] = [];
  for (const launcher of ['steam', 'epic', 'battleNet', 'riot', 'ea', 'ubisoft', 'exe'] as LauncherType[]) {
    for (let i = 1; i <= 3; i += 1) {
      pool.push({
        launcher,
        username: `club_${launcher}_${String(i).padStart(2, '0')}`,
        password: `P@ss-${launcher}-${i}!`,
        extra:
          launcher === 'steam'
            ? { steamGuardSecret: `SG${i}MOCKSECRET` }
            : launcher === 'riot'
              ? { region: 'EUNE' }
              : null,
      });
    }
  }
  const stats: Record<string, UserStats> = {};
  users.forEach((u, i) => {
    stats[u.id] = {
      totalHours: [0, 312.5, 980.2, 41.0, 0][i] ?? 0,
      sessionsCount: [0, 140, 410, 22, 0][i] ?? 0,
      favoriteGames: [
        { gameId: sid('game:cs2'), hours: [0, 120, 400, 10, 0][i] ?? 0 },
        { gameId: sid('game:dota2'), hours: [0, 80, 210, 12, 0][i] ?? 0 },
        { gameId: sid('game:valorant'), hours: [0, 45, 90, 5, 0][i] ?? 0 },
      ],
      spent: uzs([0, 380_000_000, 1_250_000_000, 42_000_000, 0][i] ?? 0),
      rank: [0, 12, 2, 97, 0][i] ?? 0,
    };
  });
  return {
    seedVersion: SEED_VERSION,
    configVersion: 7,
    catalogVersion: sha256Hex(`catalog:${SEED_VERSION}`).slice(0, 12),
    policy: seedPolicy(),
    pcs,
    users,
    games,
    apps: seedApps(),
    tariffs: seedTariffs(),
    products,
    orders: [orderActive, orderDone],
    transactions: [
      tx(alisher.id, 'purchase', -orderDone.total.amount, 4_500_000, 'Заказ из магазина', 26, orderDone.id),
      tx(
        alisher.id,
        'charge',
        -2_400_000,
        4_500_000 + orderDone.total.amount,
        'Сеанс 120 мин · Standard',
        27,
        sid('session:alisher-1'),
      ),
      tx(alisher.id, 'bonus', 50_000, 6_900_000 + orderDone.total.amount, 'Бонус лояльности', 30),
      tx(
        alisher.id,
        'topUp',
        5_000_000,
        6_850_000 + orderDone.total.amount,
        'Пополнение через Payme',
        31,
        sid('topup:alisher-1'),
      ),
      tx(
        alisher.id,
        'charge',
        -1_200_000,
        1_850_000 + orderDone.total.amount,
        'Сеанс 60 мин · Standard',
        50,
        sid('session:alisher-0'),
      ),
      tx(
        alisher.id,
        'refund',
        600_000,
        3_050_000 + orderDone.total.amount,
        'Возврат за неиспользованное время',
        72,
        sid('session:alisher-r'),
      ),
      tx(dilnoza.id, 'charge', -6_000_000, 12_000_000, 'Сеанс 180 мин · VIP', 1.6, seededSession.id),
      tx(dilnoza.id, 'purchase', -cola.price.amount, 18_000_000, 'Заказ из магазина', 0.07, orderActive.id),
      tx(
        dilnoza.id,
        'topUp',
        10_000_000,
        18_000_000 + cola.price.amount,
        'Пополнение через Click',
        20,
        sid('topup:dilnoza-1'),
      ),
      tx(bekzod.id, 'topUp', 2_000_000, 300_000, 'Пополнение на кассе наличными', 48, sid('topup:bekzod-1')),
    ],
    topupIntents: [],
    sessions: [seededSession],
    sessionEvents: [],
    chatRooms: seedChat(t0, users, pcs),
    bookings: [
      { id: sid('booking:1'), userId: alisher.id, pcId: pc11.id, from: slot(15), to: slot(17), status: 'reserved' },
      { id: sid('booking:2'), userId: bekzod.id, pcId: pc16.id, from: slot(18), to: slot(20), status: 'confirmed' },
    ],
    tournaments: seedTournaments(t0, users),
    achievements: seedAchievements(t0, users),
    stats,
    lastPlayed: {
      [alisher.id]: {
        [sid('game:cs2')]: new Date(t0 - 86400_000).toISOString(),
        [sid('game:dota2')]: new Date(t0 - 3 * 86400_000).toISOString(),
      },
      [dilnoza.id]: { [sid('game:valorant')]: new Date(t0 - 2 * 3600_000).toISOString() },
    },
    updateManifests: seedManifests(t0),
    agentTokens: {},
    refreshTokens: {},
    userTokens: {},
    qrLogins: {},
    commands: [],
    accountPool: pool,
    leases: [],
    calls: [],
    shopSales: [],
    anticheatReports: [],
    launchReports: [],
    idempotency: {},
    guestCounter: 0,
  };
}

// ---------------------------------------------------------------------------------------------------------------------
// Persistence
// ---------------------------------------------------------------------------------------------------------------------

// `MOCK_DB_FILE` points a throwaway server (the admin e2e tests) at its own file so it never touches the dev database.
const DB_FILE = process.env['MOCK_DB_FILE'] ?? fileURLToPath(new URL('../.mock-db.json', import.meta.url));
let dirty = false;
let saveTimer: NodeJS.Timeout | null = null;

function load(): Db {
  const reset = process.argv.includes('--reset');
  if (reset && existsSync(DB_FILE)) unlinkSync(DB_FILE);
  if (!reset && existsSync(DB_FILE)) {
    try {
      const parsed = JSON.parse(readFileSync(DB_FILE, 'utf8')) as Partial<Db>;
      if (parsed.seedVersion === SEED_VERSION) {
        // Policy is always taken from the config file so edits there show up without --reset; stores from before cash
        // desk part 3 gain the calls and the bar.
        return {
          ...(parsed as Db),
          calls: parsed.calls ?? [],
          shopSales: parsed.shopSales ?? [],
          policy: seedPolicy(),
        };
      }
      console.warn(`[db] ${DB_FILE} has seedVersion ${parsed.seedVersion}, expected ${SEED_VERSION}; reseeding`);
    } catch (err) {
      console.warn(`[db] could not read ${DB_FILE}: ${(err as Error).message}; reseeding`);
    }
  }
  const fresh = seed();
  writeFileSync(DB_FILE, JSON.stringify(fresh));
  return fresh;
}

/** The kiosk's demo art (`apps/shell/public/mock-art`), served by this server at `/mock-art/*`. */
export const MOCK_ART_DIR = fileURLToPath(new URL('../../../apps/shell/public/mock-art/', import.meta.url));
const PUBLIC_URL = process.env['MOCK_PUBLIC_URL'] ?? 'http://localhost:8080';
const ART_ALIASES: Record<string, string> = {
  americano: 'coffee',
  lays: 'chips',
  popcorn: 'chips',
  gta5: 'gtav',
  rocketleague: 'rocket',
  overwatch2: 'ow2',
  fc24: 'fc25',
};

/**
 * Swaps the seed's placeholder image hosts (picsum.photos, unreachable offline) for the local demo art when a matching
 * file exists: `seed/cs2/…` → `cs2-cover.jpg`, `seed/cs2-hero/…` → `cs2-hero.jpg`, `seed/product-cola/…` → `p-cola.jpg`,
 * `seed/app-discord/…` → `app-discord.svg`, `seed/ach-owl/…` → `ach-owl.svg`. Runs on every load, so an existing
 * `.mock-db.json` is fixed too.
 */
function localArt(url: string | null | undefined): string | null | undefined {
  const m = typeof url === 'string' ? /picsum\.photos\/seed\/([^/]+)\//.exec(url) : null;
  if (!m) return url;
  const seed = m[1] as string;
  const candidates: string[] = [];
  if (seed.startsWith('product-')) {
    const slug = seed.slice(8);
    candidates.push(`p-${ART_ALIASES[slug] ?? slug}.jpg`, `p-${slug}.svg`);
  } else if (seed.startsWith('app-') || seed.startsWith('ach-')) candidates.push(`${seed}.svg`);
  else if (seed.endsWith('-hero')) {
    const slug = seed.slice(0, -5);
    candidates.push(`${ART_ALIASES[slug] ?? slug}-hero.jpg`);
  } else candidates.push(`${ART_ALIASES[seed] ?? seed}-cover.jpg`);
  const hit = candidates.find((f) => existsSync(`${MOCK_ART_DIR}${f}`));
  return hit ? `${PUBLIC_URL}/mock-art/${hit}` : url;
}

/**
 * Where popular games keep a player's own settings (binds, sensitivity, graphics) — `Game.settingsPaths`, which the
 * Agent carries from PC to PC per player. Riot titles keep them in the player's Riot account already.
 */
export const DEFAULT_SETTINGS_PATHS: Record<string, string[]> = {
  cs2: ['{installPath}\\game\\csgo\\cfg\\autoexec.cfg'],
  dota2: ['{installPath}\\game\\dota\\cfg\\autoexec.cfg'],
  fortnite: ['%LOCALAPPDATA%\\FortniteGame\\Saved\\Config\\WindowsClient'],
  apex: ['%USERPROFILE%\\Saved Games\\Respawn\\Apex\\local'],
  pubg: ['%LOCALAPPDATA%\\TslGame\\Saved\\Config\\WindowsNoEditor'],
  minecraft: ['%APPDATA%\\.minecraft\\options.txt'],
  gta5: ['%USERPROFILE%\\Documents\\Rockstar Games\\GTA V\\settings.xml'],
  rocketleague: ['%USERPROFILE%\\Documents\\My Games\\Rocket League\\TAGame\\Config'],
  overwatch2: ['%USERPROFILE%\\Documents\\Overwatch\\Settings'],
  fc24: ['%USERPROFILE%\\Documents\\FC 24\\settings'],
  warzone: ['%USERPROFILE%\\Documents\\Call of Duty\\players'],
};

function withLocalArt(store: Db): Db {
  const defaults = new Map(Object.entries(DEFAULT_SETTINGS_PATHS).map(([slug, paths]) => [sid(`game:${slug}`), paths]));
  for (const g of store.games) {
    // Older stores predate settings paths: give the known games theirs.
    if (g.settingsPaths === undefined && defaults.has(g.id)) g.settingsPaths = defaults.get(g.id) ?? null;
    g.coverUrl = localArt(g.coverUrl) ?? g.coverUrl;
    g.heroUrl = localArt(g.heroUrl) ?? g.heroUrl;
  }
  for (const p of store.products) p.imageUrl = localArt(p.imageUrl) ?? p.imageUrl;
  for (const a of store.apps) a.iconUrl = localArt(a.iconUrl) ?? a.iconUrl;
  for (const list of Object.values(store.achievements))
    for (const a of list) a.iconUrl = localArt(a.iconUrl) ?? a.iconUrl;
  return store;
}

/** The store. Mutate freely, then call {@link markDirty}. */
export const db: Db = withLocalArt(load());

/** Schedules a debounced write of the store to disk. */
export function markDirty(): void {
  dirty = true;
  if (saveTimer) return;
  saveTimer = setTimeout(flushDb, 500);
  saveTimer.unref();
}

/** Writes the store to disk immediately when dirty. */
export function flushDb(): void {
  if (saveTimer) {
    clearTimeout(saveTimer);
    saveTimer = null;
  }
  if (!dirty) return;
  dirty = false;
  try {
    // ponytail: full rewrite on every change; switch to SQLite if the file grows past a few MB.
    writeFileSync(DB_FILE, JSON.stringify(db));
  } catch (err) {
    console.error(`[db] persist failed: ${(err as Error).message}`);
  }
}

export const DB_PATH = DB_FILE;
