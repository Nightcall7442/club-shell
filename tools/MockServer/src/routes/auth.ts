/**
 * User auth (SERVER_API.md §4.3) and users (§4.4): password/card/token/qr login, QR handshake with demo auto-confirm,
 * guests (a walk-in guest the desk seated signs in to that seat with «Гость»), logout, profile, stats, achievements,
 * loyalty. Every sign-in is refused on a PC holding someone else's open session (403 `pcOccupied`), as on the server.
 * Demo credentials: any seeded user with password `demo` (admin also `admin`), cards `CARD-0001..0003`, one-time tokens
 * `tok-alisher` / `tok-dilnoza`.
 */
import { randomBytes } from 'node:crypto';
import type { FastifyInstance } from 'fastify';
import {
  AuthKind,
  Locale,
  SessionEndReason,
  type AuthResponse,
  type QrLoginStatus,
  type UserPrefs,
} from '@clubshell/contracts';
import {
  ApiError,
  body,
  createUserToken,
  db,
  errors,
  findPc,
  findUser,
  inSec,
  loyaltyOf,
  markDirty,
  now,
  oneOf,
  openSessionForPc,
  openSessionForUser,
  optBool,
  optOneOf,
  optStr,
  publicUser,
  requireAgent,
  requireUser,
  revokeUserTokens,
  sha256Hex,
  str,
  uuid,
  uzs,
  viewSession,
  zero,
  type PcRecord,
  type UserRecord,
  knownValues,
  genderOf,
} from '../db.js';
import { club, profileOf } from '../club.js';
import { birthDateOf, curfewHolds, curfewHours, curfewText, inCurfewHours } from '../minors.js';
import { generateLogin, phoneDigits } from '../logins.js';
import { endSession } from './session.js';

const AUTH_KINDS = Object.values(AuthKind);
const LOCALES = knownValues(Locale);
const END_REASONS = knownValues(SessionEndReason);
const QR_TTL_SEC = 120;
const QR_SCANNED_AFTER_MS = 4_000;
const qrAutoConfirmMs = Number.parseInt(process.env['MOCK_QR_AUTOCONFIRM_SEC'] ?? '8', 10) * 1000;
const failedAttempts = new Map<string, number>();
/** Times of wrong cards per PC (D-75): a card number can be typed and guessed, so it is counted like a password. */
const cardFailures = new Map<string, number[]>();
const CARD_WINDOW_MS = 15 * 60_000;
/** Wrong desk-guest codes per PC (D-96), counted like wrong cards within the same window. */
const guestCodeFailures = new Map<string, number[]>();
/** Accounts each PC made on its lock screen (D-92): at most 5 within the hour. */
const signups = new Map<string, number[]>();
const SIGNUP_WINDOW_MS = 60 * 60_000;

/** Argon2id-shaped PHC string so the Agent can store it; not a real Argon2 hash (mock). */
function offlineHash(user: UserRecord, password: string): string {
  const salt = Buffer.from(sha256Hex(user.id).slice(0, 16)).toString('base64').replace(/=+$/, '');
  const hash = Buffer.from(sha256Hex(`${salt}:${password}`), 'hex')
    .toString('base64')
    .replace(/=+$/, '');
  return `$argon2id$v=19$m=65536,t=3,p=4$${salt}$${hash}`;
}

/**
 * One rule for every sign-in (D-26): a PC holding an open session of another person refuses it (403 `pcOccupied`), so
 * nobody unlocks someone else's time; the player's own session on this PC still signs in. `userId` null — a guest
 * about to be created: checked before the account is.
 */
function assertPcFree(pc: PcRecord, userId: string | null): void {
  const open = openSessionForPc(pc.id);
  if (open && open.userId !== userId) throw errors.forbidden('pcOccupied');
}

