/**
 * Club owner / cashier console API (`/api/v1/admin/*`, next to the counter routes in `admin.ts`): staff sign-in by
 * PIN with roles, shifts with X / Z reports, tariffs and pricing, client groups and profiles, promo codes, the hall map
 * editor, stock, the game catalogue, branding and player features, banners, automation rules, webhooks and reports.
 * Owner-only sections are guarded by {@link requireStaff}. Telegram is banned in the product: no route reads or
 * returns a Telegram field.
 */
import type { FastifyInstance, FastifyRequest } from 'fastify';
import {
  Weekday,
  type ShellFeatures,
  type Tariff,
  type TariffTimeWindow,
  type Transaction,
} from '@clubshell/contracts';

const WEEKDAYS = Object.values(Weekday) as Weekday[];
import {
  applyTransaction,
  warningMinutesOf,
  arr,
  balanceOf,
  body,
  bool,
  db,
  enumOf,
  errors,
  findGame,
  findPc,
  ensureSeatFree,
  macsOf,
  findSession,
  findTariff,
  findUser,
  idempotent,
  int,
  isObject,
  markDirty,
  now,
  obj,
  openSessionForUser,
  optBool,
  optInt,
  optStr,
  publicPc,
  requireAgent,
  seedPolicy,
  settleStatus,
  str,
  uuid,
  uzs,
  type PcRecord,
  type ProductRecord,
  type UserRecord,
  genderOf,
} from '../db.js';
import { validateLook } from '../look.js';
import { PRODUCT_CATEGORIES, liveProducts, productView, voidOf } from './bar.js';
import { gamesVolumeOf, hardwareOf } from '../devices.js';
import { trailerOf, trailerRoutes } from '../trailers.js';
import { generateLogin, phoneDigits } from '../logins.js';
import {
  API_TOPUP,
  counterMethod,
  OWNER_TRANSACTIONS,
  CASH_REASONS,
  CLUB_EVENTS,
  DEFAULT_CONTROL,
  DEFAULT_TOPUP_PROMO,
  DEFAULT_SCREENSAVER,
  DEFAULT_MANUAL_BONUS_LIMIT,
  MANUAL_BONUS_DESCRIPTION,
  MANUAL_BONUS_WITHDRAW_DESCRIPTION,
  type ScreensaverSettings,
  type TopUpPromo,
  club,
  clubHooks,
  drawerNow,
  emit,
  expectedCashOf,
  loyaltyOf,
  mayServicePcs,
  mayWriteOff,
  openShift,
  budgetOf,
  minutesFor,
  profileOf,
  quote,
  shiftView,
  spentOf,
  tariffRule,
  topupBonus,
  totalsSince,
  visitsOf,
  type AutomationRule,
  type ClubConfig,
  type PromoCode,
  type CashMove,
  type DeviceKind,
  type ShiftRecord,
  type StaffRecord,
  type StaffRole,
} from '../club.js';
import { broadcast, pushToUser } from '../ws.js';
import { flagsFor, inContract, record, summaries } from '../control.js';
import { ageOn, birthDateOf, birthdayGift, birthdayStats, parseBirthdayGift } from '../minors.js';
import { operationsPage, shiftReport } from '../operations.js';
import { addClub, network, networkReport } from '../network.js';
import { MAX_CELL, cellTaken, checkRotation, ensureFree, freeCell, hallPlan, readPlan } from '../hall.js';
import { DEFAULT_HEALTH, diagnose, health, updateTicket, type TicketStatus } from '../health.js';

const LEGACY_TOKEN = process.env['MOCK_ADMIN_TOKEN'] ?? 'admin-dev-token';

function bearer(req: FastifyRequest): string {
  const authz = req.headers.authorization;
  return typeof authz === 'string' && authz.startsWith('Bearer ') ? authz.slice(7).trim() : '';
}

/**
 * True when the request comes with the club's API key (an integration, not a person at the desk): the routes that need
 * a cashier — a guest's seat, a payout, a cash move — refuse it with 403 `staffOnly`; its cash top-ups never reach the
 * drawer (`apiCash`).
 */
export function isApiKey(req: FastifyRequest): boolean {
  const token = bearer(req);
  return token !== '' && token === club().apiKey;
}

/** The signed-in staff member; the legacy static token acts as the owner. `role` limits the route to owners. */
export function requireStaff(req: FastifyRequest, role: StaffRole | 'any' = 'any'): StaffRecord {
  const token = bearer(req);
  const c = club();
  let staff: StaffRecord | undefined;
  // The legacy static token and the club's API key (integrations, `Authorization: Bearer ck_…`) act as the owner.
  if (token === LEGACY_TOKEN || (token !== '' && token === c.apiKey)) staff = c.staff.find((s) => s.role === 'owner');
  else {
    const id = c.staffTokens[token];
    staff = id ? c.staff.find((s) => s.id === id && s.active) : undefined;
  }
  if (!staff) throw errors.unauthorized('invalid');
  if (role === 'owner' && staff.role !== 'owner') throw errors.forbidden('ownerOnly');
  return staff;
}

function clientView(u: UserRecord): Record<string, unknown> {
  const p = profileOf(u.id);
  const level = loyaltyOf(u.id);
  return {
    id: u.id,
    username: u.username,
    displayName: u.displayName,
    role: u.role,
    balance: u.balance,
    bonus: u.bonus,
    groupId: p.groupId,
    note: p.note,
    blacklisted: p.blacklisted,
    phone: p.phone,
    birthYear: p.birthYear,
    cardId: u.cardId,
    gender: u.gender ?? null,
    // D-107/D-108: the date of birth, the age on today's date and the minor mark.
    birthDate: u.birthDate ?? null,
    age: u.birthDate ? ageOn(u.birthDate) : null,
    minor: u.birthDate ? (ageOn(u.birthDate) ?? 99) < club().limits.minorAge : null,
    spent: spentOf(u.id),
    visits: visitsOf(u.id),
    level: level.level,
    levelName: level.name,
  };
}

/** A client's sign-in password as the cashier set it: 4-64 characters. */
function passwordOf(b: Record<string, unknown>): string {
  const password = str(b, 'password', 64);
  if (password.length < 4) throw errors.validation('password', 'min');
  return password;
}

/** The card number to bind to `userId` (`null` unbinds); one card belongs to one client. */
function cardOf(b: Record<string, unknown>, userId: string | null): string | null {
  const card = optStr(b, 'cardId', 64)?.trim() || null;
  if (card && db.users.some((u) => u.id !== userId && u.cardId?.toLowerCase() === card.toLowerCase()))
    throw errors.validation('cardId', 'taken');
  return card;
}

/** One row of the counter's client search (`GET /admin/clients/lookup`). */
function lookupView(u: UserRecord): Record<string, unknown> {
  const phone = profileOf(u.id).phone.replace(/\D/g, '');
  const session = openSessionForUser(u.id);
  const pc = session ? findPc(session.pcId) : undefined;
  return {
    id: u.id,
    displayName: u.displayName,
    username: u.username,
    phoneTail: phone ? phone.slice(-4) : null,
    balance: u.balance,
    // The bonus account (D-106).
    bonus: u.bonus,
    cardId: u.cardId,
    playing: pc ? { pcId: pc.id, pcName: pc.name } : null,
    blacklisted: profileOf(u.id).blacklisted,
    birthDate: u.birthDate ?? null,
    minor: u.birthDate ? (ageOn(u.birthDate) ?? 99) < club().limits.minorAge : null,
  };
}

/**
 * How well `u` matches the search, as the server ranks it (−1 — not at all): 0 the exact card or login, 1 a login or a
 * word of the name that starts with it, 2 any substring of the name or login, 3 a run of the phone's digits.
 */
function lookupRank(u: UserRecord, q: string, digits: string | null): number {
  const name = u.displayName.toLowerCase();
  const login = u.username.toLowerCase();
  if (login === q || (u.cardId && u.cardId.toLowerCase() === q)) return 0;
  if (login.startsWith(q) || name.startsWith(q) || name.includes(` ${q}`)) return 1;
  if (login.includes(q) || name.includes(q)) return 2;
  if (digits && profileOf(u.id).phone.replace(/\D/g, '').includes(digits)) return 3;
  return -1;
}

function money(n: number): string {
  return `${Math.round(n / 100).toLocaleString('ru-RU')} сум`;
}

function windows(v: unknown): TariffTimeWindow[] {
  if (!Array.isArray(v)) return [];
  return v.filter(isObject).map((w) => ({
    days: Array.isArray(w['days'])
      ? (w['days'] as unknown[]).filter((d): d is Weekday => typeof d === 'string' && WEEKDAYS.includes(d as Weekday))
      : [],
    from: typeof w['from'] === 'string' ? w['from'] : '00:00',
    to: typeof w['to'] === 'string' ? w['to'] : '23:59',
  }));
}

function tariffFrom(b: Record<string, unknown>, id: string): Tariff {
  const isPackage = bool(b, 'isPackage');
  return {
    id,
    name: str(b, 'name', 64),
    pricePerHour: uzs(int(b, 'pricePerHour', 0, 1_000_000_000)),
    minMinutes: optInt(b, 'minMinutes', 5, 1440) ?? 30,
    maxMinutes: optInt(b, 'maxMinutes', 5, 10_080),
    zones: arr(b, 'zones', 20).filter((z): z is string => typeof z === 'string'),
    timeWindows: windows(b['timeWindows']),
    isPackage,
    packageMinutes: isPackage ? int(b, 'packageMinutes', 5, 10_080) : null,
    packagePrice: isPackage ? uzs(int(b, 'packagePrice', 0, 1_000_000_000)) : null,
  };
}

function bumpCatalog(): void {
  db.catalogVersion = `v${Date.now()}`;
  db.configVersion += 1;
  markDirty();
}

export function clubRoutes(app: FastifyInstance): void {
  trailerRoutes(app, (req) => requireStaff(req, 'owner'));

  // ------------------------------------------------------------------------------------------------ staff & auth
  // `clubCode` and `deviceId` (the console's browser id, D-76) are accepted and ignored: the mock holds one club and has no
  // wrong-PIN limit, so it never answers 429.
  app.post('/admin/login', async (req) => {
    const pin = str(body(req), 'pin', 12);
    const c = club();
    const staff = c.staff.find((s) => s.active && s.pin === pin);
    if (!staff) throw errors.unauthorized('invalidPin');
    const token = `st_${uuid().replace(/-/g, '')}`;
    c.staffTokens[token] = staff.id;
    markDirty();
    const shift = openShift();
    return {
      token,
      staff: {
        id: staff.id,
        name: staff.name,
        role: staff.role,
        pcService: mayServicePcs(staff),
        debtWriteOff: mayWriteOff(staff),
      },
      shift: shift && shiftView(shift),
    };
  });

  /** Signs the staff member out: the token stops working at once. Always 200, so a repeated sign-out is harmless. */
  app.post('/admin/logout', async (req) => {
    const c = club();
    const token = bearer(req);
    if (token && c.staffTokens[token]) {
      delete c.staffTokens[token];
      markDirty();
    }
    return { ok: true };
  });

  app.get('/admin/me', async (req) => {
    const s = requireStaff(req);
    const shift = openShift();
    return {
      staff: { id: s.id, name: s.name, role: s.role, pcService: mayServicePcs(s), debtWriteOff: mayWriteOff(s) },
      shift: shift && shiftView(shift),
    };
  });

  /**
   * Beyond the contract, as the server: a staff member's PIN typed on a club PC before the Agent lets them sign in to their
   * own Windows account (`sys.staffSignIn`). 401 `invalidPin`, 403 `pcService` for a cashier without the owner's mark;
   * the sign-in goes to the journal as `pcCommand` · `serviceSignIn`. The mock has no wrong-PIN limit (never 429).
   */
  app.post<{ Params: { pcId: string } }>('/agents/:pcId/staff/verify', async (req) => {
    const pc = requireAgent(req, req.params.pcId);
    const pin = str(body(req), 'pin', 12);
    if (!/^\d{4,8}$/.test(pin)) throw errors.validation('pin', 'digits4to8');
    const staff = club().staff.find((s) => s.active && s.pin === pin);
    if (!staff) throw errors.unauthorized('invalidPin');
    if (!mayServicePcs(staff)) throw errors.forbidden('pcService');
    record(staff, 'pcCommand', { pcId: pc.id, detail: `${pc.name} · serviceSignIn`, meta: { kind: 'serviceSignIn' } });
    markDirty();
    return { staffId: staff.id, name: staff.name, role: staff.role };
  });

  app.get('/admin/staff', async (req) => {
    requireStaff(req, 'owner');
    return {
      items: club().staff.map(({ pin: _pin, ...s }) => ({
        ...s,
        pcService: mayServicePcs({ pin: _pin, ...s }),
        debtWriteOff: mayWriteOff({ pin: _pin, ...s }),
      })),
    };
  });

  app.post('/admin/staff', async (req) => {
    requireStaff(req, 'owner');
    const b = body(req);
    const role = str(b, 'role', 16) === 'owner' ? 'owner' : 'cashier';
    const pin = str(b, 'pin', 12);
    if (!/^\d{4,8}$/.test(pin)) throw errors.validation('pin', 'digits4to8');
    if (club().staff.some((s) => s.pin === pin)) throw errors.validation('pin', 'taken');
    const rec: StaffRecord = {
      id: uuid(),
      name: str(b, 'name', 64),
      role,
      pin,
      active: true,
      pcService: b['pcService'] === true,
      debtWriteOff: b['debtWriteOff'] === true,
    };
    club().staff.push(rec);
    markDirty();
    return { id: rec.id };
  });

  app.patch<{ Params: { id: string } }>('/admin/staff/:id', async (req) => {
    const me = requireStaff(req, 'owner');
    const s = club().staff.find((x) => x.id === req.params.id);
    if (!s) throw errors.notFound('staff');
    const b = body(req);
    if (typeof b['name'] === 'string') s.name = str(b, 'name', 64);
    if (typeof b['active'] === 'boolean') {
      if (s.id === me.id && !b['active']) throw errors.validation('active', 'self');
      s.active = b['active'];
    }
    if (typeof b['pcService'] === 'boolean') s.pcService = b['pcService'];
    if (typeof b['debtWriteOff'] === 'boolean') s.debtWriteOff = b['debtWriteOff'];
    if (typeof b['pin'] === 'string') {
      const pin = str(b, 'pin', 12);
      if (!/^\d{4,8}$/.test(pin)) throw errors.validation('pin', 'digits4to8');
      s.pin = pin;
      // As the server (D-77): the member's other sessions end; whoever changed their own PIN keeps this one.
      const c = club();
      const own = bearer(req);
      for (const [token, id] of Object.entries(c.staffTokens)) {
        if (id === s.id && token !== own) delete c.staffTokens[token];
      }
    }
    markDirty();
    return { ok: true };
  });

  // ------------------------------------------------------------------------------------------------ shifts
  /** The open shift with its X and the cash its drawer should hold now; the last 30 closed ones. */
  app.get('/admin/shift', async (req) => {
    requireStaff(req);
    const shift = openShift();
    return {
      shift: shift && shiftView(shift),
      x: shift ? totalsSince(shift.openedAt, now(), shift) : null,
      history: club()
        .shifts.filter((s) => s.closedAt !== null)
        .slice(-30)
        .reverse()
        .map(shiftView),
      expectedCash: shift ? drawerNow(shift) : null,
    };
  });

  app.post('/admin/shift/open', async (req) => {
    const me = requireStaff(req);
    if (openShift()) throw errors.conflict('shiftOpen');
    const shift: ShiftRecord = {
      id: uuid(),
      staffId: me.id,
      staffName: me.name,
      openedAt: now(),
      closedAt: null,
      openingCash: int(body(req), 'openingCash', 0, 10_000_000_000),
      closingCash: null,
      totals: null,
      cashMoves: [],
      expectedCash: null,
      closedBy: null,
    };
    club().shifts.push(shift);
    markDirty();
    record(me, 'shiftOpen', { amount: shift.openingCash, detail: me.name, meta: { openingCash: shift.openingCash } });
    return { shift: shiftView(shift) };
  });

  app.post('/admin/shift/close', async (req, reply) => {
    const me = requireStaff(req);
    return idempotent(req, reply, async () => {
      const shift = openShift();
      if (!shift) throw errors.conflict('noShift');
      shift.closedAt = now();
      shift.closingCash = int(body(req), 'closingCash', 0, 10_000_000_000);
      shift.totals = totalsSince(shift.openedAt, shift.closedAt, shift);
      const expected = expectedCashOf(shift.openingCash, shift.totals);
      shift.expectedCash = expected;
      shift.closedBy = me.name;
      markDirty();
      // The shift is already marked closed, so `record` sees no open shift: tag the entry with it explicitly.
      record(me, 'shiftClose', {
        amount: shift.closingCash,
        detail: shift.staffName,
        meta: { expected, counted: shift.closingCash, diff: shift.closingCash - expected },
        shiftId: shift.id,
      });
      const t = shift.totals;
      emit(
        'shiftClosed',
        `${shift.staffName}: сеансы ${money(t.sessions)}, магазин ${money(t.shop)}, ` +
          `бар нал. ${money(t.shopByMethod.cash)}, аннулировано ${t.shopVoidCount} на ${money(t.shopVoids)}, ` +
          `внесено ${money(t.cashIn)}, изъято ${money(t.cashOut)}, выдано гостям ${money(t.payouts)}, ` +
          `касса ${money(shift.closingCash)} (ожидалось ${money(expected)})`,
        { shiftId: shift.id },
      );
      return { status: 200, body: { shift: shiftView(shift), expectedCash: expected } };
    });
  });

  /**
   * Cash into or out of the drawer (beyond the contract, D-40): a reason code and a note (required for `other`), cash
   * only, in the open shift. A cash-out cannot take more than the drawer should hold (409 `cashShort {available}`);
   * with `limits.cashOutOwnerOnly` only the owner takes cash out. The club API key is not a person at the desk.
   */
  app.post('/admin/shift/cash', async (req, reply) => {
    const me = requireStaff(req);
    // Before the key check, as the server: the club API key is refused whatever it sends.
    if (isApiKey(req)) throw errors.forbidden('staffOnly');
    return idempotent(
      req,
      reply,
      async () => {
        const b = body(req);
        const kind = enumOf(b, 'kind', ['in', 'out'] as const);
        const amount = int(b, 'amount', 1, 10_000_000_000);
        const reasonCode = enumOf(b, 'reasonCode', CASH_REASONS);
        const note = optStr(b, 'note', 10_000)?.trim() || null;
        if (note && note.length > 200) throw errors.validation('note', 'max');
        if (reasonCode === 'other' && !note) throw errors.validation('note', 'required');
        if (reasonCode === 'other' && note && note.length < 3) throw errors.validation('note', 'min');
        if (kind === 'out' && club().limits.cashOutOwnerOnly && me.role !== 'owner')
          throw errors.forbidden('ownerOnly');
        const shift = openShift();
        if (!shift) throw errors.conflict('shiftClosed');
        if (kind === 'out') {
          const available = drawerNow(shift);
          if (available < amount) throw errors.conflict('cashShort', { available: uzs(available) });
        }
        const move: CashMove = {
          id: uuid(),
          kind,
          amount,
          reasonCode,
          note,
          at: now(),
          staffId: me.id,
          staffName: me.name,
        };
        shift.cashMoves.push(move);
        markDirty();
        record(me, kind === 'in' ? 'cashIn' : 'cashOut', {
          amount,
          detail: note ?? reasonCode,
          meta: { reasonCode, note, movementId: move.id },
        });
        const { staffId: _staff, ...movement } = move;
        return { status: 200, body: { movement, expectedCash: drawerNow(shift) } };
      },
      { keyRequired: true },
    );
  });

  /**
   * The shift's operations feed (beyond the contract, D-43): its journal newest first, a paid seat as one row, and
   * the open shift's money (D-83). A cashier reads the open shift and the last closed one, the owner any.
   */
  app.get<{ Querystring: { shiftId?: string; before?: string; limit?: string; kinds?: string; owner?: string } }>(
    '/admin/shift/operations',
    async (req) => {
      const me = requireStaff(req);
      return operationsPage(me, req.query);
    },
  );

  /** The shift's full report (beyond the contract, D-116): the feed's access rule. */
  app.get<{ Params: { shiftId: string } }>('/admin/shift/:shiftId/report', async (req) => {
    const me = requireStaff(req);
    return shiftReport(me, req.params.shiftId);
  });

  // ------------------------------------------------------------------------------------------------ settings doc
  /** D-93: the owner's pictures, as the server keeps them — PNG/JPEG/WebP/GIF by their bytes, at most 5 MB. */
  app.post<{ Querystring: { kind?: string } }>('/admin/media', async (req, reply) => {
    requireStaff(req, 'owner');
    const kind = req.query.kind || 'other';
    if (!['logo', 'wallpaper', 'banner', 'screensaver', 'other'].includes(kind))
      throw errors.validation('kind', 'enum');
    const bytes = Buffer.isBuffer(req.body) ? req.body : Buffer.alloc(0);
    if (bytes.length === 0) throw errors.validation('file', 'required');
    if (bytes.length > 5 * 1024 * 1024) throw errors.validation('file', 'max');
    const type = sniffPicture(bytes);
    if (!type) throw errors.validation('file', 'format');
    const id = uuid();
    MEDIA.set(id, { type, bytes });
    reply.code(201);
    return { id, url: `/api/v1/media/${id}`, contentType: type, size: bytes.length };
  });

  app.get<{ Params: { id: string } }>('/media/:id', async (req, reply) => {
    const m = MEDIA.get(req.params.id);
    if (!m) throw errors.notFound('media');
    reply
      .header('Cache-Control', 'public, max-age=31536000, immutable')
      .header('X-Content-Type-Options', 'nosniff')
      .type(m.type);
    return m.bytes;
  });

  /** Everything the owner edits on the "Клуб" pages, minus secrets: the API key has its own owner-only route. */
  app.get('/admin/club', async (req) => {
    requireStaff(req);
    const c = club();
    return {
      branding: c.branding,
      features: c.features,
      zones: c.zones,
      pricing: c.pricing,
      groups: c.groups,
      bonusTiers: c.bonusTiers,
      promoCodes: c.promoCodes,
      happyHours: c.happyHours,
      loyalty: c.loyalty,
      // As the server: guest postpaid at the desk is on unless the owner turned it off.
      limits: {
        ...c.limits,
        guestPostpaid: c.limits.guestPostpaid ?? true,
        selfSignup: c.limits.selfSignup ?? false,
        // D-108: the curfew is on, 22:00–06:00, unless the owner changed it.
        minorCurfewEnabled: c.limits.minorCurfewEnabled ?? true,
        minorCurfewEnd: c.limits.minorCurfewEnd ?? '06:00',
        // D-112: the PCs' browsers always private unless the owner turned it off.
        browserIncognito: c.limits.browserIncognito ?? true,
        // D-127: AMD's and Intel's panels for players only once the owner turned it on.
        gpuPanelOtherVendors: c.limits.gpuPanelOtherVendors ?? false,
        // D-129: a cashier credits a bonus by hand only once the owner allows it, up to 50 000 сум (0 — no cap).
        cashierManualBonus: c.limits.cashierManualBonus ?? false,
        cashierManualBonusLimit: c.limits.cashierManualBonusLimit ?? DEFAULT_MANUAL_BONUS_LIMIT,
      },
      catalog: c.catalog,
      banners: c.banners,
      rulesText: c.rulesText,
      stock: c.stock,
      topUpPromo: c.topUpPromo ?? DEFAULT_TOPUP_PROMO,
      screensaver: c.screensaver ?? DEFAULT_SCREENSAVER,
      automation: c.automation,
      // D-107: the birthday gift, the off example until the owner turns it on.
      birthdayGift: { ...birthdayGift(), ...birthdayStats() },
      notifications: { bigTopupAt: c.notifications.bigTopupAt },
      webhooks: c.webhooks,
      control: c.control,
      events: CLUB_EVENTS,
    };
  });

  /** Partial update of the settings doc: any top-level key present in the body replaces the stored one. */
  app.patch('/admin/club', async (req) => {
    requireStaff(req, 'owner');
    const b = body(req);
    const c = club();
    const keys = [
      'branding',
      'features',
      'zones',
      'pricing',
      'groups',
      'bonusTiers',
      'happyHours',
      'loyalty',
      'limits',
      'catalog',
      'banners',
      'rulesText',
      'stock',
      'webhooks',
    ] as const;
    // The limits beyond the contract are read by every price and the cash desk: refused, as by the server, when of
    // the wrong kind (debt limits whole tiyin ≥ 0, the two switches booleans; null or absent is fine).
    if (isObject(b['limits'])) {
      const limits = b['limits'];
      for (const name of ['guestDebtLimit', 'memberDebtLimit', 'cashierManualBonusLimit']) {
        const v = limits[name];
        if (v === undefined || v === null) continue;
        if (typeof v !== 'number' || !Number.isSafeInteger(v)) throw errors.validation(`limits.${name}`, 'format');
        if (v < 0) throw errors.validation(`limits.${name}`, 'min');
      }
      for (const name of [
        'guestPostpaid',
        'cashOutOwnerOnly',
        'selfSignup',
        'minorCurfewEnabled',
        'browserIncognito',
        'gpuPanelOtherVendors',
        'cashierManualBonus',
      ]) {
        const v = limits[name];
        if (v !== undefined && v !== null && typeof v !== 'boolean')
          throw errors.validation(`limits.${name}`, 'format');
      }
      // D-109: the low-time marks, whole minutes 1..120, at most 8.
      const marks = limits['warningMinutes'];
      if (marks !== undefined && marks !== null) {
        if (!Array.isArray(marks) || marks.some((m) => typeof m !== 'number' || !Number.isInteger(m)))
          throw errors.validation('limits.warningMinutes', 'format');
        if ((marks as number[]).some((m) => m < 1)) throw errors.validation('limits.warningMinutes', 'min');
        if (marks.length > 8 || (marks as number[]).some((m) => m > 120))
          throw errors.validation('limits.warningMinutes', 'max');
      }
      const end = limits['minorCurfewEnd'];
      if (end !== undefined && end !== null && (typeof end !== 'string' || !/^\d{2}:\d{2}$/.test(end)))
        throw errors.validation('limits.minorCurfewEnd', 'format');
    }
    if ('birthdayGift' in b) c.birthdayGift = parseBirthdayGift(b['birthdayGift']);
    // The player-screen designer (D-105), refused field by field as by the server.
    if ('branding' in b) validateLook(b['branding']);
    if ('topUpPromo' in b) c.topUpPromo = parseTopUpPromo(b['topUpPromo']);
    if ('promoCodes' in b) syncPromoCodes(c, b['promoCodes']);
    if ('screensaver' in b) c.screensaver = parseScreensaver(b['screensaver']);
    const selfSignupBefore = c.limits.selfSignup === true;
    const marksBefore = warningMinutesOf(c.limits.warningMinutes).join(',');
    const incognitoBefore = c.limits.browserIncognito !== false;
    const gpuOthersBefore = c.limits.gpuPanelOtherVendors === true;
    for (const k of keys) {
      if (k in b) (c as unknown as Record<string, unknown>)[k] = b[k];
    }
    // The self-signup switch (D-92) reaches the PCs with their config, as on the server.
    if ((c.limits.selfSignup === true) !== selfSignupBefore) bumpCatalog();
    // ... and so do the low-time marks (session.warningMinutes, D-109).
    else if (warningMinutesOf(c.limits.warningMinutes).join(',') !== marksBefore) bumpCatalog();
    // ... and so does the browser switch (games.browser.incognito, D-112).
    else if ((c.limits.browserIncognito !== false) !== incognitoBefore) bumpCatalog();
    // ... and so does the AMD / Intel panel switch (games.gpuPanel.otherVendorsForPlayers, D-127).
    else if ((c.limits.gpuPanelOtherVendors === true) !== gpuOthersBefore) bumpCatalog();
    if ('control' in b) {
      // Thresholds must stay usable numbers whatever the client sent.
      const n = (v: unknown, fallback: number, min: number, max: number): number =>
        typeof v === 'number' && Number.isFinite(v) ? Math.min(max, Math.max(min, Math.round(v))) : fallback;
      const raw = isObject(b['control']) ? (b['control'] as Record<string, unknown>) : {};
      const cur = { ...DEFAULT_CONTROL, ...c.control };
      c.control = {
        earlyEndMinutes: n(raw['earlyEndMinutes'], cur.earlyEndMinutes, 1, 120),
        earlyEndsPerShift: n(raw['earlyEndsPerShift'], cur.earlyEndsPerShift, 1, 50),
        discountPct: n(raw['discountPct'], cur.discountPct, 1, 100),
        sameClientTopups: n(raw['sameClientTopups'], cur.sameClientTopups, 2, 50),
        shortfallFrom: n(raw['shortfallFrom'], cur.shortfallFrom, 0, 1_000_000_000),
      };
    }
    if ('automation' in b && Array.isArray(b['automation'])) {
      c.automation = (b['automation'] as AutomationRule[]).map((r) => ({
        ...r,
        id: r.id || uuid(),
        fired: r.fired ?? 0,
        lastFiredAt: r.lastFiredAt ?? null,
      }));
    }
    if ('notifications' in b) {
      // Only the big top-up threshold; Telegram fields an older console still sends are ignored.
      const n = obj(b, 'notifications');
      c.notifications = {
        bigTopupAt: typeof n['bigTopupAt'] === 'number' ? n['bigTopupAt'] : c.notifications.bigTopupAt,
      };
    }
    if ('features' in b || 'branding' in b || 'catalog' in b || 'rulesText' in b || 'banners' in b) bumpCatalog();
    markDirty();
    return { ok: true };
  });

  /** The club API key acts as an owner token, so only the owner reads it (a cashier gets 403). */
  app.get('/admin/club/api-key', async (req) => {
    requireStaff(req, 'owner');
    return { apiKey: club().apiKey };
  });

  app.post('/admin/club/api-key', async (req) => {
    requireStaff(req, 'owner');
    club().apiKey = `ck_${uuid().replace(/-/g, '')}`;
    markDirty();
    return { apiKey: club().apiKey };
  });

  // ------------------------------------------------------------------------------------------------ tariffs
  app.get('/admin/tariffs', async (req) => {
    requireStaff(req);
    return { items: db.tariffs };
  });

  app.post('/admin/tariffs', async (req) => {
    requireStaff(req, 'owner');
    const t = tariffFrom(body(req), uuid());
    db.tariffs.push(t);
    markDirty();
    return { tariff: t };
  });

  app.put<{ Params: { id: string } }>('/admin/tariffs/:id', async (req) => {
    requireStaff(req, 'owner');
    const i = db.tariffs.findIndex((t) => t.id === req.params.id);
    if (i < 0) throw errors.notFound('tariff');
    db.tariffs[i] = tariffFrom(body(req), req.params.id);
    markDirty();
    return { tariff: db.tariffs[i] };
  });

  app.delete<{ Params: { id: string } }>('/admin/tariffs/:id', async (req) => {
    requireStaff(req, 'owner');
    db.tariffs = db.tariffs.filter((t) => t.id !== req.params.id);
    markDirty();
    return { ok: true };
  });

  /**
   * Price preview the cashier sees before opening time: base, weekday percent, the discount that applies, the minutes
   * priced (a package's own) and the `rule` that stops selling it on this PC now (`tariffZone` | `tariffTime` | null).
   */
  app.post('/admin/quote', async (req) => {
    requireStaff(req);
    const b = body(req);
    const tariff = findTariff(str(b, 'tariffId', 64));
    const pc = findPc(str(b, 'pcId', 64));
    if (!tariff) throw errors.notFound('tariff');
    if (!pc) throw errors.notFound('pc');
    const userId = optStr(b, 'userId', 64);
    const amount = budgetOf(b, true);
    if (amount !== null && !tariff.isPackage) {
      // An extension's quote names its session: the tariff's maximum counts the minutes it already bought (D-90).
      const sessionId = optStr(b, 'sessionId', 64);
      const session = sessionId ? findSession(sessionId) : undefined;
      if (sessionId && !session) throw errors.notFound('session');
      const { minutes, priced } = minutesFor(
        tariff,
        amount,
        userId,
        pc.zone,
        session ? Math.floor(session.purchasedSec / 60) : 0,
      );
      return { ...priced, rule: tariffRule(tariff, pc.zone), minutes };
    }
    const minutes = tariff.isPackage ? (tariff.packageMinutes ?? 60) : int(b, 'minutes', 5, 1440);
    return { ...quote(tariff, minutes, userId, pc.zone), rule: tariffRule(tariff, pc.zone), minutes };
  });

  // ------------------------------------------------------------------------------------------------ clients
  /**
   * The counter's client search: at most 8, best first. `q` matches the name or login (any case), any run of the phone's
   * digits ("4521" finds +998 90 123 45 21) or the exact card; under 2 characters — the clients active last. Guests
   * and staff accounts are not clients.
   */
  app.get<{ Querystring: { q?: string } }>('/admin/clients/lookup', async (req) => {
    requireStaff(req);
    const q = (req.query.q ?? '').trim().toLowerCase();
    const pool = db.users.filter((u) => !u.transient && u.role !== 'admin' && u.role !== 'guest');
    // The last sign of life (a sign-in or a wallet movement): the recent list, and the tie-break of equal matches.
    const lastTx = new Map<string, string>();
    for (const tx of db.transactions) {
      if (tx.createdAt > (lastTx.get(tx.userId) ?? '')) lastTx.set(tx.userId, tx.createdAt);
    }
    const active = (u: UserRecord): string => {
      const seen = u.lastSeenAt ?? u.createdAt;
      const tx = lastTx.get(u.id) ?? '';
      return tx > seen ? tx : seen;
    };
    const byActivity = (a: UserRecord, b: UserRecord): number =>
      active(b).localeCompare(active(a)) || a.id.localeCompare(b.id);
    if (q.length < 2) return { items: [...pool].sort(byActivity).slice(0, 8).map(lookupView) };
    // Digits typed with phone punctuation only ("90 123-45-21") search the phone.
    const digits = /\d/.test(q) && /^[\d\s+()-]+$/.test(q) ? q.replace(/\D/g, '') : null;
    const items = pool
      .map((u) => ({ u, rank: lookupRank(u, q, digits) }))
      .filter((x) => x.rank >= 0)
      .sort((a, b) => a.rank - b.rank || byActivity(a.u, b.u))
      .slice(0, 8)
      .map((x) => lookupView(x.u));
    return { items };
  });

  app.get<{ Querystring: { q?: string } }>('/admin/clients', async (req) => {
    requireStaff(req);
    const q = (req.query.q ?? '').trim().toLowerCase();
    const items = db.users
      .filter((u) => !u.transient && u.role !== 'admin')
      .filter(
        (u) =>
          !q ||
          u.displayName.toLowerCase().includes(q) ||
          u.username.toLowerCase().includes(q) ||
          profileOf(u.id).phone.includes(q),
      )
      .map(clientView);
    return { items };
  });

  /**
   * Registers a client with the password (the console generates a temporary one) and card they sign in with. Only the
   * name is required (D-92): without a login one is made from the phone or the name, as the server makes it.
   */
  app.post('/admin/clients', async (req) => {
    requireStaff(req);
    const b = body(req);
    const displayName = str(b, 'displayName', 64);
    const typed = typeof b['username'] === 'string' ? b['username'].trim() : '';
    const loginTaken = (login: string): boolean => db.users.some((u) => u.username.toLowerCase() === login);
    let username: string;
    if (typed) {
      // As the server: a typed login is 3–32 characters; a phone number is kept as its digits.
      username = phoneDigits(typed) ?? typed.toLowerCase();
      if (username.length > 32) throw errors.validation('username', 'max');
      if (username.length < 3) throw errors.validation('username', 'min');
      if (loginTaken(username)) throw errors.validation('username', 'taken');
    } else {
      username = generateLogin(displayName, optStr(b, 'phone', 32), loginTaken);
    }
    const gender = genderOf(b);
    // D-107: and the date of birth.
    const birthDate = birthDateOf(b);
    // No password sent: nobody knows one until the desk sets one (the console always sends one, D-103).
    const password = b['password'] === undefined || b['password'] === null ? uuid() : passwordOf(b);
    const cardId = cardOf(b, null);
    const template = db.users.find((u) => u.role === 'member') as UserRecord;
    const user: UserRecord = {
      ...template,
      id: uuid(),
      username,
      displayName,
      role: 'member',
      balance: uzs(0),
      bonus: uzs(0),
      password,
      pin: null,
      cardId,
      loginToken: null,
      avatarUrl: null,
      createdAt: now(),
      transient: false,
      muted: false,
      gender,
      birthDate,
    };
    db.users.push(user);
    club().clients[user.id] = {
      groupId: optStr(b, 'groupId', 64),
      note: '',
      blacklisted: false,
      phone: optStr(b, 'phone', 32) ?? '',
      birthYear: Number(birthDate.slice(0, 4)),
    };
    markDirty();
    return { client: clientView(user) };
  });

  app.patch<{ Params: { id: string } }>('/admin/clients/:id', async (req) => {
    const me = requireStaff(req);
    const user = findUser(req.params.id);
    if (!user) throw errors.notFound('user');
    const b = body(req);
    const p = { ...profileOf(user.id) };
    const groupBefore = p.groupId;
    const blacklistedBefore = p.blacklisted;
    if ('groupId' in b) p.groupId = optStr(b, 'groupId', 64);
    if ('note' in b) p.note = optStr(b, 'note', 2000) ?? '';
    if ('phone' in b) p.phone = optStr(b, 'phone', 32) ?? '';
    if ('birthYear' in b) p.birthYear = optInt(b, 'birthYear', 1900, 2100);
    if ('blacklisted' in b) {
      if (me.role !== 'owner') throw errors.forbidden('ownerOnly');
      p.blacklisted = bool(b, 'blacklisted');
    }
    if (typeof b['displayName'] === 'string') user.displayName = str(b, 'displayName', 64);
    if ('gender' in b) user.gender = genderOf(b);
    // D-107: never cleared; every change is journaled (the curfew rests on it).
    if ('birthDate' in b) {
      const birthDate = birthDateOf(b);
      if (birthDate !== user.birthDate) {
        record(me, 'clientBirthDate', {
          userId: user.id,
          detail: `${user.displayName} · ${user.birthDate ?? '—'} → ${birthDate}`,
          meta: { before: user.birthDate ?? null, after: birthDate, clientName: user.displayName },
        });
        user.birthDate = birthDate;
        p.birthYear = Number(birthDate.slice(0, 4));
      }
    }
    club().clients[user.id] = p;
    markDirty();
    if (p.groupId !== groupBefore) {
      const group = club().groups.find((g) => g.id === p.groupId);
      record(me, 'clientGroup', {
        userId: user.id,
        detail: `${user.displayName} → ${group?.name ?? '—'}`,
        meta: {
          groupId: p.groupId,
          groupName: group?.name ?? null,
          discountPct: group?.discountPct ?? 0,
          clientName: user.displayName,
        },
      });
    }
    if (p.blacklisted !== blacklistedBefore) {
      record(me, 'blacklist', { userId: user.id, detail: user.displayName, meta: { blacklisted: p.blacklisted } });
    }
    return { client: clientView(user) };
  });

  /** Sets a new sign-in password for a client: typed or generated at the desk, permanent (D-103). */
  app.post<{ Params: { id: string } }>('/admin/clients/:id/password', async (req) => {
    const me = requireStaff(req);
    const user = findUser(req.params.id);
    if (!user || user.transient) throw errors.notFound('user');
    user.password = passwordOf(body(req));
    markDirty();
    record(me, 'clientPassword', { userId: user.id, detail: user.displayName });
    return { ok: true };
  });

  /**
   * D-94: the owner deletes a settled client (no session, nothing on the balance), as the server. D-102: `?writeOff=` the
   * very balance shown writes it off and deletes anyway.
   */
  app.delete<{ Params: { id: string }; Querystring: { writeOff?: string } }>('/admin/clients/:id', async (req) => {
    const me = requireStaff(req, 'owner');
    const user = findUser(req.params.id);
    if (!user || user.transient) throw errors.notFound('user');
    if (db.sessions.some((x) => x.userId === user.id && x.state !== 'ended' && x.state !== 'idle'))
      throw errors.conflict('playing');
    const writeOff = req.query.writeOff === undefined ? null : Number(req.query.writeOff);
    if (writeOff !== null && !Number.isInteger(writeOff)) throw errors.validation('writeOff', 'format');
    const balance = user.balance.amount;
    // The bonus account is no money (D-106): it never holds a delete back and goes with the client.
    if (balance !== 0 && writeOff !== balance)
      throw errors.conflict('balance', { balance: { ...user.balance }, bonus: { ...user.bonus } });
    // The mock keeps no journal of deletes (the server's `clientDelete` carries the amount written off).
    void me;
    db.users = db.users.filter((u) => u.id !== user.id);
    markDirty();
    return { ok: true };
  });

  /** Binds a club card to a client (`cardId: null` unbinds it). */
  app.post<{ Params: { id: string } }>('/admin/clients/:id/card', async (req) => {
    const me = requireStaff(req);
    const user = findUser(req.params.id);
    if (!user || user.transient) throw errors.notFound('user');
    user.cardId = cardOf(body(req), user.id);
    markDirty();
    record(me, 'clientCard', {
      userId: user.id,
      detail: `${user.displayName} · ${user.cardId ?? '—'}`,
      meta: { cardId: user.cardId },
    });
    return { client: clientView(user) };
  });

  app.get<{ Params: { id: string } }>('/admin/clients/:id/transactions', async (req) => {
    requireStaff(req);
    return { items: db.transactions.filter((t) => t.userId === req.params.id).slice(0, 100) };
  });

  // ------------------------------------------------------------------------------------------------ promo codes
  /** Redeems a promo code for a client at the counter (bonus credit). */
  app.post('/admin/promo/redeem', async (req, reply) => {
    const me = requireStaff(req);
    return idempotent(req, reply, async () => {
      const b = body(req);
      const user = findUser(str(b, 'userId', 64));
      if (!user) throw errors.notFound('user');
      const code = club().promoCodes.find((p) => p.code.toUpperCase() === str(b, 'code', 32).toUpperCase());
      if (!code) throw errors.notFound('promo');
      if (code.expiresAt && Date.parse(code.expiresAt) <= Date.now()) throw errors.validation('code', 'expired');
      if (code.usesLeft !== null && code.usesLeft <= 0) throw errors.validation('code', 'exhausted');
      if (code.kind !== 'bonus') throw errors.validation('code', 'discountAtCheckout');
      // One redeem per client, as the server's `promo_redemptions` key (code, client).
      const redemptions = (club().promoRedemptions ??= {});
      const who = (redemptions[code.code.toUpperCase()] ??= []);
      if (who.includes(user.id)) throw errors.validation('code', 'exhausted');
      who.push(user.id);
      applyTransaction(user, 'bonus', uzs(code.value), `Промокод ${code.code}`, null);
      code.used += 1;
      if (code.usesLeft !== null) code.usesLeft -= 1;
      markDirty();
      pushToUser(user.id, 'walletUpdated', balanceOf(user));
      record(me, 'promoRedeem', {
        userId: user.id,
        amount: code.value,
        detail: `${user.displayName} · ${code.code}`,
        meta: { code: code.code },
      });
      // D-106: the code went to the bonus account (beyond the contract).
      return { status: 200, body: { balance: user.balance, bonusBalance: user.bonus } };
    });
  });

  // ------------------------------------------------------------------------------------------------ hall map
  app.get('/admin/pcs', async (req) => {
    requireStaff(req);
    const c = club();
    return {
      items: db.pcs.map((p) => ({
        ...publicPc(p),
        x: p.x,
        y: p.y,
        rotation: p.rotation ?? 0,
        device: c.devices[p.id] ?? 'pc',
        hardware: hardwareOf(p),
        metrics: p.metrics.at(-1) ?? null,
        gamesVolume: gamesVolumeOf(p),
        stateless: p.stateless ?? false,
        // D-110, beyond the contract: a pending PC, the PC it probably duplicates, the MAC its Agent reported.
        approved: p.approved ?? true,
        duplicateOf: p.duplicateOf ?? null,
        macAddress: p.macAddress,
      })),
      zones: c.zones,
      plan: hallPlan(),
    };
  });

  /**
   * One save for a moved group (SHELL_CHANGES 94): the whole batch is checked first — no two of it in one cell, no cell
   * held by a PC outside it (`409 cellTaken`) — then written.
   */
  app.patch('/admin/pcs/layout', async (req) => {
    requireStaff(req, 'owner');
    const b = body(req);
    if (!Array.isArray(b['items'])) throw errors.validation('items', 'required');
    const items = (b['items'] as Record<string, unknown>[]).map((it, i) => {
      const pc = typeof it['id'] === 'string' ? findPc(it['id']) : undefined;
      const x = it['x'];
      const y = it['y'];
      if (typeof x !== 'number' || !Number.isInteger(x) || x < 0 || x > MAX_CELL)
        throw errors.validation(`items[${i}].x`, 'range');
      if (typeof y !== 'number' || !Number.isInteger(y) || y < 0 || y > MAX_CELL)
        throw errors.validation(`items[${i}].y`, 'range');
      const rotation = checkRotation(it['rotation'], `items[${i}].rotation`);
      if (!pc) throw errors.notFound('pc');
      return { pc, x, y, rotation };
    });
    if (items.length === 0) throw errors.validation('items', 'min');
    const ids = new Set(items.map((i) => i.pc.id));
    if (ids.size !== items.length) throw errors.validation('items', 'duplicate');
    const cells = new Map<string, string>();
    for (const it of items) {
      const key = `${it.x},${it.y}`;
      const first = cells.get(key);
      if (first) throw cellTaken(first, it.x, it.y);
      cells.set(key, it.pc.id);
    }
    for (const it of items) {
      const other = db.pcs.find((p) => !ids.has(p.id) && p.x === it.x && p.y === it.y);
      if (other) throw cellTaken(other.id, it.x, it.y);
    }
    for (const it of items) {
      it.pc.x = it.x;
      it.pc.y = it.y;
      if (it.rotation !== null) it.pc.rotation = it.rotation;
    }
    markDirty();
    return { ok: true, count: items.length };
  });

  /** The club's hall plan (SHELL_CHANGES 94): grid size, objects, zone areas; DELETE clears it. */
  app.put('/admin/pcs/plan', async (req) => {
    requireStaff(req, 'owner');
    const plan = readPlan(body(req));
    club().hallPlan = plan;
    markDirty();
    return { ok: true, plan };
  });

  app.delete('/admin/pcs/plan', async (req) => {
    requireStaff(req, 'owner');
    club().hallPlan = null;
    markDirty();
    return { ok: true, plan: null };
  });

  app.patch<{ Params: { pcId: string } }>('/admin/pcs/:pcId', async (req) => {
    requireStaff(req, 'owner');
    const pc = findPc(req.params.pcId);
    if (!pc) throw errors.notFound('pc');
    const b = body(req);
    ensureSeatFree(
      typeof b['number'] === 'number' ? int(b, 'number', 1, 9999) : null,
      typeof b['name'] === 'string' ? str(b, 'name', 32) : null,
      pc.id,
    );
    if (typeof b['zone'] === 'string') pc.zone = str(b, 'zone', 32);
    if (typeof b['name'] === 'string') pc.name = str(b, 'name', 32);
    if (typeof b['number'] === 'number') pc.number = int(b, 'number', 1, 9999);
    if (typeof b['x'] === 'number' || typeof b['y'] === 'number') {
      const x = typeof b['x'] === 'number' ? int(b, 'x', 0, 200) : pc.x;
      const y = typeof b['y'] === 'number' ? int(b, 'y', 0, 200) : pc.y;
      ensureFree(x, y, pc.id);
      pc.x = x;
      pc.y = y;
    }
    const rotation = checkRotation(b['rotation']);
    if (rotation !== null) pc.rotation = rotation;
    if (typeof b['device'] === 'string') club().devices[pc.id] = str(b, 'device', 16) as DeviceKind;
    if (typeof b['stateless'] === 'boolean') pc.stateless = b['stateless'];
    if (typeof b['maintenance'] === 'boolean') {
      // Back from maintenance the status is derived again: a registered PC not heard from yet is offline. maintenance:false
      // is also the owner's approval of a pending PC (D-7).
      if (!b['maintenance']) pc.approved = true;
      pc.status = b['maintenance'] ? 'maintenance' : 'free';
      if (!b['maintenance']) settleStatus(pc);
    }
    markDirty();
    broadcast('pcStatusChanged', { pcId: pc.id, status: pc.status });
    return { pc: publicPc(pc) };
  });

  /**
   * The club's PC policy (beyond the contract, SHELL_CHANGES 27), owner only: the policy the Agents get, `custom` once
   * the owner saved one. A save takes the sections of a `Policy` (version and `updatedAt` are the server's), a delete goes
   * back to the seed; both bump the version, which the Agents see in their next heartbeat.
   */
  app.get('/admin/policy', async (req) => {
    requireStaff(req, 'owner');
    return { policy: db.policy, custom: db.policyCustom ?? false };
  });

  app.put('/admin/policy', async (req) => {
    requireStaff(req, 'owner');
    const b = body(req);
    for (const key of Object.keys(db.policy)) {
      if (key !== 'version' && key !== 'updatedAt' && !isObject(b[key])) throw errors.validation(key, 'required');
    }
    const mode = (b['processAllowlist'] as Record<string, unknown>)['mode'];
    if (mode !== 'allow' && mode !== 'deny') throw errors.validation('processAllowlist.mode', 'enum');
    db.policy = { ...(b as unknown as typeof db.policy), version: db.policy.version + 1, updatedAt: now() };
    db.policyCustom = true;
    markDirty();
    return { policy: db.policy, custom: true };
  });

  app.delete('/admin/policy', async (req) => {
    requireStaff(req, 'owner');
    db.policy = { ...seedPolicy(), version: db.policy.version + 1, updatedAt: now() };
    db.policyCustom = false;
    markDirty();
    return { policy: db.policy, custom: false };
  });

  /** Adds a seat or a device (console, VR…) to the hall. */
  app.post('/admin/pcs', async (req) => {
    requireStaff(req, 'owner');
    const b = body(req);
    const number = int(b, 'number', 1, 9999);
    const device = (optStr(b, 'device', 16) ?? 'pc') as DeviceKind;
    const ox = optInt(b, 'x', 0, 200);
    const oy = optInt(b, 'y', 0, 200);
    const cell = ox !== null && oy !== null ? { x: ox, y: oy } : freeCell();
    const name =
      optStr(b, 'name', 32) ?? `${device === 'pc' ? 'PC' : device.toUpperCase()}-${String(number).padStart(2, '0')}`;
    ensureSeatFree(number, name);
    ensureFree(cell.x, cell.y);
    const rec: PcRecord = {
      ...(db.pcs[0] as PcRecord),
      id: uuid(),
      name,
      zone: str(b, 'zone', 32),
      number,
      x: cell.x,
      y: cell.y,
      rotation: checkRotation(b['rotation']) ?? 0,
      hwid: null,
      ipAddress: '0.0.0.0',
      status: 'offline',
      currentSessionId: null,
      machineName: null,
      macAddress: null,
      signingSecret: null,
      hardware: null,
      metrics: [],
      lastHeartbeatAt: now(),
      approved: true,
      machineGuid: null,
      macAddresses: [],
      duplicateOf: null,
    };
    db.pcs.push(rec);
    club().devices[rec.id] = device;
    markDirty();
    return { pc: publicPc(rec) };
  });

  app.delete<{ Params: { pcId: string } }>('/admin/pcs/:pcId', async (req) => {
    requireStaff(req, 'owner');
    const pc = findPc(req.params.pcId);
    if (!pc) throw errors.notFound('pc');
    if (pc.status === 'busy') throw errors.conflict('pcBusy');
    db.pcs = db.pcs.filter((p) => p.id !== pc.id);
    for (const p of db.pcs) if (p.duplicateOf === pc.id) p.duplicateOf = null;
    markDirty();
    return { ok: true };
  });

  /**
   * D-110, beyond the contract, as the server: the PC `pcId` duplicates `intoPcId` (one machine registered twice). The kept
   * PC takes the duplicate's machine — HWID, machine identity, inventory, versions — and keeps its seat, name, zone, place
   * and approval; its tokens are revoked, its secret cleared (the duplicate's Agent gets credentials at its next
   * registration). The duplicate goes. `400 intoPcId required|same`, `404 pc`, `409 pcBusy` while either has a session.
   */
  app.post<{ Params: { pcId: string } }>('/admin/pcs/:pcId/merge', async (req) => {
    requireStaff(req, 'owner');
    const into = str(body(req), 'intoPcId', 64);
    if (into === req.params.pcId) throw errors.validation('intoPcId', 'same');
    const duplicate = findPc(req.params.pcId);
    const kept = findPc(into);
    if (!duplicate || !kept) throw errors.notFound('pc');
    if (duplicate.currentSessionId || kept.currentSessionId) throw errors.conflict('pcBusy');
    if (duplicate.hwid !== null) {
      kept.hwid = duplicate.hwid;
      kept.machineGuid = duplicate.machineGuid ?? kept.machineGuid ?? null;
      kept.macAddress = duplicate.macAddress ?? kept.macAddress;
      kept.macAddresses = [...new Set([...macsOf(duplicate), ...macsOf(kept)])].slice(0, 16);
      kept.machineName = duplicate.machineName;
      kept.ipAddress = duplicate.ipAddress;
      kept.hardware = duplicate.hardware ?? kept.hardware;
      kept.agentVersion = duplicate.agentVersion;
      kept.shellVersion = duplicate.shellVersion;
      kept.signingSecret = null;
      kept.registered = true;
    }
    kept.duplicateOf = null;
    for (const [token, rec] of Object.entries(db.refreshTokens)) {
      if (rec.pcId === kept.id || rec.pcId === duplicate.id) delete db.refreshTokens[token];
    }
    db.pcs = db.pcs.filter((p) => p.id !== duplicate.id);
    for (const p of db.pcs) if (p.duplicateOf === duplicate.id) p.duplicateOf = kept.id;
    markDirty();
    return { pc: publicPc(kept) };
  });

  // ------------------------------------------------------------------------------------------------ shop & stock
  app.get('/admin/products', async (req) => {
    requireStaff(req);
    return { items: liveProducts().map(productView), lowAt: club().stock.lowAt };
  });

  /**
   * A product the owner adds at the desk (beyond the contract, D-58): `source` desk, so a seed file never archives it.
   * `stockQty` null — not tracked; `inStock` defaults to true.
   */
  app.post('/admin/products', async (req, reply) => {
    const me = requireStaff(req, 'owner');
    const b = body(req);
    const title = str(b, 'title', 80).trim();
    if (!title) throw errors.validation('title', 'required');
    const product: ProductRecord = {
      id: uuid(),
      title,
      category: enumOf(b, 'category', PRODUCT_CATEGORIES),
      price: uzs(int(b, 'price', 0, 1_000_000_000)),
      imageUrl: '',
      inStock: optBool(b, 'inStock') ?? true,
      stockQty: optInt(b, 'stockQty', 0, 1_000_000),
      tags: [],
      source: 'desk',
      deletedAt: null,
      deletedBy: null,
    };
    db.products.push(product);
    markDirty();
    record(me, 'stockCreate', {
      detail: product.title,
      meta: { productId: product.id, price: product.price.amount, stockQty: product.stockQty ?? null },
    });
    return reply.code(201).send({ product: productView(product) });
  });

  /** Archives a product (a soft delete, D-58): gone from the lists, the lines of past sales keep its title and price. */
  app.delete<{ Params: { id: string } }>('/admin/products/:id', async (req) => {
    const me = requireStaff(req, 'owner');
    const p = liveProducts().find((x) => x.id === req.params.id);
    if (!p) throw errors.notFound('product');
    p.deletedAt = now();
    p.deletedBy = 'desk';
    markDirty();
    record(me, 'stockArchive', { detail: p.title, meta: { productId: p.id } });
    return { ok: true };
  });

  /**
   * Partial edit: only the keys sent change. A `stockQty` with `expectedStockQty` (beyond the contract, D-54) is refused
   * when the quantity moved since the desk read it (409 `stockChanged {stockQty}`: the bar sold meanwhile).
   */
  app.patch<{ Params: { id: string } }>('/admin/products/:id', async (req) => {
    const me = requireStaff(req, 'owner');
    const p = liveProducts().find((x) => x.id === req.params.id);
    if (!p) throw errors.notFound('product');
    const b = body(req);
    if ('stockQty' in b && 'expectedStockQty' in b) {
      const expected = optInt(b, 'expectedStockQty', 0, 1_000_000);
      if ((p.stockQty ?? null) !== expected) throw errors.conflict('stockChanged', { stockQty: p.stockQty ?? null });
    }
    const qtyBefore = p.stockQty;
    if (typeof b['title'] === 'string') p.title = str(b, 'title', 80);
    if (typeof b['price'] === 'number') p.price = uzs(int(b, 'price', 0, 1_000_000_000));
    if (typeof b['inStock'] === 'boolean') p.inStock = b['inStock'];
    if ('stockQty' in b) p.stockQty = optInt(b, 'stockQty', 0, 1_000_000);
    markDirty();
    if (p.stockQty !== qtyBefore) {
      record(me, 'stockEdit', {
        detail: `${p.title}: ${qtyBefore ?? '—'} → ${p.stockQty ?? '—'}`,
        meta: { productId: p.id, before: qtyBefore ?? null, after: p.stockQty ?? null },
      });
    }
    return { product: productView(p) };
  });

  /** Goods received: adds to the tracked quantity. */
  app.post<{ Params: { id: string } }>('/admin/products/:id/receive', async (req, reply) => {
    const me = requireStaff(req);
    return idempotent(req, reply, async () => {
      const p = liveProducts().find((x) => x.id === req.params.id);
      if (!p) throw errors.notFound('product');
      const qty = int(body(req), 'qty', 1, 100_000);
      p.stockQty = (p.stockQty ?? 0) + qty;
      p.inStock = true;
      markDirty();
      record(me, 'stockReceive', { detail: `${p.title} +${qty}`, meta: { productId: p.id, qty } });
      // A copy: a replay answers with the stock right after this delivery, not the live record.
      return { status: 200, body: { product: productView({ ...p }) } };
    });
  });

  // ------------------------------------------------------------------------------------------------ games
  app.get('/admin/games', async (req) => {
    requireStaff(req);
    const c = club();
    return {
      items: db.games.map((g) => ({
        id: g.id,
        title: g.title,
        coverUrl: g.coverUrl,
        installed: g.installed,
        launcher: g.launcher,
        category: g.category,
        hidden: c.catalog.hidden.includes(g.id),
        featured: c.catalog.featured.includes(g.id),
        settingsPaths: g.settingsPaths ?? [],
        zones: db.gameZones?.[g.id] ?? [],
        launcherAppId: g.launcherAppId,
        exePath: g.exePath,
        videoUrl: g.videoUrl ?? null,
        trailer: trailerOf(g),
      })),
      order: c.catalog.order,
    };
  });

  /** D-114: the server's presets of `settingsPaths` (SettingsPresets.cs); the mock offers none. */
  app.get('/admin/games/settings-presets', async (req) => {
    requireStaff(req);
    return { items: [] };
  });

  /** Zones the game is offered in (SHELL_CHANGES 43); empty = every zone. */
  app.put<{ Params: { id: string } }>('/admin/games/:id/zones', async (req) => {
    requireStaff(req, 'owner');
    const game = findGame(req.params.id);
    if (!game) throw errors.notFound('game');
    const raw = body(req)['zones'];
    if (!Array.isArray(raw) || raw.some((z) => typeof z !== 'string')) throw errors.validation('zones', 'format');
    const zones = [...new Set((raw as string[]).map((z) => z.trim()))];
    if (zones.some((z) => z.length === 0 || z.length > 32)) throw errors.validation('zones', 'format');
    if (zones.length > 20) throw errors.validation('zones', 'max');
    const all = (db.gameZones ??= {});
    if (zones.length > 0) all[game.id] = zones;
    else delete all[game.id];
    bumpCatalog();
    return { zones };
  });

  /** Where a game keeps a player's own settings, carried from PC to PC per player (`Game.settingsPaths`). */
  app.patch<{ Params: { id: string } }>('/admin/games/:id', async (req) => {
    requireStaff(req, 'owner');
    const game = findGame(req.params.id);
    if (!game) throw errors.notFound('game');
    // D-114: back to "never set" (the real server then applies its preset; the mock keeps none).
    if (body(req)['resetToPreset'] === true) {
      game.settingsPaths = null;
      bumpCatalog();
      return { settingsPaths: [], settingsPathsPreset: false };
    }
    const raw = body(req)['settingsPaths'];
    if (!Array.isArray(raw)) throw errors.validation('settingsPaths', 'array');
    const paths = raw
      .filter((p): p is string => typeof p === 'string')
      .map((p) => p.trim())
      .filter((p) => p.length > 0 && p.length <= 260)
      .slice(0, 10);
    game.settingsPaths = paths.length > 0 ? paths : null;
    bumpCatalog();
    return { settingsPaths: game.settingsPaths ?? [] };
  });

  // ------------------------------------------------------------------------------------------------ PC health
  /** Every PC's health (score, live and usual temperatures, FPS, last 24 h, problems) and the repair tickets. */
  app.get('/admin/health', async (req) => {
    requireStaff(req);
    const hs = health();
    const t = Date.now();
    return {
      settings: hs.settings,
      pcs: db.pcs.map((pc) => ({
        id: pc.id,
        name: pc.name,
        zone: pc.zone,
        status: pc.status,
        ...diagnose(pc, t),
        ticket: hs.tickets.find((x) => x.pcId === pc.id && x.status !== 'resolved') ?? null,
        gamesVolume: gamesVolumeOf(pc),
      })),
      tickets: hs.tickets.slice(0, 100),
    };
  });

  app.patch<{ Params: { id: string } }>('/admin/health/tickets/:id', async (req) => {
    const me = requireStaff(req);
    const b = body(req);
    const status = str(b, 'status', 16) as TicketStatus;
    if (!['open', 'inWork', 'resolved'].includes(status)) throw errors.validation('status', 'unknown');
    const ticket = updateTicket(req.params.id, status, optStr(b, 'note', 500));
    if (!ticket) throw errors.notFound('ticket');
    record(me, 'pcCommand', {
      pcId: ticket.pcId,
      detail: `${ticket.pcName} · ${status}`,
      meta: { kind: 'repair', ticketId: ticket.id, status },
    });
    return { ticket };
  });

  app.patch('/admin/health/settings', async (req) => {
    requireStaff(req, 'owner');
    const raw = body(req);
    const hs = health();
    const n = (v: unknown, fallback: number, min: number, max: number): number =>
      typeof v === 'number' && Number.isFinite(v) ? Math.min(max, Math.max(min, Math.round(v))) : fallback;
    const cur = { ...DEFAULT_HEALTH, ...hs.settings };
    hs.settings = {
      cpuHotC: n(raw['cpuHotC'], cur.cpuHotC, 50, 110),
      gpuHotC: n(raw['gpuHotC'], cur.gpuHotC, 50, 110),
      trendC: n(raw['trendC'], cur.trendC, 2, 40),
      fpsDropPct: n(raw['fpsDropPct'], cur.fpsDropPct, 5, 90),
      offlinePerDay: n(raw['offlinePerDay'], cur.offlinePerDay, 1, 50),
      autoMaintenance: typeof raw['autoMaintenance'] === 'boolean' ? raw['autoMaintenance'] : cur.autoMaintenance,
    };
    markDirty();
    return { settings: hs.settings };
  });

  // ------------------------------------------------------------------------------------------------ cashier control
  /** Flags, per-cashier totals and the journal for the last `days` days (owner only). */
  app.get<{ Querystring: { days?: string; staffId?: string } }>('/admin/control', async (req) => {
    requireStaff(req, 'owner');
    const days = Math.min(90, Math.max(1, Number.parseInt(req.query.days ?? '7', 10) || 7));
    const from = new Date(Date.now() - days * 86_400_000).toISOString();
    const c = club();
    const inPeriod = c.audit.filter((e) => e.at >= from && inContract(e));
    // D-91: the desk top-ups taken back, apart from the journal (outside the contract's actions).
    const corrections = c.audit.filter((e) => e.at >= from && e.action === 'topUpCancel');
    const birthDates = c.audit.filter((e) => e.at >= from && e.action === 'clientBirthDate');
    const flags = flagsFor(inPeriod);
    const staffId = req.query.staffId;
    return {
      from,
      to: now(),
      settings: c.control,
      staff: summaries(inPeriod, flags, corrections),
      flags: staffId ? flags.filter((f) => f.staffId === staffId) : flags,
      log: (staffId ? inPeriod.filter((e) => e.staffId === staffId) : inPeriod).slice(0, 300),
      corrections: (staffId ? corrections.filter((e) => e.staffId === staffId) : corrections).slice(0, 300),
      birthDates: (staffId ? birthDates.filter((e) => e.staffId === staffId) : birthDates).slice(0, 300),
    };
  });

  // ------------------------------------------------------------------------------------------------ network
  /** Every club of the owner's network side by side, and the shared player base. */
  app.get<{ Querystring: { days?: string } }>('/admin/network', async (req) => {
    requireStaff(req, 'owner');
    const days = Math.min(90, Math.max(1, Number.parseInt(req.query.days ?? '7', 10) || 7));
    return networkReport(days);
  });

  app.post('/admin/network/clubs', async (req) => {
    requireStaff(req, 'owner');
    const b = body(req);
    const created = addClub({
      name: str(b, 'name', 64),
      city: str(b, 'city', 64),
      address: optStr(b, 'address', 128) ?? '',
      pcs: int(b, 'pcs', 1, 1000),
    });
    return { club: created };
  });

  app.patch('/admin/network', async (req) => {
    requireStaff(req, 'owner');
    const n = network();
    n.name = str(body(req), 'name', 64);
    markDirty();
    return { name: n.name };
  });

  // ------------------------------------------------------------------------------------------------ reports
  app.get<{ Querystring: { days?: string } }>('/admin/reports', async (req) => {
    requireStaff(req, 'owner');
    const days = Math.min(90, Math.max(1, Number(req.query.days ?? 7) || 7));
    const since = new Date(Date.now() - days * 86_400_000);
    since.setHours(0, 0, 0, 0);
    const sinceIso = since.toISOString();
    const byDay = new Map<string, { date: string; sessions: number; shop: number; topUps: number }>();
    for (let i = 0; i < days; i += 1) {
      const d = new Date(since.getTime() + (i + 1) * 86_400_000).toISOString().slice(0, 10);
      byDay.set(d, { date: d, sessions: 0, shop: 0, topUps: 0 });
    }
    for (const tx of db.transactions) {
      if (tx.createdAt < sinceIso) continue;
      const row = byDay.get(tx.createdAt.slice(0, 10));
      if (!row) continue;
      if (tx.type === 'charge') row.sessions += -tx.amount.amount;
      else if (tx.type === 'purchase') row.shop += -tx.amount.amount;
      else if (tx.type === 'topUp') row.topUps += tx.amount.amount;
    }
    // The bar's method sales net of their voids (its balance sales are the `purchase` rows above), by day (D-57).
    for (const s of db.shopSales) {
      if (s.method === 'balance' || s.createdAt < sinceIso) continue;
      const row = byDay.get(s.createdAt.slice(0, 10));
      if (row) row.shop += s.kind === 'sale' ? s.total : -s.total;
    }
    // Occupancy heat map: seat-hours per weekday × hour.
    const heat = Array.from({ length: 7 }, () => Array.from({ length: 24 }, () => 0));
    for (const s of db.sessions) {
      if (s.startedAt < sinceIso) continue;
      const start = Date.parse(s.startedAt);
      const end = s.endedAt ? Date.parse(s.endedAt) : Date.now();
      for (let t = start; t < end; t += 3_600_000) {
        const d = new Date(t);
        (heat[d.getDay()] as number[])[d.getHours()] += 1;
      }
    }
    const games = new Map<string, number>();
    for (const perUser of Object.values(db.lastPlayed)) {
      for (const gameId of Object.keys(perUser)) games.set(gameId, (games.get(gameId) ?? 0) + 1);
    }
    const products = new Map<string, { title: string; qty: number; amount: number }>();
    // Called oldest first: a renamed product goes by its latest sale's title, as the server names it.
    const sold = (productId: string, title: string, qty: number, amount: number): void => {
      const cur = products.get(productId) ?? { title, qty: 0, amount: 0 };
      cur.title = title;
      cur.qty += qty;
      cur.amount += amount;
      products.set(productId, cur);
    };
    for (const o of db.orders) {
      if (o.createdAt < sinceIso) continue;
      for (const line of o.items) sold(line.productId, line.title, line.qty, line.price.amount * line.qty);
    }
    // The bar's lines of sales that were not voided (the kiosk's orders above are the mock's own).
    for (const s of db.shopSales) {
      if (s.kind !== 'sale' || s.createdAt < sinceIso || voidOf(s.id)) continue;
      for (const line of s.lines) sold(line.productId, line.title, line.qty, line.price * line.qty);
    }
    const rows = [...byDay.values()];
    return {
      days,
      totals: {
        sessions: rows.reduce((a, r) => a + r.sessions, 0),
        shop: rows.reduce((a, r) => a + r.shop, 0),
        topUps: rows.reduce((a, r) => a + r.topUps, 0),
        sessionsCount: db.sessions.filter((s) => s.startedAt >= sinceIso).length,
        // D-106: the play time the bonus account paid (inside `sessions`) and the bonus credited.
        bonusSpent: db.transactions
          .filter((t) => t.createdAt >= sinceIso && t.bonus === true && (t.type === 'charge' || t.type === 'refund'))
          .reduce((a, t) => a - t.amount.amount, 0),
        bonuses: db.transactions
          .filter((t) => t.createdAt >= sinceIso && t.type === 'bonus')
          .reduce((a, t) => a + t.amount.amount, 0),
        // D-129: the part credited by hand at the desk (the owner's too), and the bonus taken back by hand.
        manualBonuses: db.transactions
          .filter(
            (t) => t.createdAt >= sinceIso && t.type === 'bonus' && t.description.startsWith(MANUAL_BONUS_DESCRIPTION),
          )
          .reduce((a, t) => a + t.amount.amount, 0),
        manualBonusWithdrawn: db.transactions
          .filter(
            (t) =>
              t.createdAt >= sinceIso &&
              t.type === 'adjustment' &&
              t.bonus === true &&
              t.description.startsWith(MANUAL_BONUS_WITHDRAW_DESCRIPTION),
          )
          .reduce((a, t) => a - t.amount.amount, 0),
      },
      byDay: rows,
      heat,
      topGames: [...games.entries()]
        .map(([id, n]) => ({ id, title: db.games.find((g) => g.id === id)?.title ?? id, players: n }))
        .sort((a, b) => b.players - a.players)
        .slice(0, 8),
      topProducts: [...products.values()].sort((a, b) => b.amount - a.amount).slice(0, 8),
      shifts: club()
        .shifts.filter((s) => s.openedAt >= sinceIso)
        .reverse()
        .map(shiftView),
    };
  });
}