/** Drops the player's tokens on every PC but `keepPcId` (the server signs those PCs out: `signedInElsewhere`). */
function signOutElsewhere(userId: string, keepPcId: string): void {
  for (const [token, t] of Object.entries(db.userTokens)) {
    if (t.userId === userId && t.pcId !== keepPcId) delete db.userTokens[token];
  }
}

/**
 * Binds the user to the PC and builds the `AuthResponse`. The player's session open on another PC refuses the sign-in
 * (`409 activeSessionElsewhere`) unless they confirmed «end it there and sign in here» (`endElsewhere`): then it is
 * ended and settled first. Like the server, a sign-in signs the player out of every other PC.
 */
function authResponse(
  user: UserRecord,
  pc: PcRecord,
  extra: { offlineHash?: string | null; endElsewhere?: boolean } = {},
): AuthResponse {
  if (user.flags.includes('banned')) throw errors.forbidden('banned');
  // D-108: a minor whose date of birth is known stays off the PC in the forbidden hours.
  if (curfewHolds(user) === 'minor' && inCurfewHours())
    throw new ApiError('forbidden', curfewText(), { reason: 'ageRestricted', ...curfewHours() });
  const elsewhere = openSessionForUser(user.id);
  let handoff: string | null = null;
  if (elsewhere && elsewhere.pcId !== pc.id) {
    if (!extra.endElsewhere) {
      throw errors.conflict('activeSessionElsewhere', {
        pcId: elsewhere.pcId,
        pcName: findPc(elsewhere.pcId)?.name ?? null,
      });
    }
    assertPcFree(pc, user.id);
    endSession(elsewhere, SessionEndReason.User);
    handoff = elsewhere.id;
  }
  assertPcFree(pc, user.id);
  signOutElsewhere(user.id, pc.id);
  const tokens = createUserToken(user, pc.id);
  const own = openSessionForPc(pc.id);
  return {
    user: publicUser(user),
    session: own && own.userId === user.id ? viewSession(own) : null,
    accessToken: tokens.accessToken,
    refreshToken: tokens.refreshToken,
    expiresAt: tokens.expiresAt,
    offlineHash: extra.offlineHash ?? null,
    handoffSessionId: handoff,
  };
}

/**
 * A transient guest account. The kiosk's (`desk` false) obeys `MOCK_GUEST_DISABLED` (the club's `GuestLogin`); the
 * desk's walk-in guest does not, and is named «Гость N» like the server's. The caller creates it only after every
 * check of the action passed, so a refusal leaves no account behind.
 */
export function createGuest(
  pc: PcRecord,
  displayName: string | null,
  locale: UserRecord['locale'] | null,
  desk = false,
): UserRecord {
  if (!desk && process.env['MOCK_GUEST_DISABLED'] === '1') throw errors.forbidden('guestDisabled');
  db.guestCounter += 1;
  const guest: UserRecord = {
    id: uuid(),
    username: `guest-${pc.number}-${db.guestCounter}`,
    displayName: displayName ?? (desk ? `Гость ${pc.number}` : `Guest ${pc.number}`),
    avatarUrl: null,
    role: 'guest',
    balance: zero(),
    loyaltyLevel: 0,
    loyaltyPoints: 0,
    createdAt: now(),
    lastSeenAt: now(),
    locale: locale ?? 'ru',
    flags: [],
    password: randomBytes(8).toString('hex'),
    pin: null,
    cardId: null,
    loginToken: null,
    bonus: uzs(0),
    muted: false,
    transient: true,
  };
  db.users.push(guest);
  markDirty();
  return guest;
}

function demoUser(): UserRecord {
  const u = db.users.find((x) => x.role === 'member') ?? db.users[0];
  if (!u) throw errors.notFound('user');
  return u;
}