/**
 * Counter top-up with the tier bonus; shared by `/admin/wallet/topup` and the seat routes. The bonus is paid only on
 * new money — the part above a debt (D-35) — and never to a walk-in guest (D-36). `settleDebt` takes a debt: no bonus,
 * no big-top-up event, no automation. A top-up with the club API key says so (it never reaches the drawer).
 */
export function topUpWithBonus(
  user: UserRecord,
  amount: number,
  method: string,
  options: { settleDebt?: boolean; viaApi?: boolean; owner?: boolean } = {},
): { bonus: number; transaction: Transaction } {
  const debt = Math.max(0, -user.balance.amount);
  const description = options.viaApi
    ? `Пополнение ${counterMethod(method)} ${API_TOPUP}`
    : options.settleDebt
      ? `Оплата долга на кассе ${counterMethod(method)}`
      : `Пополнение на кассе ${counterMethod(method)}`;
  const transaction = applyTransaction(user, 'topUp', uzs(amount), description, null);
  if (options.owner) OWNER_TRANSACTIONS.add(transaction.id);
  const bonus = options.settleDebt || user.transient ? 0 : topupBonus(Math.max(0, amount - debt));
  if (bonus > 0) {
    const row = applyTransaction(user, 'bonus', uzs(bonus), 'Бонус за пополнение', null);
    if (options.owner) OWNER_TRANSACTIONS.add(row.id);
  }
  pushToUser(user.id, 'walletUpdated', balanceOf(user));
  if (!options.settleDebt) clubHooks.topUp(user, amount);
  return { bonus, transaction };
}

export type { ShellFeatures };

/**
 * `promoCodes` of `PATCH /admin/club` as the server syncs them (ClubSettingsEndpoints.SyncPromoCodesAsync): a code is 1–32
 * characters and unique ignoring case (`400 promoCodes[i].code required / max / taken`); a kept code (same code ignoring
 * case) takes the sent kind, value and expiry but keeps its server counters `used` and `usesLeft`; a new one starts from
 * the sent ones; a dropped one is gone, with its redemptions.
 */
function syncPromoCodes(c: ClubConfig, raw: unknown): void {
  if (!Array.isArray(raw)) throw errors.validation('promoCodes', 'format');
  const seen = new Set<string>();
  const sent = raw.map((p: unknown, i): PromoCode => {
    const at = `promoCodes[${i}]`;
    if (!isObject(p)) throw errors.validation(at, 'format');
    const code = typeof p['code'] === 'string' ? p['code'] : '';
    if (code.length === 0 || code.length > 32)
      throw errors.validation(`${at}.code`, code.length === 0 ? 'required' : 'max');
    if (seen.has(code.toUpperCase())) throw errors.validation(`${at}.code`, 'taken');
    seen.add(code.toUpperCase());
    const kind = p['kind'];
    if (kind !== 'bonus' && kind !== 'discountPct') throw errors.validation(`${at}.kind`, 'format');
    const whole = (v: unknown): v is number => typeof v === 'number' && Number.isSafeInteger(v) && v >= 0;
    if (!whole(p['value'])) throw errors.validation(`${at}.value`, 'format');
    const usesLeft = p['usesLeft'] ?? null;
    if (usesLeft !== null && !whole(usesLeft)) throw errors.validation(`${at}.usesLeft`, 'format');
    const expiresAt = p['expiresAt'] ?? null;
    if (expiresAt !== null && (typeof expiresAt !== 'string' || Number.isNaN(Date.parse(expiresAt))))
      throw errors.validation(`${at}.expiresAt`, 'format');
    const used = whole(p['used']) ? p['used'] : 0;
    return { code, kind, value: p['value'], usesLeft, expiresAt, used };
  });
  const live = new Map(c.promoCodes.map((p) => [p.code.toUpperCase(), p]));
  c.promoCodes = sent.map((p) => {
    const kept = live.get(p.code.toUpperCase());
    return kept ? { ...p, usesLeft: kept.usesLeft, used: kept.used } : p;
  });
  const redemptions = c.promoRedemptions ?? {};
  for (const code of Object.keys(redemptions)) if (!seen.has(code)) delete redemptions[code];
  c.promoRedemptions = redemptions;
}