export function authRoutes(app: FastifyInstance): void {
  app.post('/auth/login', async (req) => {
    const pc = requireAgent(req);
    const b = body(req);
    const kind = oneOf(b, 'kind', AUTH_KINDS);
    if (str(b, 'pcId', 64) !== pc.id) throw errors.forbidden('pcMismatch');
    str(b, 'hwid', 128);
    let user: UserRecord | undefined;
    let hash: string | null = null;
    switch (kind) {
      case 'password': {
        const username = str(b, 'username', 32).toLowerCase();
        const password = str(b, 'password', 128);
        const candidate = db.users.find((u) => u.username.toLowerCase() === username && !u.transient);
        if (!candidate || (password !== candidate.password && password !== 'demo')) {
          const attempts = (failedAttempts.get(username) ?? 0) + 1;
          failedAttempts.set(username, attempts);
          throw errors.unauthorized('badCredentials', { attemptsLeft: Math.max(0, 5 - attempts) });
        }
        failedAttempts.delete(username);
        user = candidate;
        hash = offlineHash(candidate, password);
        break;
      }
      case 'card': {
        const cardId = str(b, 'cardId', 64);
        // As the server: 5 wrong cards on this PC in 15 min refuse even a bound one until the window passes.
        const at = Date.now();
        const failures = (cardFailures.get(pc.id) ?? []).filter((t) => at - t < CARD_WINDOW_MS);
        if (failures.length >= 5) throw errors.unauthorized('badCredentials', { attemptsLeft: 0 });
        user = db.users.find((u) => u.cardId !== null && u.cardId.toLowerCase() === cardId.toLowerCase());
        if (!user) {
          failures.push(at);
          cardFailures.set(pc.id, failures);
          throw errors.unauthorized('badCredentials', { attemptsLeft: 5 - failures.length });
        }
        break;
      }
      case 'token': {
        const token = str(b, 'token', 256);
        user = db.users.find((u) => u.loginToken === token);
        if (!user) throw errors.unauthorized('badCredentials', { attemptsLeft: 5 });
        break;
      }
      case 'qr': {
        const rec = db.qrLogins[str(b, 'qrToken', 128)];
        user = rec?.confirmedAt && rec.userId ? findUser(rec.userId) : undefined;
        if (!user) throw errors.unauthorized('qrNotConfirmed');
        break;
      }
      case 'guest':
        assertPcFree(pc, null);
        user = createGuest(pc, optStr(b, 'username', 32), null);
        break;
    }
    return authResponse(user, pc, { offlineHash: hash, endElsewhere: optBool(b, 'endElsewhere') === true });
  });

  app.post('/auth/qr/start', async (req) => {
    const pc = requireAgent(req);
    const pcId = optStr(body(req), 'pcId', 64) ?? pc.id;
    if (pcId !== pc.id) throw errors.forbidden('pcMismatch');
    const token = randomBytes(18).toString('base64url');
    const rec = {
      token,
      pcId,
      createdAt: now(),
      expiresAt: inSec(QR_TTL_SEC),
      userId: null,
      confirmedAt: null,
      consumed: false,
    };
    db.qrLogins[token] = rec;
    markDirty();
    return {
      qrToken: token,
      qrUrl: `https://club.example.uz/q/${token}`,
      expiresAt: rec.expiresAt,
      pollIntervalSec: 2,
    };
  });

  app.get<{ Params: { token: string } }>('/auth/qr/:token', async (req): Promise<QrLoginStatus> => {
    const pc = requireAgent(req);
    const rec = db.qrLogins[req.params.token];
    if (!rec) throw errors.notFound('qrToken');
    if (rec.pcId !== pc.id) throw errors.forbidden('pcMismatch');
    const age = Date.now() - Date.parse(rec.createdAt);
    if (rec.consumed || Date.now() >= Date.parse(rec.expiresAt)) return { status: 'expired', auth: null };
    if (!rec.confirmedAt && qrAutoConfirmMs > 0 && age >= qrAutoConfirmMs) {
      rec.confirmedAt = now();
      rec.userId = demoUser().id;
    }
    if (rec.confirmedAt && rec.userId) {
      const user = findUser(rec.userId);
      rec.consumed = true;
      markDirty();
      if (!user) return { status: 'expired', auth: null };
      return { status: 'confirmed', auth: authResponse(user, pc) };
    }
    markDirty();
    return { status: age >= QR_SCANNED_AFTER_MS ? 'scanned' : 'pending', auth: null };
  });

  app.post<{ Params: { token: string } }>('/mock/qr/:token/confirm', async (req) => {
    const rec = db.qrLogins[req.params.token];
    if (!rec) throw errors.notFound('qrToken');
    const b = (req.body ?? {}) as Record<string, unknown>;
    const wanted =
      typeof b['userId'] === 'string' ? b['userId'] : typeof b['username'] === 'string' ? b['username'] : null;
    const user = wanted ? db.users.find((u) => u.id === wanted || u.username === wanted) : demoUser();
    if (!user) throw errors.notFound('user');
    rec.confirmedAt = now();
    rec.userId = user.id;
    markDirty();
    return { ok: true, userId: user.id, status: 'confirmed' };
  });

  /**
   * Mock only (dev renders of the desk): the player of the PC's open session signs in there, as on the kiosk. The seeded
   * hall has no Agents, so this is how its seats leave «ждёт входа» and show what is played.
   */
  app.post<{ Params: { pcId: string } }>('/mock/pcs/:pcId/sign-in', async (req) => {
    const pc = findPc(req.params.pcId);
    if (!pc) throw errors.notFound('pc');
    const rec = openSessionForPc(pc.id);
    const user = rec ? findUser(rec.userId) : undefined;
    if (!user) throw errors.conflict('noSession');
    createUserToken(user, pc.id);
    return { ok: true, userId: user.id };
  });

  /**
   * «Гость» on the kiosk. A walk-in guest's seat the desk opened or moved onto this PC (D-24, D-61) is signed in to
   * only with its code (D-96): none is `400 code required`, a wrong one `401 badCredentials {attemptsLeft}`, counted
   * per PC like wrong cards (5 in 15 min refuse even the right code) — even with kiosk guest login off; any other open
   * session of the PC refuses it (`pcOccupied`, before an account is made); otherwise a new guest, as before.
   */
  app.post('/auth/guest', async (req) => {
    const pc = requireAgent(req);
    const b = body(req);
    if (str(b, 'pcId', 64) !== pc.id) throw errors.forbidden('pcMismatch');
    str(b, 'hwid', 128);
    const locale = optOneOf(b, 'locale', LOCALES);
    const open = openSessionForPc(pc.id);
    if (open) {
      const owner = findUser(open.userId);
      // The desk's guest seat without a code (D-98): signed in at once.
      if (!open.guestCodeHash && owner?.transient && (open.origin === 'cashier' || (open.moves?.length ?? 0) > 0)) {
        if (locale) owner.locale = locale;
        markDirty();
        return authResponse(owner, pc);
      }
      if (open.guestCodeHash && owner?.transient) {
        const code = (optStr(b, 'code', 16) ?? '').trim();
        if (!code) throw errors.validation('code', 'required');
        const at = Date.now();
        const failures = (guestCodeFailures.get(pc.id) ?? []).filter((t) => at - t < CARD_WINDOW_MS);
        if (failures.length >= 5) throw errors.unauthorized('badCredentials', { attemptsLeft: 0 });
        if (sha256Hex(code) !== open.guestCodeHash) {
          failures.push(at);
          guestCodeFailures.set(pc.id, failures);
          throw errors.unauthorized('badCredentials', { attemptsLeft: 5 - failures.length });
        }
        guestCodeFailures.delete(pc.id);
        if (locale) owner.locale = locale;
        markDirty();
        return authResponse(owner, pc);
      }
      throw errors.forbidden('pcOccupied');
    }
    const guest = createGuest(pc, optStr(b, 'displayName', 32), locale);
    return authResponse(guest, pc);
  });

  /**
   * A player's own account from the PC (D-92, beyond the contract), as on the server: only with the owner's
   * `limits.selfSignup` (`403 selfSignupDisabled`), the rules accepted when the club has any, at most 5 accounts per PC
   * an hour (`429 signupLimit`); a member with zero balances, signed in at once like `POST /auth/login`.
   */
  app.post('/auth/register', async (req) => {
    const pc = requireAgent(req);
    const b = body(req);
    if (str(b, 'pcId', 64) !== pc.id) throw errors.forbidden('pcMismatch');
    str(b, 'hwid', 128);
    const c = club();
    if (c.limits.selfSignup !== true) throw errors.forbidden('selfSignupDisabled');
    const displayName = (optStr(b, 'displayName', 64) ?? '').trim();
    if (!displayName) throw errors.validation('displayName', 'required');
    const typed = (optStr(b, 'username', 32) ?? '').trim();
    const loginTaken = (login: string): boolean => db.users.some((u) => u.username.toLowerCase() === login);
    let username: string;
    if (typed) {
      username = phoneDigits(typed) ?? typed.toLowerCase();
      if (username.length < 3) throw errors.validation('username', 'min');
      if (loginTaken(username)) throw errors.validation('username', 'taken');
    } else {
      username = generateLogin(displayName, null, loginTaken);
    }
    const password = typeof b['password'] === 'string' ? b['password'] : '';
    if (!password) throw errors.validation('password', 'required');
    if (password.length < 4 || password.length > 64)
      throw errors.validation('password', password.length < 4 ? 'min' : 'max');
    const gender = genderOf(b);
    // D-107: and the date of birth.
    const birthDate = birthDateOf(b);
    const rules = c.rulesText ?? { ru: '', uz: '', en: '' };
    if ([rules.ru, rules.uz, rules.en].some((r) => (r ?? '').trim()) && optBool(b, 'acceptRules') !== true) {
      throw errors.validation('acceptRules', 'required');
    }
    const at = Date.now();
    const recent = (signups.get(pc.id) ?? []).filter((t) => at - t < SIGNUP_WINDOW_MS);
    if (recent.length >= 5) {
      throw new ApiError('rateLimited', 'Too many accounts were created on this PC', {
        reason: 'signupLimit',
        retryAfterSec: Math.ceil((recent[0]! + SIGNUP_WINDOW_MS - at) / 1000),
      });
    }
    assertPcFree(pc, null);
    const user: UserRecord = {
      id: uuid(),
      username,
      displayName,
      avatarUrl: null,
      role: 'member',
      balance: zero(),
      loyaltyLevel: 0,
      loyaltyPoints: 0,
      createdAt: now(),
      lastSeenAt: now(),
      locale: optOneOf(b, 'locale', LOCALES) ?? 'ru',
      flags: [],
      password,
      pin: null,
      cardId: null,
      loginToken: null,
      bonus: uzs(0),
      muted: false,
      transient: false,
      gender,
      birthDate,
    };
    if (curfewHolds(user) === 'minor' && inCurfewHours())
      throw new ApiError('forbidden', curfewText(), { reason: 'ageRestricted', ...curfewHours() });
    db.users.push(user);
    const phone = phoneDigits(typed) ? typed : '';
    c.clients[user.id] = {
      groupId: null,
      note: '',
      blacklisted: false,
      phone,
      birthYear: Number(birthDate.slice(0, 4)),
    };
    signups.set(pc.id, [...recent, at]);
    markDirty();
    return authResponse(user, pc, { offlineHash: offlineHash(user, password) });
  });

  app.post('/auth/logout', async (req, reply) => {
    const { pc, user } = requireUser(req);
    const reason = oneOf(body(req), 'reason', END_REASONS);
    const s = openSessionForUser(user.id);
    if (s && s.pcId === pc.id) endSession(s, reason);
    revokeUserTokens(user.id, pc.id);
    user.lastSeenAt = now();
    markDirty();
    return reply.code(204).send();
  });

  app.get<{ Params: { userId: string } }>('/users/:userId', async (req) => {
    const { user } = requireUser(req);
    const target =
      user.role === 'admin' ? findUser(req.params.userId) : user.id === req.params.userId ? user : undefined;
    if (!target) throw user.role === 'admin' ? errors.notFound('user') : errors.forbidden('notOwner');
    return publicUser(target);
  });

  app.patch<{ Params: { userId: string } }>('/users/:userId', async (req) => {
    const { user } = requireUser(req, req.params.userId);
    if (user.role === 'guest') throw errors.forbidden('guest');
    const b = body(req);
    const displayName = optStr(b, 'displayName', 32);
    if (displayName !== null && displayName.trim().length < 2) throw errors.validation('displayName', 'min');
    const avatarUrl = optStr(b, 'avatarUrl', 512);
    if (avatarUrl !== null && avatarUrl.length > 0 && !/^https?:\/\//.test(avatarUrl))
      throw errors.validation('avatarUrl', 'format');
    const locale = optOneOf(b, 'locale', LOCALES);
    const pin = optStr(b, 'pin', 6);
    if (pin !== null && !/^\d{4,6}$/.test(pin)) throw errors.validation('pin', 'format');
    // D-107: the player gives the date of birth once; then only the desk changes it.
    const birthDate = b['birthDate'] === undefined || b['birthDate'] === null ? null : birthDateOf(b);
    if (birthDate !== null && user.birthDate) throw errors.forbidden('birthDateLocked');
    if (birthDate !== null) {
      user.birthDate = birthDate;
      const p = profileOf(user.id);
      club().clients[user.id] = { ...p, birthYear: Number(birthDate.slice(0, 4)) };
    }
    if (displayName !== null) user.displayName = displayName.trim();
    if (avatarUrl !== null) user.avatarUrl = avatarUrl.length > 0 ? avatarUrl : null;
    if (locale !== null) user.locale = locale;
    if (pin !== null) user.pin = pin;
    markDirty();
    return publicUser(user);
  });

  /**
   * The player's unlock PIN against the stored one, so a PIN set on one PC unlocks on any: `204` matches, `401
   * badSecret` does not, `404 noPin` when none is set. Counted with the sign-in attempts of the account.
   */
  app.post<{ Params: { userId: string } }>('/users/:userId/pin/verify', async (req, reply) => {
    const { user } = requireUser(req, req.params.userId);
    const pin = str(body(req), 'pin', 6);
    if (!/^\d{4,6}$/.test(pin)) throw errors.validation('pin', 'format');
    if (!user.pin) throw new ApiError('notFound', 'No PIN is set', { what: 'pin', reason: 'noPin' });
    const key = user.username.toLowerCase();
    if (pin !== user.pin) {
      const attempts = (failedAttempts.get(key) ?? 0) + 1;
      failedAttempts.set(key, attempts);
      throw errors.unauthorized('badSecret', { attemptsLeft: Math.max(0, 5 - attempts) });
    }
    failedAttempts.delete(key);
    return reply.code(204).send();
  });

  app.get<{ Params: { userId: string } }>('/users/:userId/stats', async (req) => {
    const { user } = requireUser(req, req.params.userId);
    return db.stats[user.id] ?? { totalHours: 0, sessionsCount: 0, favoriteGames: [], spent: zero(), rank: 0 };
  });

  app.get<{ Params: { userId: string } }>('/users/:userId/achievements', async (req) => {
    const { user } = requireUser(req, req.params.userId);
    return { items: db.achievements[user.id] ?? [] };
  });

  app.get<{ Params: { userId: string } }>('/users/:userId/loyalty', async (req) => {
    const { user } = requireUser(req, req.params.userId);
    return loyaltyOf(user);
  });

  // The member's Shell preferences and favourites (beyond the contract, D-86): what the Agent lays over the PC's own
  // settings at sign-in. A guest has no account to keep them on.
  app.get<{ Params: { userId: string } }>('/users/:userId/prefs', async (req) => {
    const { user } = requireUser(req, req.params.userId);
    if (user.role === 'guest') throw errors.forbidden('guest');
    const prefs = prefsStore()[user.id] ?? {};
    return { ...prefs, favorites: prefs.favorites ?? [] };
  });

  app.put<{ Params: { userId: string } }>('/users/:userId/prefs', async (req) => {
    const { user } = requireUser(req, req.params.userId);
    if (user.role === 'guest') throw errors.forbidden('guest');
    const prefs = readPrefs(body(req));
    prefsStore()[user.id] = prefs;
    markDirty();
    return prefs;
  });
}

type WithPrefs = typeof db & { userPrefs?: Record<string, UserPrefs> };

function prefsStore(): Record<string, UserPrefs> {
  const s = db as WithPrefs;
  s.userPrefs ??= {};
  return s.userPrefs;
}

/** `UserPrefs` as the server checks it (`UserPrefs.Check`): a field left out is "not chosen". */
function readPrefs(b: Record<string, unknown>): UserPrefs {
  const prefs: UserPrefs = {};
  const theme = b['theme'];
  if (theme !== undefined && theme !== null) {
    if (typeof theme !== 'string' || theme.trim().length === 0 || theme.length > 64 || /[\\/:*?"<>|]/.test(theme)) {
      throw errors.validation('theme', 'format');
    }
    prefs.theme = theme;
  }
  const locale = b['locale'];
  if (locale !== undefined && locale !== null) {
    if (typeof locale !== 'string' || !(LOCALES as readonly string[]).includes(locale)) {
      throw errors.validation('locale', 'enum');
    }
    prefs.locale = locale as Locale;
  }
  const volume = b['volume'];
  if (volume !== undefined && volume !== null) {
    if (typeof volume !== 'number' || !Number.isInteger(volume) || volume < 0 || volume > 100) {
      throw errors.validation('volume', 'range');
    }
    prefs.volume = volume;
  }
  for (const key of ['muted', 'uiSounds', 'showMetricsOverlay'] as const) {
    const value = b[key];
    if (value !== undefined && value !== null) {
      if (typeof value !== 'boolean') throw errors.validation(key, 'format');
      prefs[key] = value;
    }
  }
  // D-114: the pointer settings the player chose (speed 1–20, double-click 200–900 ms).
  const mouse = b['mouse'];
  if (mouse !== undefined && mouse !== null) {
    const m = mouse as Record<string, unknown>;
    const enhancePrecision = m['enhancePrecision'];
    if (typeof mouse !== 'object' || typeof enhancePrecision !== 'boolean') throw errors.validation('mouse', 'format');
    const speed = m['speed'];
    if (typeof speed !== 'number' || !Number.isInteger(speed) || speed < 1 || speed > 20) {
      throw errors.validation('mouse.speed', 'range');
    }
    const doubleClickMs = m['doubleClickMs'];
    if (
      typeof doubleClickMs !== 'number' ||
      !Number.isInteger(doubleClickMs) ||
      doubleClickMs < 200 ||
      doubleClickMs > 900
    ) {
      throw errors.validation('mouse.doubleClickMs', 'range');
    }
    prefs.mouse = { speed, enhancePrecision, doubleClickMs };
  }
  const favorites = b['favorites'] ?? [];
  if (!Array.isArray(favorites)) throw errors.validation('favorites', 'format');
  if (favorites.length > 60) throw errors.validation('favorites', 'max');
  if (favorites.some((f) => typeof f !== 'string' || !/^[A-Za-z0-9._:-]{1,64}$/.test(f))) {
    throw errors.validation('favorites', 'format');
  }
  if (new Set(favorites).size !== favorites.length) throw errors.validation('favorites', 'duplicate');
  prefs.favorites = favorites as string[];
  return prefs;
}