/** The owner's «x2» promotion, checked as the server checks it (`400 validation` on `topUpPromo.*`). */
function parseTopUpPromo(raw: unknown): TopUpPromo {
  if (!isObject(raw)) throw errors.validation('topUpPromo', 'schema');
  const pct = typeof raw['bonusPct'] === 'number' ? raw['bonusPct'] : DEFAULT_TOPUP_PROMO.bonusPct;
  if (pct < 1 || pct > 400) throw errors.validation('topUpPromo.bonusPct', pct < 1 ? 'min' : 'max');
  const min = typeof raw['minAmount'] === 'number' ? raw['minAmount'] : 0;
  if (min < 0) throw errors.validation('topUpPromo.minAmount', 'min');
  const days = Array.isArray(raw['days']) ? (raw['days'] as unknown[]) : [];
  if (days.some((d) => typeof d !== 'number' || !Number.isInteger(d) || d < 0 || d > 6))
    throw errors.validation('topUpPromo.days', 'enum');
  const time = (name: 'from' | 'to'): string | null => {
    const v = raw[name];
    if (typeof v !== 'string') return null;
    if (!/^([01]\d|2[0-3]):[0-5]\d$/.test(v)) throw errors.validation(`topUpPromo.${name}`, 'format');
    return v;
  };
  const from = time('from');
  const to = time('to');
  if ((from === null) !== (to === null))
    throw errors.validation(from === null ? 'topUpPromo.from' : 'topUpPromo.to', 'required');
  const until = typeof raw['until'] === 'string' ? raw['until'] : null;
  if (until !== null && Number.isNaN(Date.parse(until))) throw errors.validation('topUpPromo.until', 'format');
  return {
    enabled: raw['enabled'] === true,
    bonusPct: Math.round(pct),
    minAmount: Math.round(min),
    days: [...new Set(days as number[])].sort((a, b) => a - b),
    from,
    to,
    until: until === null ? null : new Date(until).toISOString(),
  };
}

/** The free PCs' screensaver, checked as the server checks it (`400 validation` on `screensaver.*`). */
function parseScreensaver(raw: unknown): ScreensaverSettings {
  if (!isObject(raw)) throw errors.validation('screensaver', 'schema');
  const after =
    typeof raw['afterMinutes'] === 'number' ? Math.round(raw['afterMinutes']) : DEFAULT_SCREENSAVER.afterMinutes;
  if (after < 1 || after > 120) throw errors.validation('screensaver.afterMinutes', after < 1 ? 'min' : 'max');
  const list = Array.isArray(raw['items']) ? (raw['items'] as unknown[]) : [];
  if (list.length > 20) throw errors.validation('screensaver.items', 'max');
  const items = list.map((item, i) => {
    const field = `screensaver.items[${i}]`;
    const o = isObject(item) ? item : {};
    const url = typeof o['url'] === 'string' ? o['url'].trim() : '';
    if (!/^https?:\/\/\S+$/i.test(url)) throw errors.validation(`${field}.url`, 'format');
    const type = o['type'] ?? 'image';
    if (type !== 'image' && type !== 'video') throw errors.validation(`${field}.type`, 'enum');
    const sec = typeof o['durationSec'] === 'number' ? Math.round(o['durationSec']) : 10;
    if (sec < 3 || sec > 600) throw errors.validation(`${field}.durationSec`, sec < 3 ? 'min' : 'max');
    return { url, type: type as 'image' | 'video', durationSec: sec };
  });
  return { enabled: raw['enabled'] === true, afterMinutes: after, items };
}

/** Uploaded pictures of this run (D-93). */
const MEDIA = new Map<string, { type: string; bytes: Buffer }>();

/** The picture's type from its first bytes (as the server): an SVG or a page never passes as a logo. */
function sniffPicture(b: Buffer): string | null {
  if (b.length >= 8 && b.subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])))
    return 'image/png';
  if (b.length >= 3 && b[0] === 0xff && b[1] === 0xd8 && b[2] === 0xff) return 'image/jpeg';
  if (
    b.length >= 12 &&
    b.subarray(0, 4).toString('latin1') === 'RIFF' &&
    b.subarray(8, 12).toString('latin1') === 'WEBP'
  )
    return 'image/webp';
  if (b.length >= 6 && ['GIF87a', 'GIF89a'].includes(b.subarray(0, 6).toString('latin1'))) return 'image/gif';
  return null;
}
