/**
 * Admin console (`apps/admin`) end-to-end against a throwaway mock server started with `--reset` on :8091
 * (playwright.config.ts, project `admin`). Seeded staff: owner PIN `0000`, cashier PIN `1111`. Tests share one
 * database and run in file order, so each one sets up what it checks instead of relying on another's leftovers.
 * Money needs an open cash shift and the console opens with a shift gate without one, so {@link signIn} opens a shift
 * through the API first unless the test is about the gate itself. Tests that need a PC of their own register an Agent
 * ({@link registerAgent}) and act as it with signed requests ({@link agentCall}); {@link stubPrint} records what the
 * console prints instead of opening the print dialog. Amounts are read from the API, never written as literals: the
 * mock and the server price and refund the same way, but the day's price and discounts depend on earlier tests.
 */
import { createHash, createHmac, randomBytes, randomUUID } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { fileURLToPath } from 'node:url';

// ADMIN_API_URL: a local config that runs the servers on other ports says where the API is.
const API = process.env['ADMIN_API_URL'] ?? 'http://localhost:8091/api/v1';
/** D-107: every new account has a date of birth; an adult, so the minors' curfew (D-108) never touches a test. */
const ADULT_BIRTH_DATE = '1995-03-12';
const OWNER_PIN = '0000';
const CASHIER_PIN = '1111';
/** ADMIN_SERVER=real: the console runs against the central server (playwright.config.ts), not the mock. */
const REAL = process.env['ADMIN_SERVER'] === 'real';

/** Opens a shift through the API when none is open, so the console's shift gate does not cover the page. */
async function ensureShift(request: APIRequestContext): Promise<void> {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  const state = (await (await request.get(`${API}/admin/shift`, { headers })).json()) as { shift: unknown };
  if (state.shift) return;
  const res = await request.post(`${API}/admin/shift/open`, { headers, data: { openingCash: 0 } });
  expect(res.ok(), await res.text()).toBeTruthy();
}

/**
 * Closes the open shift, if any, with exactly the cash it expects (so no shortfall is flagged): the server's
 * `expectedCash`, which counts cash moves and payouts too.
 */
async function closeShift(request: APIRequestContext): Promise<void> {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  const state = (await (await request.get(`${API}/admin/shift`, { headers })).json()) as {
    shift: { openingCash: number } | null;
    x: { topUpCash: number } | null;
    expectedCash?: number | null;
  };
  if (!state.shift) return;
  const res = await request.post(`${API}/admin/shift/close`, {
    headers,
    data: { closingCash: state.expectedCash ?? state.shift.openingCash + (state.x?.topUpCash ?? 0) },
  });
  expect(res.ok(), await res.text()).toBeTruthy();
}

/** A money POST with its own `Idempotency-Key` (required by the routes beyond the contract). */
async function moneyPost(
  request: APIRequestContext,
  path: string,
  data: unknown,
  { token, key = randomUUID() }: { token?: string; key?: string } = {},
): Promise<APIResponse> {
  return request.post(`${API}${path}`, {
    headers: { ...auth(token ?? (await tokenFor(request, CASHIER_PIN))), 'Idempotency-Key': key },
    data,
  });
}

/** Replaces `window.print`: what `#print-root` held at that moment is pushed to `window.__printed`. */
async function stubPrint(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const w = window as unknown as { __printed: string[]; print: () => void };
    w.__printed = [];
    w.print = () => {
      w.__printed.push(document.getElementById('print-root')?.innerText ?? '');
    };
  });
}

const printed = (page: Page): Promise<string> =>
  page.evaluate(() => (window as unknown as { __printed: string[] }).__printed.join('\n---\n'));

/** A PC of the test's own: registered as an Agent does and taken out of maintenance by the owner. */
interface AgentPc {
  pcId: string;
  hwid: string;
  accessToken: string;
  signingSecret?: string;
}

async function registerAgent(request: APIRequestContext, tag: string): Promise<AgentPc> {
  const hwid = `e2e-hwid-${tag}-${Date.now()}`;
  const mac = ['02', ...randomBytes(5).toString('hex').match(/../g)!].join(':').toUpperCase();
  const ip = `10.0.${1 + (randomBytes(1)[0]! % 200)}.${1 + (randomBytes(1)[0]! % 250)}`;
  const reg = await request.post(`${API}/agents/register`, {
    headers: { 'X-Club-Key': 'e2e' },
    data: {
      hwid,
      machineName: `E2E-${tag}`.slice(0, 15),
      agentVersion: '1.0.0',
      hardware: {
        cpu: { model: 'E2E CPU', cores: 4, threads: 8 },
        gpu: [],
        ramMb: 8192,
        disks: [],
        monitors: [],
        network: { mac, ip, adapter: 'Ethernet' },
        os: { version: '10.0.22631', build: '22631' },
        peripherals: [],
      },
      ipAddress: ip,
      macAddress: mac,
    },
  });
  expect(reg.ok(), await reg.text()).toBeTruthy();
  const { pcId, accessToken, signingSecret } = (await reg.json()) as AgentPc;
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const freed = await request.patch(`${API}/admin/pcs/${pcId}`, { headers: owner, data: { maintenance: false } });
  expect(freed.ok(), await freed.text()).toBeTruthy();
  return { pcId, hwid, accessToken, signingSecret };
}

/**
 * A request of the Agent on `pc` (bearer and signature), as the signed-in player when `userToken` is given; `headers`
 * adds an `Idempotency-Key` where the route needs one.
 */
async function agentCall(
  request: APIRequestContext,
  pc: AgentPc,
  method: 'GET' | 'POST' | 'PATCH',
  path: string,
  data?: Record<string, unknown>,
  userToken?: string,
  headers: Record<string, string> = {},
): Promise<APIResponse> {
  const body = data === undefined ? '' : JSON.stringify(data);
  const target = new URL(`${API}${path}`).pathname;
  return request.fetch(`${API}${path}`, {
    method,
    headers: {
      Authorization: `Bearer ${pc.accessToken}`,
      ...(body ? { 'Content-Type': 'application/json' } : {}),
      ...(userToken ? { 'X-User-Token': userToken } : {}),
      ...signature(pc.signingSecret, method, target, body),
      ...headers,
    },
    ...(body ? { data: body } : {}),
  });
}

/**
 * The Agent's heartbeat (a full `HeartbeatRequest`): a registered PC is offline until its first one, on the server and
 * on the mock. `currentSessionId` and `offlineQueue` are what a move onto the PC is checked against (D-59);
 * `runningGames` with `currentSessionId` is the game the map shows on the seat (D-71); `gamesVolume` the games disk
 * «Состояние ПК» shows (D-73) and `antiCheat` the Vanguard state `GET /games` follows (D-74), left out when not given
 * (an older Agent).
 */
async function heartbeat(
  request: APIRequestContext,
  pc: AgentPc,
  {
    currentSessionId = null,
    offlineQueue = 0,
    runningGames = [],
    gamesVolume,
    antiCheat,
  }: {
    currentSessionId?: string | null;
    offlineQueue?: number;
    runningGames?: { gameId: string; pid: number; startedAt: string }[];
    gamesVolume?: { owner: string; mounted?: boolean | null; driveLetter?: string | null; since?: string | null };
    antiCheat?: { vanguardInstalled?: boolean | null; vanguardLoaded?: boolean | null };
  } = {},
): Promise<void> {
  const res = await agentCall(request, pc, 'POST', `/agents/${pc.pcId}/heartbeat`, {
    status: 'free',
    currentSessionId,
    agentVersion: '1.0.16',
    shellVersion: '1.0.16',
    uptimeSec: 600,
    ipAddress: '10.0.0.10',
    policyVersion: 0,
    runningGames,
    offlineQueue,
    shellConnected: true,
    ...(gamesVolume ? { gamesVolume } : {}),
    ...(antiCheat ? { antiCheat } : {}),
  });
  expect(res.ok(), await res.text()).toBeTruthy();
}

interface OverviewSeat {
  pc: { id: string; name: string; number: number; status: string };
  session: { id: string; cost: { amount: number }; secondsLeft: number; isPrepaid: boolean } | null;
  user: { id: string; displayName: string; role: string; balance: { amount: number } } | null;
  signedIn?: boolean | null;
  game?: { id: string; title: string; coverUrl: string | null; heroUrl: string | null } | null;
}

interface CallRow {
  id: string;
  pcId: string;
  category: string;
  message: string | null;
  status: string;
  repeat: boolean;
}

async function overview(request: APIRequestContext): Promise<{
  seats: OverviewSeat[];
  tariffs: { id: string; name: string; isPackage: boolean }[];
  guestDebts?: { userId: string; displayName: string; debt: { amount: number } }[];
  calls?: CallRow[];
}> {
  const headers = auth(await tokenFor(request, CASHIER_PIN));
  return (await request.get(`${API}/admin/overview`, { headers })).json();
}

async function seatOf(request: APIRequestContext, pcId: string): Promise<OverviewSeat> {
  const seat = (await overview(request)).seats.find((s) => s.pc.id === pcId);
  expect(seat, `seat ${pcId}`).toBeTruthy();
  return seat!;
}

async function shiftState(request: APIRequestContext): Promise<{
  shift: { id: string; openingCash: number } | null;
  x: {
    topUpByMethod: Record<string, number>;
    cashIn?: number;
    cashOut?: number;
    payouts?: number;
    shop?: number;
    shopByMethod?: Record<string, number>;
    shopVoidCount?: number;
    bonusSpent?: number;
  } | null;
  expectedCash?: number | null;
}> {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  return (await request.get(`${API}/admin/shift`, { headers })).json();
}

/** A client of the club (no balance unless topped up), with a password to sign in on a PC. */
async function newClient(
  request: APIRequestContext,
  tag: string,
  birthDate = ADULT_BIRTH_DATE,
): Promise<{ id: string; username: string; displayName: string; password: string }> {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  const stamp = `${Date.now()}${randomBytes(2).toString('hex')}`;
  const username = `e2e-${tag}-${stamp}`.slice(0, 32);
  const displayName = `E2E ${tag} ${stamp.slice(-6)}`;
  const password = `pw-${stamp}`;
  const res = await request.post(`${API}/admin/clients`, {
    headers,
    data: { gender: 'male', birthDate, username, displayName, password },
  });
  expect(res.ok(), await res.text()).toBeTruthy();
  const { client } = (await res.json()) as { client: { id: string } };
  return { id: client.id, username, displayName, password };
}

async function standardTariff(request: APIRequestContext): Promise<string> {
  const standard = (await overview(request)).tariffs.find((t) => t.name === 'Standard');
  expect(standard).toBeTruthy();
  return standard!.id;
}

interface ProductRow {
  id: string;
  title: string;
  price: { amount: number };
  stockQty?: number | null;
  inStock: boolean;
}

async function products(request: APIRequestContext): Promise<ProductRow[]> {
  const headers = auth(await tokenFor(request, CASHIER_PIN));
  return ((await (await request.get(`${API}/admin/products`, { headers })).json()) as { items: ProductRow[] }).items;
}

async function productOf(request: APIRequestContext, id: string): Promise<ProductRow | undefined> {
  return (await products(request)).find((p) => p.id === id);
}

/** A product of the test's own, added by the owner at the desk: tracked stock, a fixed price. */
async function newProduct(
  request: APIRequestContext,
  tag: string,
  { price = 500_000, stockQty = 10 }: { price?: number; stockQty?: number | null } = {},
): Promise<ProductRow> {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  const res = await request.post(`${API}/admin/products`, {
    headers,
    data: { title: `E2E ${tag} ${Date.now()}`, category: 'drink', price, stockQty },
  });
  expect(res.status(), await res.text()).toBe(201);
  return ((await res.json()) as { product: ProductRow }).product;
}

/** A bar sale through the API (D-52): paid by `method` (cash by default), or from `userId`'s balance. */
async function barSale(
  request: APIRequestContext,
  lines: { product: ProductRow; qty: number }[],
  {
    method = 'cash',
    userId,
    key,
    saleId = randomUUID(),
    token,
  }: { method?: string; userId?: string; key?: string; saleId?: string; token?: string } = {},
): Promise<APIResponse> {
  const total = lines.reduce((sum, l) => sum + l.product.price.amount * l.qty, 0);
  return moneyPost(
    request,
    '/admin/shop/sales',
    {
      saleId,
      items: lines.map((l) => ({ productId: l.product.id, qty: l.qty })),
      total,
      ...(userId ? { userId } : {}),
      ...(method === 'balance' ? {} : { payment: { method, amount: total } }),
    },
    { ...(key ? { key } : {}), ...(token ? { token } : {}) },
  );
}

/** Today's money of the feed (the club's local day). */
async function today(request: APIRequestContext): Promise<{ taken: number }> {
  const headers = auth(await tokenFor(request, CASHIER_PIN));
  const feed = (await (await request.get(`${API}/admin/shift/operations?limit=1`, { headers })).json()) as {
    today: { taken: number };
  };
  return feed.today;
}

interface OperationRow {
  id: string;
  kind: string;
  drawer: number;
  sessionId: string | null;
  saleId?: string | null;
  client: { id: string } | null;
  lines?: { title: string; qty: number }[] | null;
  voided?: boolean | null;
}

/** Every row of the open shift's feed (of `kinds`, a comma list), newest first. */
async function shiftOperations(request: APIRequestContext, kinds?: string): Promise<OperationRow[]> {
  const headers = auth(await tokenFor(request, CASHIER_PIN));
  const out: OperationRow[] = [];
  let before: string | null = null;
  for (let i = 0; i < 50; i += 1) {
    const qs = new URLSearchParams({ limit: '200' });
    if (kinds) qs.set('kinds', kinds);
    if (before) qs.set('before', before);
    const feed = (await (await request.get(`${API}/admin/shift/operations?${qs}`, { headers })).json()) as {
      items: OperationRow[];
      next: string | null;
    };
    out.push(...feed.items);
    if (!feed.next) break;
    before = feed.next;
  }
  return out;
}

/** A client seated by the desk on `pc` for an hour, paid in cash: the session's id. */
async function seatMember(request: APIRequestContext, pc: AgentPc, userId: string): Promise<string> {
  const tariffId = await standardTariff(request);
  const quote = (await (
    await request.post(`${API}/admin/quote`, {
      headers: auth(await tokenFor(request, CASHIER_PIN)),
      data: { tariffId, pcId: pc.pcId, minutes: 60, userId },
    })
  ).json()) as { total: { amount: number } };
  const open = await moneyPost(request, '/admin/sessions', {
    pcId: pc.pcId,
    userId,
    tariffId,
    minutes: 60,
    payment: { amount: quote.total.amount, method: 'cash' },
  });
  expect(open.status(), await open.text()).toBe(201);
  return ((await open.json()) as { session: { id: string } }).session.id;
}

/** Ends the open session of `pcId` at the desk, when there is one. */
async function endAt(request: APIRequestContext, pcId: string): Promise<void> {
  if (!(await seatOf(request, pcId)).session) return;
  const res = await moneyPost(request, '/admin/sessions/end', { pcId });
  expect(res.ok(), await res.text()).toBeTruthy();
}

/** A move through the API (D-59), with its own key. */
async function moveSession(
  request: APIRequestContext,
  data: { fromPcId: string; toPcId: string; sessionId?: string; tariffId?: string },
): Promise<APIResponse> {
  return moneyPost(request, '/admin/sessions/move', data);
}

/** The reason of a refusal: `details.reason`, else `details.rule`. */
async function reasonOf(res: APIResponse): Promise<string | undefined> {
  const body = (await res.json()) as { error?: { details?: { reason?: string; rule?: string } } };
  return body.error?.details?.reason ?? body.error?.details?.rule;
}

/**
 * Replaces Web Audio with a counter: every oscillator the console starts is one beep in `window.__beeps`. The context
 * reports itself running, as after the sign-in's key presses.
 */
async function stubAudio(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const w = window as unknown as { __beeps: number; AudioContext: unknown };
    w.__beeps = 0;
    const param = (): Record<string, unknown> => {
      const p: Record<string, unknown> = { value: 0 };
      for (const name of ['setValueAtTime', 'linearRampToValueAtTime', 'exponentialRampToValueAtTime'])
        p[name] = () => p;
      return p;
    };
    class FakeAudioContext {
      state = 'running';
      currentTime = 0;
      destination = {};
      onstatechange: (() => void) | null = null;
      resume(): Promise<void> {
        return Promise.resolve();
      }
      createGain(): Record<string, unknown> {
        return { gain: param(), connect: () => undefined };
      }
      createOscillator(): Record<string, unknown> {
        return {
          type: 'sine',
          frequency: param(),
          connect: () => undefined,
          start: () => {
            w.__beeps += 1;
          },
          stop: () => undefined,
        };
      }
    }
    w.AudioContext = FakeAudioContext;
  });
}

const beeps = (page: Page): Promise<number> => page.evaluate(() => (window as unknown as { __beeps: number }).__beeps);

/** A money well's figure (`10 000` then «сум» in its own span): whole sum with any space, «сум» right after. */
function wholeSum(minor: number): RegExp {
  const whole = String(Math.round(minor / 100)).replace(/\B(?=(\d{3})+(?!\d))/g, '\\s');
  return new RegExp(`(^|\\D)${whole}\\s?сум`);
}

/** `2100000` minor units → a pattern for `21 000 сум` with any space the formatter uses. */
function sumPattern(minor: number): RegExp {
  const whole = String(Math.round(minor / 100)).replace(/\B(?=(\d{3})+(?!\d))/g, '\\s');
  return new RegExp(`(^|[^\\d\\s])${whole}\\sсум`);
}

async function signIn(page: Page, pin: string, { shift = true }: { shift?: boolean } = {}): Promise<void> {
  if (shift) await ensureShift(page.request);
  await page.goto('/');
  await page.evaluate(() => localStorage.clear());
  await page.reload();
  await expect(page.getByText('Введите PIN')).toBeVisible();
  for (const d of pin) await page.keyboard.press(d);
  await page.keyboard.press('Enter');
}

/** The map by zones (SHELL_CHANGES 94): full tiles, whatever the size of the hall plan's cells. */
async function zonesView(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'По зонам' }).click();
}

async function tokenFor(request: APIRequestContext, pin: string): Promise<string> {
  const res = await request.post(`${API}/admin/login`, { data: { pin } });
  expect(res.ok()).toBeTruthy();
  return ((await res.json()) as { token: string }).token;
}

function auth(token: string): Record<string, string> {
  return { Authorization: `Bearer ${token}` };
}

/** The Agent's request signature (docs/SERVER_API.md §2.2): HMAC-SHA256 over timestamp + METHOD + target + sha256(body). The mock ignores it. */
function signature(
  secretB64: string | undefined,
  method: string,
  target: string,
  body: string,
): Record<string, string> {
  if (!secretB64) return {};
  const timestamp = String(Math.floor(Date.now() / 1000));
  const bodyHash = createHash('sha256').update(body).digest('hex');
  const value = createHmac('sha256', Buffer.from(secretB64, 'base64'))
    .update(timestamp + method + target + bodyHash)
    .digest('hex');
  return { 'X-Timestamp': timestamp, 'X-Signature': value };
}

const nav = (page: Page) => page.getByRole('navigation');

test('a wrong PIN is refused with a clear message', async ({ page }) => {
  await signIn(page, '9999');
  await expect(page.getByText('Неверный PIN')).toBeVisible();
});

test('the PC key pasted as the club code is named for what it is and nothing is sent', async ({ page }) => {
  await page.goto('/');
  await page.evaluate(() => localStorage.clear());
  await page.reload();
  let sent = false;
  page.on('request', (r) => {
    if (r.url().endsWith('/admin/login')) sent = true;
  });
  // A made-up key of the shape the platform admin issues (24 letters and digits).
  await page.getByLabel('Код клуба').fill('ExampleKey0123456789ABCD');
  await expect(page.getByText('Это не код клуба, а ключ для ПК.', { exact: false })).toBeVisible();
  await page.getByLabel('Код клуба').blur();
  for (const d of '0000') await page.keyboard.press(d);
  await expect(page.getByRole('button', { name: 'Войти' })).toBeDisabled();
  await page.keyboard.press('Enter');
  expect(sent).toBe(false);
});

test('the console sends one browser id with every PIN, keeps it across sign-outs and explains a PIN lockout', async ({
  page,
}) => {
  const sent: string[] = [];
  let lockout: { retryAfterSec: number; scope: string } | null = null;
  await page.route('**/admin/login', async (route) => {
    if (route.request().method() !== 'POST') return route.continue();
    sent.push((route.request().postDataJSON() as { deviceId?: string }).deviceId ?? '');
    if (!lockout) return route.continue();
    // A server whose wrong-PIN limit is full (D-76) answers 429 to the right PIN too; the real answer lends its CORS headers.
    const response = await route.fetch();
    return route.fulfill({
      response,
      status: 429,
      headers: { ...response.headers(), 'retry-after': String(lockout.retryAfterSec) },
      body: JSON.stringify({ error: { code: 'rateLimited', message: 'Too many wrong PINs', details: lockout } }),
    });
  });

  await signIn(page, OWNER_PIN);
  await expect(nav(page).getByText('Касса', { exact: true })).toBeVisible();
  const kept = await page.evaluate(() => localStorage.getItem('clubshell.admin.device'));
  expect(kept).toMatch(/^[A-Za-z0-9_-]{43}$/);
  expect(sent).toEqual([kept]);

  await page.getByRole('button', { name: 'Выйти' }).click();
  await expect(page.getByText('Введите PIN')).toBeVisible();
  expect(await page.evaluate(() => localStorage.getItem('clubshell.admin.device'))).toBe(kept);

  const enterPin = async (): Promise<void> => {
    for (const d of OWNER_PIN) await page.keyboard.press(d);
    await page.keyboard.press('Enter');
  };
  lockout = { retryAfterSec: 840, scope: 'source' };
  await enterPin();
  await expect(page.getByText('Слишком много неверных PIN. Повторите через 14 мин')).toBeVisible();
  lockout = { retryAfterSec: 7_000, scope: 'club' };
  await enterPin();
  await expect(
    page.getByText(
      'Слишком много неверных PIN с новых устройств. Войдите с компьютера, где уже входили, или повторите через 2 ч',
    ),
  ).toBeVisible();
  lockout = { retryAfterSec: 80_000, scope: 'trusted' };
  await enterPin();
  await expect(page.getByText('Слишком много неверных PIN в клубе. Повторите через 23 ч')).toBeVisible();
  expect(sent).toEqual([kept, kept, kept, kept]);
});

test('a new PIN ends the other sessions of its member and keeps the one that changed it', async ({ request }) => {
  // D-77, the mock as the server: a console that went on with another session of that member would get 401.
  const owner = await tokenFor(request, OWNER_PIN);
  const newPin = (): string => String(10_000_000 + (randomBytes(4).readUInt32BE() % 90_000_000));
  const me = async (token: string): Promise<number> =>
    (await request.get(`${API}/admin/me`, { headers: auth(token) })).status();
  const add = async (name: string, role: string, pin: string): Promise<string> => {
    const res = await request.post(`${API}/admin/staff`, { headers: auth(owner), data: { name, role, pin } });
    expect(res.ok(), await res.text()).toBeTruthy();
    return ((await res.json()) as { id: string }).id;
  };
  const setPin = async (token: string, id: string, pin: string): Promise<void> => {
    const res = await request.patch(`${API}/admin/staff/${id}`, { headers: auth(token), data: { pin } });
    expect(res.ok(), await res.text()).toBeTruthy();
  };

  // The owner gives a cashier a new PIN: every session of the old one ends.
  const cashierPin = newPin();
  const cashier = await add('E2E смена PIN кассира', 'cashier', cashierPin);
  const sessions = [await tokenFor(request, cashierPin), await tokenFor(request, cashierPin)];
  const next = newPin();
  await setPin(owner, cashier, next);
  for (const token of sessions) expect(await me(token)).toBe(401);
  expect(await me(await tokenFor(request, next))).toBe(200);

  // An owner who changes their own PIN stays in that session; their other one ends, other members' do not.
  const ownerPin = newPin();
  const second = await add('E2E смена своего PIN', 'owner', ownerPin);
  const here = await tokenFor(request, ownerPin);
  const there = await tokenFor(request, ownerPin);
  await setPin(here, second, newPin());
  expect(await me(here)).toBe(200);
  expect(await me(there)).toBe(401);
  expect(await me(owner)).toBe(200);
});

test('the owner sees every section', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  for (const label of ['Касса', 'Настройка клуба', 'Бизнес', 'Тарифы и цены', 'Отчёты', 'Персонал']) {
    await expect(nav(page).getByText(label, { exact: true })).toBeVisible();
  }
});

test('a cashier sees only the counter and cannot change club settings', async ({ page, request }) => {
  await signIn(page, CASHIER_PIN);
  await expect(nav(page).getByText('Касса', { exact: true })).toBeVisible();
  await expect(nav(page).getByText('Настройка клуба', { exact: true })).toHaveCount(0);
  await expect(nav(page).getByText('Отчёты', { exact: true })).toHaveCount(0);

  // Hiding the menu is not the guard: the server refuses the owner-only write too.
  const token = await tokenFor(request, CASHIER_PIN);
  const res = await request.patch(`${API}/admin/club`, {
    headers: auth(token),
    data: { branding: { clubName: 'Hijacked', accent: '#FF0000', logoUrl: null, wallpaperUrl: null } },
  });
  expect(res.status()).toBe(403);
});

test('the language switch translates the console and survives a reload', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  await page.getByRole('button', { name: /^uz$/i }).click();
  await expect(nav(page).getByText('Xarita', { exact: true })).toBeVisible();
  await page.reload();
  await expect(nav(page).getByText('Xarita', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: /^ru$/i }).click();
  await expect(nav(page).getByText('Карта', { exact: true })).toBeVisible();
});

test('a shift opens with starting cash and closes with the counted difference', async ({ page }) => {
  await closeShift(page.request);
  await signIn(page, OWNER_PIN, { shift: false });
  // No shift: the console asks for one at once; the owner may put it off and open it on the Смена page.
  const gate = page.getByRole('dialog', { name: 'Открыть смену' });
  await expect(gate).toBeVisible();
  await gate.getByRole('button', { name: 'Позже' }).click();
  await expect(gate).toHaveCount(0);
  await nav(page).getByRole('button', { name: 'Смена', exact: true }).click();
  await page.getByLabel('Наличные в кассе на начало').fill('100000');
  await page.getByRole('button', { name: 'Открыть смену' }).click();
  await expect(page.getByText('Смена открыта')).toBeVisible();

  await page.getByLabel('Посчитано в кассе').fill('90000');
  await page.getByRole('button', { name: 'Закрыть смену' }).click();
  // A difference is asked once more, with the sum on the button.
  await page.getByRole('button', { name: /^Закрыть с расхождением −10\s000/ }).click();
  await expect(page.getByText('Смена закрыта')).toBeVisible();
  // Z-report: 100 000 expected, 90 000 counted.
  await expect(page.getByText('−10 000').first()).toBeVisible();
});

test('the price takes the day rate and only the single best discount', async ({ request }) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const headers = auth(owner);

  // Every day +20 %, and a happy hour (−30 %) that covers the whole clock in two halves.
  const everyDay = [0, 1, 2, 3, 4, 5, 6];
  const patch = await request.patch(`${API}/admin/club`, {
    headers,
    data: {
      pricing: { weekdayPct: everyDay.map(() => 120), holidays: [], holidayPct: 120 },
      happyHours: [
        { id: 'hh-am', name: 'Весь день', days: everyDay, from: '00:00', to: '12:00', discountPct: 30, zones: [] },
        { id: 'hh-pm', name: 'Весь день', days: everyDay, from: '12:00', to: '00:00', discountPct: 30, zones: [] },
      ],
    },
  });
  expect(patch.ok()).toBeTruthy();

  const tariffs = (await (await request.get(`${API}/admin/tariffs`, { headers })).json()) as {
    items: { id: string; name: string }[];
  };
  const standard = tariffs.items.find((t) => t.name === 'Standard');
  const pcs = (await (await request.get(`${API}/admin/pcs`, { headers })).json()) as { items: { id: string }[] };
  expect(standard).toBeTruthy();
  const pcId = pcs.items[0]?.id;

  async function quoteFor(groupId: string | null): Promise<{
    dayPct: number;
    discountPct: number;
    discountReason: string | null;
    total: { amount: number };
  }> {
    let userId: string | null = null;
    if (groupId) {
      const created = await request.post(`${API}/admin/clients`, {
        headers,
        data: {
          gender: 'male',
          birthDate: ADULT_BIRTH_DATE,
          username: `e2e-${groupId}-${Date.now()}`,
          displayName: `E2E ${groupId}`,
          groupId,
        },
      });
      expect(created.ok()).toBeTruthy();
      userId = ((await created.json()) as { client: { id: string } }).client.id;
    }
    const res = await request.post(`${API}/admin/quote`, {
      headers,
      data: { tariffId: standard!.id, pcId, minutes: 60, userId },
    });
    expect(res.ok()).toBeTruthy();
    return res.json();
  }

  // 12 000 sum/h × 120 % × (100 − 30) % = 10 080 sum.
  const walkIn = await quoteFor(null);
  expect(walkIn.dayPct).toBe(120);
  expect(walkIn.discountPct).toBe(30);
  expect(walkIn.total.amount).toBe(1_008_000);

  // Staff group (−50 %) beats the happy hour; the discounts do not stack.
  const staff = await quoteFor('staff');
  expect(staff.discountPct).toBe(50);
  expect(staff.discountReason).toBe('Сотрудник');
  expect(staff.total.amount).toBe(720_000);

  // Student group (−15 %) loses to the happy hour.
  const student = await quoteFor('student');
  expect(student.discountPct).toBe(30);
});

test('the player-screen settings are saved on the server', async ({ page, request }) => {
  await signIn(page, OWNER_PIN);
  // The name lives with the logo and the colour under «Интерфейс и логотипы» (D-93).
  await page.goto('/#/interface');
  const name = page.getByLabel('Название клуба');
  await name.fill('E2E Arena');
  const save = page.getByRole('button', { name: 'Сохранить', exact: true });
  await save.click();
  // The save bar gives way to a short confirmation.
  await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();
  await expect(save).toHaveCount(0);

  const owner = await tokenFor(request, OWNER_PIN);
  const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
    branding: { clubName: string };
  };
  expect(club.branding.clubName).toBe('E2E Arena');
});

test('the owner turns on «x2» for top-ups under «Бонусы и акции» and a desk top-up is doubled (D-84)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const off = async (): Promise<void> => {
    await request.patch(`${API}/admin/club`, { headers: auth(owner), data: { topUpPromo: { enabled: false } } });
  };
  try {
    await signIn(page, OWNER_PIN);
    // One click from the rail: the bonus tab of «Тарифы и цены».
    await nav(page).getByText('Бонусы и акции', { exact: true }).click();
    await expect(page.getByRole('tab', { name: 'Бонусы и акции' })).toHaveAttribute('aria-selected', 'true');
    const promo = page.getByTestId('topup-promo');
    await page.getByRole('switch', { name: 'Акция включена' }).click();
    await promo.getByRole('button', { name: 'x2', exact: true }).click();
    await expect(promo).toContainText('Итого на счёт: x2');
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();

    const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
      topUpPromo: { enabled: boolean; bonusPct: number; from: string | null };
    };
    expect(club.topUpPromo).toMatchObject({ enabled: true, bonusPct: 100, from: null });

    await ensureShift(request);
    const member = await newClient(request, 'x2-member');
    // The top-up sheet says the bonus before the money is taken, by the same rule.
    await page.goto('/#/map');
    await expect(page.getByRole('heading', { name: 'Карта зала' })).toBeVisible();
    await page.keyboard.press('/');
    await page.keyboard.type(member.username);
    await page
      .getByRole('option')
      .filter({ hasText: member.username })
      .getByRole('button', { name: 'Пополнить' })
      .click();
    const sheet = page.getByRole('dialog', { name: /^Пополнить · / });
    await sheet.getByLabel('Сумма').fill('20000');
    await expect(sheet.locator('[data-topup-bonus-preview]')).toContainText(/20\s000 сум по акции \+100%/);
    await sheet.press('Escape');
    await expect(sheet).toHaveCount(0);
    const topUp = await moneyPost(request, '/admin/wallet/topup', {
      userId: member.id,
      amount: 2_000_000,
      method: 'cash',
    });
    expect(topUp.ok(), await topUp.text()).toBeTruthy();
    const paid = (await topUp.json()) as { bonus: { amount: number }; balance: { amount: number } };
    // D-106: the doubled part goes to the bonus account, the balance is the money paid.
    expect([paid.bonus.amount, paid.balance.amount]).toEqual([2_000_000, 2_000_000]);
  } finally {
    await off();
  }
});

test('the owner creates, lists, edits and deletes a promo code under «Бонусы и акции», saved at once; a client redeems it once', async ({
  page,
  request,
}) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  type Promo = {
    code: string;
    kind: string;
    value: number;
    usesLeft: number | null;
    expiresAt: string | null;
    used: number;
  };
  const promos = async (): Promise<Promo[]> =>
    ((await (await request.get(`${API}/admin/club`, { headers: owner })).json()) as { promoCodes: Promo[] }).promoCodes;
  const code = `E2E${Date.now().toString(36).toUpperCase()}`;
  const d = new Date(Date.now() + 30 * 86_400_000);
  const until = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;

  await signIn(page, OWNER_PIN);
  await nav(page).getByText('Бонусы и акции', { exact: true }).click();
  const section = page.getByTestId('promo-codes');
  // The codes are a list across the page, not a squashed inline form: the seeded WELCOME reads in words.
  const welcome = section.getByRole('row').filter({ hasText: 'WELCOME' });
  await expect(welcome).toContainText(/\+10\s000 сум бонусов/);
  await expect(welcome).toContainText('Активен');
  expect((await section.boundingBox())!.width).toBeGreaterThan(1000);

  // Create: a dialog with labelled fields, checked before it is sent.
  await page.getByRole('button', { name: 'Новый промокод' }).click();
  const dialog = page.getByRole('dialog', { name: 'Новый промокод' });
  await expect(dialog.getByLabel('Код')).toHaveValue(/^[A-Z0-9]{8}$/);
  await dialog.getByLabel('Код').fill('welcome');
  await dialog.getByRole('button', { name: 'Создать' }).click();
  await expect(dialog.getByRole('alert')).toHaveText('Такой код уже есть');
  await dialog.getByLabel('Код').fill('');
  await expect(dialog.getByRole('alert')).toHaveText('Введите код');
  await dialog.getByLabel('Код').fill(code.toLowerCase());
  await dialog.getByLabel('Бонус клиенту').fill('20000');
  await dialog.getByLabel('Сколько раз можно применить').fill('5');
  await dialog.getByLabel('Действует до').fill(until);
  await dialog.getByRole('button', { name: 'Создать' }).click();
  await expect(dialog).toHaveCount(0);
  await expect(section.getByRole('status')).toHaveText(`Промокод ${code} создан`);
  const row = section.getByRole('row').filter({ hasText: code });
  await expect(row).toContainText(/\+20\s000 сум бонусов/);
  await expect(row).toContainText('0 / 5');
  await expect(row).toContainText('Активен');
  // Saved by the dialog itself: nothing waits for the page's save bar.
  await expect(page.getByText('Есть несохранённые изменения')).toHaveCount(0);
  const created = (await promos()).find((p) => p.code === code)!;
  expect(created).toMatchObject({ kind: 'bonus', value: 2_000_000, usesLeft: 5, used: 0 });
  expect(Date.parse(created.expiresAt!)).toBeGreaterThan(d.getTime() - 86_400_000);

  // Redeemed (any case) into the bonus account (D-106), once per client.
  const first = await newClient(request, 'promo-a');
  const redeemed = await moneyPost(request, '/admin/promo/redeem', { userId: first.id, code: code.toLowerCase() });
  expect(redeemed.ok(), await redeemed.text()).toBeTruthy();
  expect(((await redeemed.json()) as { bonusBalance: { amount: number } }).bonusBalance.amount).toBe(2_000_000);
  const again = await moneyPost(request, '/admin/promo/redeem', { userId: first.id, code });
  expect(again.status()).toBe(400);
  expect(await reasonOf(again)).toBe('exhausted');

  // Edit: the sum and the date; the code and the limit stay (server counters), the uses read back.
  await page.reload();
  await expect(row).toContainText('1 / 5');
  await row.getByRole('button', { name: `Изменить ${code}` }).click();
  const edit = page.getByRole('dialog', { name: `Промокод ${code}` });
  await expect(edit.getByLabel('Сколько раз можно применить')).toHaveValue('осталось 4');
  await edit.getByLabel('Бонус клиенту').fill('25000');
  await edit.getByLabel('Действует до').fill('');
  await edit.getByRole('button', { name: 'Сохранить' }).click();
  await expect(edit).toHaveCount(0);
  await expect(row).toContainText(/\+25\s000 сум бонусов/);
  await expect(row).toContainText('без срока');
  await expect(row).toContainText('1 / 5');
  expect((await promos()).find((p) => p.code === code)).toMatchObject({
    value: 2_500_000,
    usesLeft: 4,
    used: 1,
    expiresAt: null,
  });
  const second = await newClient(request, 'promo-b');
  const more = await moneyPost(request, '/admin/promo/redeem', { userId: second.id, code });
  expect(more.ok(), await more.text()).toBeTruthy();
  expect(((await more.json()) as { bonusBalance: { amount: number } }).bonusBalance.amount).toBe(2_500_000);

  // Delete, behind a confirmation: «Отмена» keeps it, «Удалить» removes it for good.
  await row.getByRole('button', { name: `Удалить ${code}` }).click();
  const confirm = page.getByRole('dialog', { name: `Удалить промокод ${code}?` });
  await confirm.getByRole('button', { name: 'Отмена' }).click();
  await expect(confirm).toHaveCount(0);
  await expect(row).toBeVisible();
  await row.getByRole('button', { name: `Удалить ${code}` }).click();
  await confirm.getByRole('button', { name: 'Удалить', exact: true }).click();
  await expect(confirm).toHaveCount(0);
  await expect(row).toHaveCount(0);
  await expect(section.getByRole('status')).toHaveText(`Промокод ${code} удалён`);
  expect((await promos()).some((p) => p.code === code)).toBe(false);
  await expect(welcome).toBeVisible();
  const third = await newClient(request, 'promo-c');
  const gone = await moneyPost(request, '/admin/promo/redeem', { userId: third.id, code });
  expect(gone.status()).toBe(404);
});

test('the owner sets the screensaver of the free PCs on «Экран игрока»; the PCs get it with the club config (D-87)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  try {
    await signIn(page, OWNER_PIN);
    await page.goto('/#/club');
    await page.getByRole('switch', { name: 'Заставка включена' }).click();
    await page.getByRole('button', { name: 'Добавить картинку или видео' }).click();
    await page
      .getByTestId('screensaver-items')
      .getByLabel('Ссылка на картинку или видео')
      .fill('https://cdn.example.com/promo.mp4');
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();

    const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
      screensaver: { enabled: boolean; afterMinutes: number; items: { url: string; type: string }[] };
    };
    // A clip by its extension: «Видео» without touching the switch.
    expect(club.screensaver).toMatchObject({
      enabled: true,
      afterMinutes: 5,
      items: [{ url: 'https://cdn.example.com/promo.mp4', type: 'video' }],
    });
    const pc = await registerAgent(request, 'screensaver');
    const config = (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
      shell: { club: { screensaver?: { enabled: boolean; afterSec: number } } };
    };
    expect(config.shell.club.screensaver).toMatchObject({ enabled: true, afterSec: 300 });

    const bad = await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: {
        screensaver: { enabled: true, afterMinutes: 5, items: [{ url: 'promo.mp4', type: 'video', durationSec: 10 }] },
      },
    });
    expect(bad.status()).toBe(400);
  } finally {
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { screensaver: { enabled: false, afterMinutes: 5, items: [] } },
    });
  }
});

test('the PCs browsers are private by default and the owner can turn it off on «Экран игрока» (D-112)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  type Limits = Record<string, unknown> & { browserIncognito?: boolean };
  const limits = async (): Promise<Limits> =>
    ((await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as { limits: Limits }).limits;
  const pc = await registerAgent(request, 'browser');
  const incognito = async (): Promise<boolean> =>
    (
      (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
        games: { browser: { incognito: boolean } };
      }
    ).games.browser.incognito;
  try {
    expect((await limits()).browserIncognito).toBe(true);
    expect(await incognito()).toBe(true);

    await signIn(page, OWNER_PIN);
    await page.goto('/#/club');
    const toggle = page.getByRole('switch', { name: 'Браузер всегда в режиме инкогнито' });
    await expect(toggle).toBeChecked();
    await toggle.click();
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();

    expect((await limits()).browserIncognito).toBe(false);
    expect(await incognito()).toBe(false);
  } finally {
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { limits: { ...(await limits()), browserIncognito: true } },
    });
  }
});

test('players may open the NVIDIA panel by default; AMD and Intel only once the owner allows it (D-127)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  type Limits = Record<string, unknown> & { gpuPanelOtherVendors?: boolean };
  const limits = async (): Promise<Limits> =>
    ((await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as { limits: Limits }).limits;
  const pc = await registerAgent(request, 'gpu-panel');
  const config = async (): Promise<{ players: boolean; others: boolean }> => {
    const body = (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
      shell: { features: { gpuPanel: boolean } };
      games: { gpuPanel: { otherVendorsForPlayers: boolean } };
    };
    return { players: body.shell.features.gpuPanel, others: body.games.gpuPanel.otherVendorsForPlayers };
  };
  try {
    expect((await limits()).gpuPanelOtherVendors).toBe(false);
    expect(await config()).toEqual({ players: true, others: false });

    await signIn(page, OWNER_PIN);
    await page.goto('/#/club');
    await expect(page.getByRole('switch', { name: 'Игроки могут открывать панель видеокарты' })).toBeChecked();
    const others = page.getByRole('switch', { name: 'Игроки могут открывать панели AMD и Intel' });
    await expect(others).not.toBeChecked();
    await others.click();
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();

    expect((await limits()).gpuPanelOtherVendors).toBe(true);
    expect(await config()).toEqual({ players: true, others: true });
    const bad = await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { limits: { ...(await limits()), gpuPanelOtherVendors: 'yes' } },
    });
    expect(bad.status()).toBe(400);
  } finally {
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { limits: { ...(await limits()), gpuPanelOtherVendors: false } },
    });
  }
});

test('the owner uploads the club logo and picks the PCs theme under «Интерфейс и логотипы»; the PCs get both (D-93)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const png = Buffer.from(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==',
    'base64',
  );
  const before = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
    branding: Record<string, unknown>;
  };
  try {
    await signIn(page, OWNER_PIN);
    await nav(page).getByText('Интерфейс и логотипы', { exact: true }).click();
    await page
      .getByTestId('picture-logo')
      .locator('input[type=file]')
      .setInputFiles({ name: 'logo.png', mimeType: 'image/png', buffer: png });
    await expect(page.getByTestId('picture-logo').locator('img')).toBeVisible();
    await page.getByRole('radio', { name: /Daylight/ }).click();
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();

    const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
      branding: { logoUrl: string; theme: string };
    };
    expect(club.branding.theme).toBe('light');
    expect(club.branding.logoUrl).toMatch(/^\/api\/v1\/media\//);
    // Anyone reads the picture back (a PC's lock screen has no token); the rail shows it.
    const served = await request.get(`${API.replace(/\/api\/v1$/, '')}${club.branding.logoUrl}`);
    expect(served.headers()['content-type']).toContain('image/png');
    await expect(page.locator('aside img').first()).toBeVisible();

    const pc = await registerAgent(request, 'brand');
    const config = (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
      shell: { theme: string };
    };
    expect(config.shell.theme).toBe('light');

    // Only pictures pass: an SVG dressed as a PNG is refused.
    const svg = await request.post(`${API}/admin/media?kind=logo`, {
      headers: { ...auth(owner), 'Content-Type': 'image/png' },
      data: Buffer.from('<svg xmlns="http://www.w3.org/2000/svg"/>'),
    });
    expect(svg.status()).toBe(400);
  } finally {
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { branding: { ...before.branding, theme: 'default' } },
    });
  }
});

test('the owner lays out the player screens in the designer, sees them in the preview and the PCs get the look (D-105)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const before = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
    branding: Record<string, unknown>;
    features: Record<string, unknown>;
  };
  try {
    await signIn(page, OWNER_PIN);
    await nav(page).getByText('Интерфейс и логотипы', { exact: true }).click();
    const preview = page.getByRole('img', { name: /Предпросмотр/ });

    // Lock screen: the logo in the middle, larger, no clock, the owner's title.
    await page.getByRole('tab', { name: 'Экран входа' }).click();
    await page.getByRole('radio', { name: 'В центре' }).click();
    await page.getByRole('group', { name: 'Размер логотипа' }).getByRole('button', { name: 'XL' }).click();
    await page.getByRole('switch', { name: 'Часы', exact: true }).click();
    await page.getByRole('textbox', { name: /^Заголовок/ }).fill('Вход в зал');
    await expect(preview.getByTestId('preview-title')).toHaveText('Вход в зал');
    await expect(preview.getByTestId('preview-brand')).toHaveAttribute('data-position', 'center');

    // Idle screen: the bottom left only frees up once the prices are off.
    await page.getByRole('tab', { name: 'Заставка' }).click();
    await expect(page.getByRole('radio', { name: 'Слева внизу' })).toBeDisabled();
    await page.getByRole('switch', { name: 'Тарифы', exact: true }).click();
    await page.getByRole('radio', { name: 'Слева внизу' }).click();
    await page.getByRole('textbox', { name: /^Призыв/ }).fill('Нажмите любую клавишу');
    await expect(preview.getByTestId('preview-cta')).toContainText('Нажмите любую клавишу');
    // The English line stays the shell's own until the owner writes one.
    await page.getByRole('group', { name: 'Язык текста' }).getByRole('button', { name: 'EN' }).click();
    await expect(preview.getByTestId('preview-cta')).toContainText('Touch to start');

    // A tint the theme's text cannot read on is warned about and shown as the PCs will show it.
    await page.getByLabel('Код тона').fill('#C8D2DC');
    await expect(page.getByText(/На этом тоне текст темы не читается/)).toBeVisible();
    await page.getByRole('radio', { name: 'JetBrains Mono' }).click();

    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();

    const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
      branding: {
        font: string;
        tint: string;
        lock: { logo: { position: string; size: string }; clock: boolean; title: { ru: string } };
        idle: { logo: { position: string }; prices: boolean; cta: { ru: string } };
      };
    };
    expect(club.branding.font).toBe('mono');
    expect(club.branding.tint).toBe('#C8D2DC');
    expect(club.branding.lock).toMatchObject({
      logo: { position: 'center', size: 'xl' },
      clock: false,
      title: { ru: 'Вход в зал' },
    });
    expect(club.branding.idle).toMatchObject({
      logo: { position: 'bottomLeft' },
      prices: false,
      cta: { ru: 'Нажмите любую клавишу' },
    });

    const pc = await registerAgent(request, 'look');
    const config = (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
      shell: { club: { look: { font: string; lock: { logo: { position: string }; clock: boolean } } } };
    };
    expect(config.shell.club.look.font).toBe('mono');
    expect(config.shell.club.look.lock.logo.position).toBe('center');
    expect(config.shell.club.look.lock.clock).toBe(false);

    // A position the screen cannot take is refused with its field.
    const bad = await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { branding: { ...club.branding, lock: { logo: { position: 'bottomLeft' } } } },
    });
    expect(bad.status()).toBe(400);
    expect(((await bad.json()) as { error: { details: { field: string } } }).error.details.field).toBe(
      'branding.lock.logo.position',
    );
  } finally {
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { branding: before.branding, features: before.features },
    });
  }
});

test('cashier control flags a cash shortfall and quick refunds, and only the owner sees it', async ({
  page,
  request,
}) => {
  const cashier = await tokenFor(request, CASHIER_PIN);
  const headers = auth(cashier);
  const call = async (method: 'GET' | 'POST', path: string, data?: unknown): Promise<any> => {
    const res = await request.fetch(`${API}${path}`, { method, headers, data });
    expect(res.ok(), `${method} ${path}: ${await res.text()}`).toBeTruthy();
    return res.json();
  };

  const current = (await call('GET', '/admin/shift')) as { shift: { openingCash: number } | null };
  if (current.shift) await call('POST', '/admin/shift/close', { closingCash: current.shift.openingCash });

  const overview = (await call('GET', '/admin/overview')) as {
    users: { id: string }[];
    tariffs: { id: string; name: string }[];
    seats: { pc: { id: string; status: string }; session: unknown }[];
  };
  const user = overview.users[0]!;
  const standard = overview.tariffs.find((t) => t.name === 'Standard')!;
  const free = overview.seats.filter((s) => s.pc.status === 'free' && !s.session).map((s) => s.pc.id);

  await call('POST', '/admin/shift/open', { openingCash: 20_000_000 });
  await call('POST', '/admin/wallet/topup', { userId: user.id, amount: 10_000_000, method: 'cash' });
  // Three sessions opened and ended with a refund at once: the classic "sell time, refund it, pocket the cash".
  for (const pcId of free.slice(0, 3)) {
    await call('POST', '/admin/sessions', { pcId, userId: user.id, tariffId: standard.id, minutes: 120 });
    await call('POST', '/admin/sessions/end', { pcId });
  }
  // 300 000 expected in the drawer, 250 000 counted.
  await call('POST', '/admin/shift/close', { closingCash: 25_000_000 });

  expect((await request.get(`${API}/admin/control`, { headers })).status()).toBe(403);

  await signIn(page, OWNER_PIN);
  await page.goto('/#/control');
  await expect(page.getByRole('heading', { name: 'Контроль кассиров' })).toBeVisible();
  await expect(page.getByText('Недостача в кассе при закрытии смены: 50 000 сум').first()).toBeVisible();
  await expect(page.getByText('3 сеанса за смену закрыты с возвратом вскоре после открытия').first()).toBeVisible();
  await expect(page.getByRole('cell', { name: 'Кассир Азиз' }).first()).toBeVisible();
});

test('PC health opens repair tickets from telemetry; staff take them and close them', async ({ page }) => {
  test.skip(
    REAL,
    "The tickets come from the mock's telemetry simulator; the server derives them from Agent telemetry (HealthTests).",
  );
  // The mock plays the Agents' telemetry: PC-15's GPU runs hot, PC-07 heats up day by day, PC-19 lost frames.
  await signIn(page, CASHIER_PIN);
  await expect(page.locator('[aria-label="Нужен ремонт"]').first()).toBeVisible();

  await page.goto('/#/health');
  await expect(page.getByRole('heading', { name: 'Состояние ПК' })).toBeVisible();
  const tickets = page.getByRole('list', { name: 'Заявки на ремонт' });
  const hot = tickets.getByRole('listitem').filter({ hasText: /Видеокарта \d+ °C — перегрев/ });
  await expect(hot).toHaveCount(1);
  await hot.getByRole('button', { name: 'Взять в работу' }).click();
  await expect(hot.getByText('В работе')).toBeVisible();
  await hot.getByRole('button', { name: 'Решено' }).click();
  await expect(tickets.getByRole('listitem').filter({ hasText: /Видеокарта \d+ °C — перегрев/ })).toHaveCount(0);
  // Thresholds are the owner's.
  await expect(page.getByText('Пороги')).toHaveCount(0);
});

test('the owner sees and edits where a game keeps player settings', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/catalog');
  const cs2 = page.getByRole('row').filter({ hasText: 'Counter-Strike 2' });
  await expect(cs2.getByRole('button', { name: 'Пути заданы' })).toBeVisible();

  const rust = page.getByRole('row').filter({ hasText: 'Rust' });
  // D-114: the real server gives Rust its preset of paths; the mock keeps none.
  await rust.getByRole('button', { name: /^(Не заданы|Шаблон)$/ }).click();
  await page.getByLabel('Пути к настройкам игрока').fill('%APPDATA%\\Rust\\cfg');
  await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
  await expect(rust.getByRole('button', { name: 'Пути заданы' })).toBeVisible();
});

test('a game refused for want of administrator rights is flagged, and the owner lets it start without them (SHELL_CHANGES 96)', async ({
  page,
  request,
}) => {
  test.skip(!REAL, "The mock does not edit a game's card.");
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const title = `E2E ICCup ${Date.now()}`;
  const exePath = 'G:\\Warcraft 3\\Launcher.exe';
  const added = await request.post(`${API}/admin/games`, {
    headers: owner,
    data: { title, launcher: 'exe', exePath, category: [] },
  });
  expect(added.ok(), await added.text()).toBeTruthy();
  const id = ((await added.json()) as { game: { id: string } }).game.id;

  // A PC reports error 740, as an Agent does: the card says so.
  const pc = await registerAgent(request, 'elevation');
  await new Promise((r) => setTimeout(r, 1100));
  const report = await agentCall(request, pc, 'POST', `/games/${id}/launch-report`, {
    sessionId: randomUUID(),
    userId: randomUUID(),
    result: {
      ok: false,
      startedAt: new Date().toISOString(),
      error: {
        code: 'gameLaunchFailed',
        message: 'Launcher.exe requires administrator rights',
        details: { stage: 'elevation' },
      },
    },
    durationMs: 120,
    launcher: 'exe',
    antiCheat: { kind: 'none', ok: true },
    phase: 'launch',
  });
  expect(report.status(), await report.text()).toBe(204);

  await signIn(page, OWNER_PIN);
  await page.goto('/#/catalog');
  const row = page.getByRole('row').filter({ hasText: title });
  await expect(row).toContainText('Нужны права администратора');
  await row.getByRole('button', { name: 'Изменить' }).click();
  const editor = page
    .locator('section')
    .filter({ has: page.getByRole('heading', { name: new RegExp(`Игра · ${title}`) }) });
  await expect(editor.getByText(/игра не запустилась .*нужны права администратора/)).toBeVisible();
  const toggle = editor.getByRole('switch', { name: 'Запускать без прав администратора' });
  await expect(toggle).toHaveAttribute('aria-checked', 'false');
  await toggle.click();
  await editor.getByRole('button', { name: 'Сохранить', exact: true }).click();
  await expect(row).not.toContainText('Нужны права администратора');

  // On the PCs: the game says so in the catalog the Agent reads.
  const games = (await (await agentCall(request, pc, 'GET', '/games')).json()) as {
    items: { id: string; runAsInvoker?: boolean }[];
  };
  expect(games.items.find((g) => g.id === id)?.runAsInvoker).toBe(true);
});

test('an iCCup card known to fail online is flagged, and the recommended settings fix it (D-126)', async ({
  page,
  request,
}) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/catalog');
  await page.getByRole('button', { name: 'Добавить игру' }).click();
  const editor = page.locator('section').filter({ has: page.getByRole('heading', { name: 'Новая игра' }) });
  const title = `E2E DotA iCCup ${Date.now()}`;
  await editor.getByLabel('Название').fill(title);
  const advice = editor.getByTestId('iccup-advice');

  // war3.exe itself: past the iCCup Launcher, to Blizzard's servers.
  await editor.getByLabel('Путь к .exe на игровых ПК').fill('G:\\Warcraft III\\war3.exe');
  await expect(advice).toContainText('а не к iCCup Launcher.exe');
  await expect(advice.getByRole('button', { name: 'Применить рекомендованные настройки' })).toHaveCount(0);

  // The launcher without administrator rights and without war3.exe: both said, one button fixes both.
  await editor.getByLabel('Путь к .exe на игровых ПК').fill('G:\\Warcraft III\\iCCup Launcher.exe');
  await expect(advice).toContainText('iCCup Launcher просит права администратора');
  await expect(advice).toContainText('Впишите war3.exe');
  await advice.getByRole('button', { name: 'Применить рекомендованные настройки' }).click();
  await expect(advice).toHaveCount(0);
  await expect(editor.getByRole('switch', { name: 'Запускать с правами администратора' })).toHaveAttribute(
    'aria-checked',
    'true',
  );
  await expect(editor.getByRole('switch', { name: 'Запускать без прав администратора' })).toHaveAttribute(
    'aria-checked',
    'false',
  );
  await expect(editor.getByLabel('Процессы игры')).toHaveValue('war3.exe');
  if (!REAL) return; // the mock does not edit a game's card

  await editor.getByRole('button', { name: 'Добавить', exact: true }).click();
  const row = page.getByRole('row').filter({ hasText: title });
  await expect(row).toBeVisible();
  await expect(row).not.toContainText('онлайн не заработает');

  // A card saved the failing way (an older console, the API) is flagged in the list.
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const bad = `E2E DotA bad ${Date.now()}`;
  const added = await request.post(`${API}/admin/games`, {
    headers: owner,
    data: {
      title: bad,
      launcher: 'exe',
      exePath: 'G:\\Warcraft III\\iCCup Launcher.exe',
      runAsInvoker: true,
      category: [],
    },
  });
  expect(added.ok(), await added.text()).toBeTruthy();
  expect(((await added.json()) as { game: { advice: string[] } }).game.advice).toEqual([
    'iccupNotElevated',
    'iccupNoGameProcess',
  ]);
  await page.reload();
  await expect(page.getByRole('row').filter({ hasText: bad })).toContainText(
    'iCCup настроен так, что онлайн не заработает',
  );
});

test('the owner uploads a trailer to the club server and sees its status and resolution (D-97)', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/catalog');
  await page.getByRole('row').filter({ hasText: 'Counter-Strike 2' }).getByRole('button', { name: 'Изменить' }).click();
  const editor = page
    .locator('section')
    .filter({ has: page.getByRole('heading', { name: /Игра · Counter-Strike 2/ }) });
  const trailer = editor.getByTestId('trailer');

  // Not a video: refused by its bytes, whatever the name says.
  await trailer.getByLabel('Видеофайл ролика').setInputFiles({
    name: 'trailer.mp4',
    mimeType: 'video/mp4',
    buffer: Buffer.from('<!doctype html><title>YouTube</title>'),
  });
  await expect(trailer.getByText('Это не видеофайл: нужен MP4 (H.264) или WebM')).toBeVisible();

  // A small real WebM (320×180): stored, played back from the server, flagged as below the club's 1080p.
  await trailer
    .getByLabel('Видеофайл ролика')
    .setInputFiles(fileURLToPath(new URL('../../../tools/MockServer/assets/trailer-sample.webm', import.meta.url)));
  await expect(trailer.getByRole('status')).toContainText(/Готово · 320×180 · \d+ КБ · загружен/, { timeout: 10_000 });
  await expect(trailer.getByText(/Ниже 1080p \(320×180\)/)).toBeVisible();
  await expect(trailer.locator('video')).toHaveAttribute('src', /\/api\/v1\/trailers\/[0-9a-f-]{36}$/);
  await expect(page.getByRole('row').filter({ hasText: 'Counter-Strike 2' })).toContainText('Есть');

  // «Найти трейлеры»: the mock finds one for every Steam game without one.
  if (!REAL) {
    await page.getByRole('button', { name: 'Найти трейлеры' }).click();
    await expect(page.getByText(/Найдено трейлеров: \d+ из \d+/)).toBeVisible({ timeout: 10_000 });
  }
});

test('saving only the zones of a game sends only its zones (SHELL_CHANGES 61)', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/catalog');
  await page.getByRole('row').filter({ hasText: 'Apex Legends' }).getByRole('button', { name: 'Изменить' }).click();
  const editor = page.locator('section').filter({ has: page.getByRole('heading', { name: /Игра · Apex Legends/ }) });
  await editor.getByRole('button', { name: 'Bootcamp', exact: true }).click();

  // A PUT of the card would make a starter game the club's, and the seed would stop updating it.
  const sent: string[] = [];
  page.on('request', (r) => {
    if (r.method() === 'PUT' && r.url().includes('/admin/games/')) sent.push(new URL(r.url()).pathname);
  });
  await editor.getByRole('button', { name: 'Сохранить', exact: true }).click();
  await expect.poll(() => sent.length).toBe(1);
  expect(sent[0]).toMatch(/\/admin\/games\/[^/]+\/zones$/);
});

test('the owner sees every club of the network and adds one', async ({ page, request }) => {
  test.skip(REAL, 'The club network answers 501 on the central server (DESIGN D-19).');
  const cashier = await tokenFor(request, CASHIER_PIN);
  expect((await request.get(`${API}/admin/network`, { headers: auth(cashier) })).status()).toBe(403);

  await signIn(page, OWNER_PIN);
  await page.goto('/#/network');
  await expect(page.getByRole('heading', { name: /Сеть клубов/ })).toBeVisible();
  // The local club (renamed by an earlier test) plus the two demo neighbours.
  await expect(page.getByRole('article')).toHaveCount(3);
  await expect(page.getByText('этот сервер')).toHaveCount(1);
  for (const name of ['CyberArena Чиланзар', 'CyberArena Самарканд']) {
    await expect(page.getByRole('article', { name })).toBeVisible();
  }

  await page.getByLabel('Название').fill('CyberArena Бухара');
  await page.getByLabel('Город').fill('Бухара');
  await page.getByRole('button', { name: 'Добавить', exact: true }).click();
  const added = page.getByRole('article', { name: 'CyberArena Бухара' });
  await expect(added).toBeVisible();
  await expect(added.getByText('играют сейчас')).toBeVisible();
});

test('a money action retried after a lost answer is applied once (Idempotency-Key)', async ({ page, request }) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const username = `e2e-promo-${Date.now()}`;
  const created = await request.post(`${API}/admin/clients`, {
    headers: auth(owner),
    data: { gender: 'male', birthDate: ADULT_BIRTH_DATE, username, displayName: 'E2E Промокод' },
  });
  expect(created.ok()).toBeTruthy();

  await signIn(page, CASHIER_PIN);
  await page.goto('/#/clients');
  await page.getByRole('row').filter({ hasText: username }).click();
  await page.getByLabel('Промокод').fill('WELCOME');

  // The server applies the code, but its answer is lost on the way back; the cashier presses again.
  const keys: string[] = [];
  await page.route('**/admin/promo/redeem', async (route) => {
    if (route.request().method() !== 'POST') return route.continue();
    keys.push(route.request().headers()['idempotency-key'] ?? '');
    if (keys.length > 1) return route.continue();
    await route.fetch();
    return route.abort('failed');
  });
  const apply = page.getByRole('button', { name: 'Применить' });
  await apply.click();
  await expect(page.getByText(/Нет связи с сервером/)).toBeVisible();
  await apply.click();
  await expect(page.getByText(/Промокод применён/)).toBeVisible();

  expect(keys).toHaveLength(2);
  expect(keys[0]).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  expect(keys[1]).toBe(keys[0]);
  // WELCOME is 10 000 sum, credited once — to the bonus account (D-106), not the balance.
  const found = (await (await request.get(`${API}/admin/clients?q=${username}`, { headers: auth(owner) })).json()) as {
    items: { balance: { amount: number }; bonus: { amount: number } }[];
  };
  expect([found.items[0]?.balance.amount, found.items[0]?.bonus.amount]).toEqual([0, 1_000_000]);
});

test('the bonus account (D-106): bonus pays only play time, first; the pay box asks money for the rest; the bar and the cash never see it', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const owner = await tokenFor(request, OWNER_PIN);
  const member = await newClient(request, 'bonus');
  // WELCOME: 10 000 sum to the bonus account only.
  const redeemed = await moneyPost(request, '/admin/promo/redeem', { userId: member.id, code: 'WELCOME' });
  expect(redeemed.ok(), await redeemed.text()).toBeTruthy();
  const bonus = ((await redeemed.json()) as { balance: { amount: number }; bonusBalance: { amount: number } })
    .bonusBalance.amount;
  expect(bonus).toBe(1_000_000);
  const x0 = await shiftState(request);

  // The bar takes the balance only: 0 on it, so a balance sale is refused whatever the bonus.
  const water = await newProduct(request, 'bonus-water', { price: 100_000 });
  const refused = await barSale(request, [{ product: water, qty: 1 }], { method: 'balance', userId: member.id });
  expect(refused.status()).toBe(402);

  // The client card: balance and bonus apart, the bonus marked as play time only; the delete zone names it.
  await signIn(page, OWNER_PIN);
  await page.goto('/#/clients');
  await page.getByRole('row').filter({ hasText: member.username }).click();
  await expect(page.locator('[data-bonus-hint]')).toContainText('только на игровое время');
  await expect(page.locator('[data-delete-bonus]')).toContainText(/10\s000\sсум/);

  // A seat on the map: the bonus pays the time first, the pay box asks money only for the rest. The panel prices the
  // zone's first hourly tariff.
  const hall = (await (await request.get(`${API}/admin/overview`, { headers: auth(owner) })).json()) as {
    seats: { pc: { id: string; number: number; status: string; zone: string }; session: unknown }[];
    tariffs: { id: string; isPackage: boolean; zones: string[] }[];
  };
  const free = hall.seats.find((s) => s.pc.status === 'free' && !s.session)!;
  const tariff = hall.tariffs.find(
    (x) =>
      !x.isPackage && (x.zones.length === 0 || x.zones.some((z) => z.toLowerCase() === free.pc.zone.toLowerCase())),
  )!;
  const quote = (await (
    await request.post(`${API}/admin/quote`, {
      headers: auth(owner),
      data: { tariffId: tariff.id, pcId: free.pc.id, minutes: 120, userId: member.id },
    })
  ).json()) as { total: { amount: number } };
  const price = quote.total.amount;
  const fromBonus = Math.min(bonus, price);
  const rest = price - fromBonus;
  expect(rest).toBeGreaterThan(0);
  // The cashier seats (the owner's money would stay out of the shift, D-101).
  await signIn(page, CASHIER_PIN);
  await expect(page.locator(`#seat-${free.pc.id}`)).toBeVisible();
  await page.keyboard.type(String(free.pc.number));
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
  await page.getByRole('combobox', { name: 'Кто' }).fill(member.username);
  const option = page.getByRole('option').filter({ hasText: member.username });
  await expect(option.locator('[data-hit-bonus]')).toContainText(/10\s000\sсум/);
  await option.click();
  await page.getByRole('button', { name: '2 ч', exact: true }).click();
  await expect(page.locator('[data-bonus-pays]')).toContainText(wholeSum(fromBonus));
  await page.getByRole('button', { name: /^Посадить · Наличные/ }).click();
  await expect(page.getByText(/Сеанс открыт/)).toBeVisible();

  const seat = await seatOf(request, free.pc.id);
  const paid = (
    (await (await request.get(`${API}/admin/clients?q=${member.username}`, { headers: auth(owner) })).json()) as {
      items: { balance: { amount: number }; bonus: { amount: number } }[];
    }
  ).items[0];
  expect(seat.session).toBeTruthy();
  // Only the rest came in as cash; the bonus is used up on the time, the balance holds whatever the payment left over.
  expect(paid?.bonus.amount).toBe(0);
  const x1 = await shiftState(request);
  const cashIn = (x1.x?.topUpByMethod['cash'] ?? 0) - (x0.x?.topUpByMethod['cash'] ?? 0);
  expect(cashIn).toBeGreaterThanOrEqual(rest);
  expect(cashIn).toBeLessThan(price);
  expect((x1.x?.bonusSpent ?? 0) - (x0.x?.bonusSpent ?? 0)).toBe(fromBonus);
  expect((x1.expectedCash ?? 0) - (x0.expectedCash ?? 0)).toBe(cashIn);
  await endAt(request, free.pc.id);
});

test('only the owner reads the API key, Telegram is gone, and signing out revokes the token', async ({
  page,
  request,
}) => {
  const cashier = await tokenFor(request, CASHIER_PIN);
  const settings = (await (await request.get(`${API}/admin/club`, { headers: auth(cashier) })).json()) as Record<
    string,
    unknown
  >;
  expect(settings['apiKey']).toBeUndefined();
  expect(JSON.stringify(settings)).not.toMatch(/telegram/i);
  expect((await request.get(`${API}/admin/club/api-key`, { headers: auth(cashier) })).status()).toBe(403);

  await signIn(page, OWNER_PIN);
  await page.goto('/#/integrations');
  await expect(page.getByLabel('Ключ API')).toHaveValue(/^ck_/);
  await expect(page.getByText('Telegram')).toHaveCount(0);

  const token = await page.evaluate(() => localStorage.getItem('clubshell.admin.token'));
  expect(token).toBeTruthy();
  const loggedOut = page.waitForResponse((r) => r.url().endsWith('/admin/logout') && r.request().method() === 'POST');
  await page.getByRole('button', { name: 'Выйти' }).click();
  expect((await loggedOut).ok()).toBeTruthy();
  await expect(page.getByText('Введите PIN')).toBeVisible();
  expect((await request.get(`${API}/admin/me`, { headers: auth(token ?? '') })).status()).toBe(401);
});

test('a client registered at the counter signs in on a PC with the issued password and the bound card', async ({
  page,
  request,
}) => {
  const username = `e2e-login-${Date.now()}`;
  await signIn(page, CASHIER_PIN);
  await page.goto('/#/clients');
  await page.getByRole('button', { name: 'Новый клиент' }).click();
  await page.getByLabel('Имя').fill('E2E Вход');
  // A login is 3–32 characters, as the server takes it: two are refused before anything is sent.
  await page.getByLabel('Логин').fill('ab');
  await expect(page.getByText('Логин — от 3 до 32 символов')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Создать' })).toBeDisabled();
  await page.getByLabel('Логин').fill(username);
  await page.getByLabel('Номер карты').fill(`CARD-${username}`);
  // D-104: the gender is required, none picked at first.
  await page.getByRole('button', { name: 'Создать' }).click();
  await expect(page.getByText('Укажите пол клиента')).toBeVisible();
  const genders = page.getByRole('group', { name: 'Пол' });
  await expect(genders.getByRole('button', { pressed: true })).toHaveCount(0);
  await genders.getByRole('button', { name: 'Женский' }).click();
  await expect(page.getByText('Укажите пол клиента')).toHaveCount(0);
  // D-107: and the date of birth — required, never in the future, the age beside it.
  await page.getByRole('button', { name: 'Создать' }).click();
  await expect(page.getByText('Укажите дату рождения клиента')).toBeVisible();
  await page.getByLabel('Дата рождения').fill('2999-01-01');
  await page.getByRole('button', { name: 'Создать' }).click();
  await expect(page.getByText('Дата рождения не может быть в будущем')).toBeVisible();
  await page.getByLabel('Дата рождения').fill(ADULT_BIRTH_DATE);
  await expect(page.locator('[data-age]')).toHaveText(/^возраст \d+$/);
  await expect(page.locator('[data-minor-badge]')).toHaveCount(0);
  await page.getByRole('button', { name: 'Создать' }).click();
  const issued = page.getByRole('status').filter({ hasText: 'Пароль клиента' }).locator('.font-mono');
  await expect(issued).toHaveText(/^[a-z2-9]{8}$/);
  const first = (await issued.textContent()) ?? '';

  // The PC side: an agent registers, then signs the client in (POST /auth/login).
  const hwid = `e2e-hwid-${username}`;
  const reg = await request.post(`${API}/agents/register`, {
    headers: { 'X-Club-Key': 'e2e' },
    data: {
      hwid,
      machineName: 'E2E-PC',
      agentVersion: '1.0.0',
      hardware: {
        cpu: { model: 'E2E CPU', cores: 4, threads: 8 },
        gpu: [],
        ramMb: 8192,
        disks: [],
        monitors: [],
        network: { mac: '00:00:00:00:00:99', ip: '10.0.0.99', adapter: 'Ethernet' },
        os: { version: '10.0.22631', build: '22631' },
        peripherals: [],
      },
      ipAddress: '10.0.0.99',
      macAddress: '00:00:00:00:00:99',
    },
  });
  expect(reg.ok()).toBeTruthy();
  const { pcId, accessToken, signingSecret } = (await reg.json()) as {
    pcId: string;
    accessToken: string;
    signingSecret?: string;
  };
  const loginTarget = new URL(`${API}/auth/login`).pathname;
  const login = async (data: Record<string, string>): Promise<number> => {
    const body = JSON.stringify({ pcId, hwid, ...data });
    return (
      await request.post(`${API}/auth/login`, {
        headers: {
          Authorization: `Bearer ${accessToken}`,
          'Content-Type': 'application/json',
          ...signature(signingSecret, 'POST', loginTarget, body),
        },
        data: body,
      })
    ).status();
  };
  expect(await login({ kind: 'password', username, password: first })).toBe(200);
  expect(await login({ kind: 'password', username, password: 'not-the-one' })).toBe(401);
  expect(await login({ kind: 'card', cardId: `CARD-${username}` })).toBe(200);

  // D-103: the desk types the new password itself (shown on demand) — a permanent one; the old one stops working.
  const field = page.getByLabel('Новый пароль');
  await expect(page.getByRole('button', { name: 'Сменить пароль' })).toBeDisabled();
  await field.fill('my-own-77');
  await expect(field).toHaveAttribute('type', 'password');
  await page.getByRole('button', { name: 'Показать пароль' }).click();
  await expect(field).toHaveAttribute('type', 'text');
  await page.getByRole('button', { name: 'Сменить пароль' }).click();
  await expect(page.getByText('Пароль изменён')).toBeVisible();
  await expect(field).toHaveValue('');
  expect(await login({ kind: 'password', username, password: first })).toBe(401);
  expect(await login({ kind: 'password', username, password: 'my-own-77' })).toBe(200);
  expect(await login({ kind: 'password', username, password: 'my-own-77' })).toBe(200);

  // «Сгенерировать» fills in one easy to read out, visible before it is saved.
  await page.getByRole('button', { name: 'Сгенерировать' }).click();
  await expect(field).toHaveValue(/^[a-z2-9]{8}$/);
  await expect(field).toHaveAttribute('type', 'text');
  const generated = await field.inputValue();
  await page.getByRole('button', { name: 'Сменить пароль' }).click();
  await expect(page.getByText('Пароль изменён')).toBeVisible();
  expect(await login({ kind: 'password', username, password: generated })).toBe(200);
});

test('a client registered by name alone gets a login from the server, shown once with the password (D-92)', async ({
  page,
}) => {
  await signIn(page, CASHIER_PIN);
  await page.goto('/#/clients');
  await page.getByRole('button', { name: 'Новый клиент' }).click();
  await page.getByLabel('Имя').fill('Турсунов Бобур');
  await expect(page.getByText('Пусто — придумаем по телефону или имени')).toBeVisible();
  await page.getByRole('group', { name: 'Пол' }).getByRole('button', { name: 'Мужской' }).click();
  await page.getByLabel('Дата рождения').fill(ADULT_BIRTH_DATE);
  await page.getByRole('button', { name: 'Создать' }).click();

  const login = page.getByRole('status').filter({ hasText: 'Логин клиента придуман сервером' }).locator('.font-mono');
  await expect(login).toHaveText(/^tursunov\.bobur\d*$/);
  const made = (await login.textContent()) ?? '';
  await expect(page.getByText(`@${made}`, { exact: true })).toBeVisible();
  await expect(page.getByRole('status').filter({ hasText: 'Пароль клиента' }).locator('.font-mono')).toHaveText(
    /^[a-z2-9]{8}$/,
  );

  // The next client of the same name gets the next free login.
  await page.getByRole('button', { name: 'Новый клиент' }).click();
  await page.getByLabel('Имя').fill('Турсунов Бобур');
  await page.getByRole('group', { name: 'Пол' }).getByRole('button', { name: 'Мужской' }).click();
  await page.getByLabel('Дата рождения').fill(ADULT_BIRTH_DATE);
  await page.getByRole('button', { name: 'Создать' }).click();
  await expect(login).toHaveText(/^tursunov\.bobur\d+$/);
  expect(await login.textContent()).not.toBe(made);
});

test("the owner's top-up stays out of the cashier's shift and shows in «Операции владельца» (D-101)", async ({
  page,
  request,
}) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const username = `e2e-own-${Date.now()}`;
  const created = await request.post(`${API}/admin/clients`, {
    headers: owner,
    data: { gender: 'male', birthDate: ADULT_BIRTH_DATE, username, displayName: 'E2E Владелец' },
  });
  expect(created.ok()).toBeTruthy();
  await closeShift(request);
  await signIn(page, OWNER_PIN);
  const before = (await (await request.get(`${API}/admin/shift`, { headers: cashier })).json()) as {
    x: { topUpCash: number };
    expectedCash: number;
  };

  await expect(page.getByRole('heading', { name: 'Карта зала' })).toBeVisible();
  await page.keyboard.press('/');
  await page.keyboard.type(username);
  await page.getByRole('option').filter({ hasText: username }).getByRole('button', { name: 'Пополнить' }).click();
  const sheet = page.getByRole('dialog', { name: 'Пополнить · E2E Владелец' });
  await expect(sheet.getByText('Операция владельца: не войдёт в смену кассира, наличные — у вас')).toBeVisible();
  await sheet.getByLabel('Сумма').fill('30000');
  await sheet.getByRole('radio', { name: 'Наличные' }).click();
  await sheet.getByRole('button', { name: /^Пополнить · Наличные/ }).click();
  await expect(sheet.getByRole('status')).toContainText(/Баланс пополнен · 30\s000 сум/);
  await sheet.press('Escape');

  // The cashier's X, drawer and feed do not have it.
  const after = (await (await request.get(`${API}/admin/shift`, { headers: cashier })).json()) as {
    x: { topUpCash: number };
    expectedCash: number;
  };
  expect([after.x.topUpCash, after.expectedCash]).toEqual([before.x.topUpCash, before.expectedCash]);
  const feed = (await (await request.get(`${API}/admin/shift/operations`, { headers: cashier })).json()) as {
    items: { client: { displayName: string } | null }[];
  };
  expect(feed.items.some((i) => i.client?.displayName === 'E2E Владелец')).toBe(false);
  expect((await request.get(`${API}/admin/shift/operations?owner=true`, { headers: cashier })).status()).toBe(403);

  // The owner reads it on the Смена page, marked «Владелец».
  await page.goto('/#/shift');
  await page.getByRole('combobox', { name: 'Смена' }).selectOption({ label: 'Операции владельца' });
  await expect(page.getByRole('heading', { name: 'Операции владельца' })).toBeVisible();
  const row = page.locator('[data-feed="page"] li').filter({ hasText: 'E2E Владелец' }).first();
  await expect(row).toBeVisible();
  await expect(row.locator('[data-owner-op]')).toHaveText(/Владелец/i);
});

test("the owner's bar sale, seat and extension stay out of the cashier's shift; only the owner voids the sale (D-101)", async ({
  request,
}) => {
  const ownerToken = await tokenFor(request, OWNER_PIN);
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const item = await newProduct(request, 'own-bar', { price: 700_000, stockQty: null });
  const client = await newClient(request, 'own-seat');
  const pc = await registerAgent(request, 'own-seat');
  const tariffId = await standardTariff(request);

  // No shift is needed: the owner sells and seats with the shift closed.
  await closeShift(request);
  const offShift = await barSale(request, [{ product: item, qty: 1 }], { token: ownerToken });
  expect(offShift.status(), await offShift.text()).toBe(201);
  expect(((await offShift.json()) as { sale: { shiftId: string | null } }).sale.shiftId).toBeNull();

  await ensureShift(request);
  const before = await shiftState(request);
  const feedBefore = (await shiftOperations(request)).length;

  const sale = await barSale(request, [{ product: item, qty: 2 }], { token: ownerToken });
  expect(sale.status(), await sale.text()).toBe(201);
  const saleId = ((await sale.json()) as { sale: { id: string } }).sale.id;

  const quote = (await (
    await request.post(`${API}/admin/quote`, {
      headers: cashier,
      data: { tariffId, pcId: pc.pcId, minutes: 60, userId: client.id },
    })
  ).json()) as { total: { amount: number } };
  const open = await moneyPost(
    request,
    '/admin/sessions',
    {
      pcId: pc.pcId,
      userId: client.id,
      tariffId,
      minutes: 60,
      payment: { amount: quote.total.amount, method: 'cash' },
    },
    { token: ownerToken },
  );
  expect(open.status(), await open.text()).toBe(201);
  const extended = await moneyPost(
    request,
    '/admin/sessions/extend',
    { pcId: pc.pcId, minutes: 60, payment: { amount: quote.total.amount, method: 'cash' } },
    { token: ownerToken },
  );
  expect(extended.status(), await extended.text()).toBe(200);

  // The cashier's X, drawer and feed have none of it (the time sold is play time, not the drawer's money).
  const after = await shiftState(request);
  expect(after.x?.shop ?? 0).toBe(before.x?.shop ?? 0);
  expect(after.x?.shopByMethod?.['cash'] ?? 0).toBe(before.x?.shopByMethod?.['cash'] ?? 0);
  expect(after.x?.topUpByMethod['cash']).toBe(before.x?.topUpByMethod['cash']);
  expect(after.expectedCash).toBe(before.expectedCash);
  const feed = await shiftOperations(request);
  expect(feed.length).toBe(feedBefore);

  // The owner's feed has them.
  const ownerFeed = (await (
    await request.get(`${API}/admin/shift/operations?owner=true&limit=200`, { headers: auth(ownerToken) })
  ).json()) as { items: { kind: string; client: { id: string } | null }[] };
  const kinds = ownerFeed.items.map((i) => i.kind);
  expect(kinds).toContain('shopSale');
  expect(ownerFeed.items.some((i) => i.kind === 'sessionOpen' && i.client?.id === client.id)).toBe(true);

  // Only the owner takes the owner's sale back, and the drawer does not move.
  const byCashier = await moneyPost(request, `/admin/shop/sales/${saleId}/void`, { reasonCode: 'mistake' });
  expect(byCashier.status()).toBe(403);
  expect(await reasonOf(byCashier)).toBe('ownerOnly');
  const byOwner = await moneyPost(
    request,
    `/admin/shop/sales/${saleId}/void`,
    { reasonCode: 'mistake' },
    { token: ownerToken },
  );
  expect(byOwner.status(), await byOwner.text()).toBe(200);
  const voided = await shiftState(request);
  expect(voided.x?.shopVoidCount ?? 0).toBe(before.x?.shopVoidCount ?? 0);
  expect(voided.expectedCash).toBe(before.expectedCash);
  await endAt(request, pc.pcId);
});

test('the owner deletes a client with money on the balance, writing it off (D-102)', async ({ page, request }) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const username = `e2e-del-${Date.now()}`;
  const created = await request.post(`${API}/admin/clients`, {
    headers: owner,
    data: { gender: 'male', birthDate: ADULT_BIRTH_DATE, username, displayName: 'E2E Удаление' },
  });
  expect(created.ok()).toBeTruthy();
  const { client } = (await created.json()) as { client: { id: string } };
  const top = await request.post(`${API}/admin/wallet/topup`, {
    headers: { ...owner, 'Idempotency-Key': randomUUID() },
    data: { userId: client.id, amount: 3_000_000, method: 'cash' },
  });
  expect(top.ok()).toBeTruthy();
  await signIn(page, OWNER_PIN);
  await page.goto('/#/clients');
  await page.getByRole('row').filter({ hasText: username }).click();

  const zone = page.locator('[data-delete-client]');
  await expect(zone).toContainText(/На балансе 30\s000 сум — при удалении он будет списан/);
  await zone.getByRole('button', { name: 'Удалить и списать баланс' }).click();
  await expect(zone).toContainText(/Удалить E2E Удаление и списать 30\s000 сум с баланса\?/);
  const deleted = page.waitForResponse(
    (r) => r.url().includes(`/admin/clients/${client.id}`) && r.request().method() === 'DELETE',
  );
  await zone.getByRole('button', { name: 'Да, удалить' }).click();
  const answer = await deleted;
  expect(answer.status()).toBe(200);
  expect(answer.url()).toContain('writeOff=3000000');
  await expect(page.getByRole('row').filter({ hasText: username })).toHaveCount(0);
});

test('the owner lets players create their own account on the PC (D-92)', async ({ page, request }) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const pc = await registerAgent(request, 'signup');
  const register = (): Promise<APIResponse> =>
    agentCall(request, pc, 'POST', '/auth/register', {
      pcId: pc.pcId,
      hwid: pc.hwid,
      displayName: 'Самостоятельный',
      username: `self-${Date.now()}`,
      password: '4321',
      acceptRules: true,
      gender: 'female',
      birthDate: ADULT_BIRTH_DATE,
    });
  try {
    // Off until the owner switches it on.
    const off = await register();
    expect(off.status()).toBe(403);
    expect(((await off.json()) as { error: { details: { reason: string } } }).error.details.reason).toBe(
      'selfSignupDisabled',
    );

    await signIn(page, OWNER_PIN);
    await page.goto('/#/club');
    await page.getByRole('switch', { name: 'Игроки создают аккаунт сами' }).click();
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();
    const config = (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
      shell: { club: { selfSignup?: boolean } };
    };
    expect(config.shell.club.selfSignup).toBe(true);

    const made = await register();
    expect(made.status()).toBe(200);
    const signedIn = (await made.json()) as {
      user: { role: string; balance: { amount: number } };
      accessToken: string;
    };
    expect(signedIn.user).toMatchObject({ role: 'member', balance: { amount: 0 } });
    expect(signedIn.accessToken).toBeTruthy();
  } finally {
    const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
      limits: Record<string, unknown>;
    };
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { limits: { ...club.limits, selfSignup: false } },
    });
  }
});

test('the owner sets when players are warned that their time runs out; the PCs get the marks (D-109)', async ({
  page,
  request,
}) => {
  const owner = await tokenFor(request, OWNER_PIN);
  const pc = await registerAgent(request, 'warn');
  const marks = async (): Promise<number[]> =>
    (
      (await (await agentCall(request, pc, 'GET', `/agents/${pc.pcId}/config`)).json()) as {
        session: { warningMinutes: number[] };
      }
    ).session.warningMinutes;
  try {
    // Unset: 10, 7 and 5 minutes (the PC adds the last minute itself).
    expect(await marks()).toEqual([10, 7, 5]);

    await signIn(page, OWNER_PIN);
    await page.goto('/#/club');
    const input = page.getByRole('textbox', { name: 'Предупреждать за' });
    await expect(input).toHaveAttribute('placeholder', '10, 7, 5');
    await input.fill('3, 15 ,8');
    await input.blur();
    await expect(input).toHaveValue('15, 8, 3');
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click();
    await expect(page.getByRole('status').filter({ hasText: 'Сохранено' })).toBeVisible();
    expect(await marks()).toEqual([15, 8, 3]);

    await page.reload();
    await expect(page.getByRole('textbox', { name: 'Предупреждать за' })).toHaveValue('15, 8, 3');

    const bad = await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { limits: { minorAge: 18, minorCurfew: '22:00', warningMinutes: [0] } },
    });
    expect(bad.status()).toBe(400);
  } finally {
    const club = (await (await request.get(`${API}/admin/club`, { headers: auth(owner) })).json()) as {
      limits: Record<string, unknown>;
    };
    await request.patch(`${API}/admin/club`, {
      headers: auth(owner),
      data: { limits: { ...club.limits, warningMinutes: null } },
    });
  }
});

test('a cashier without an open shift has to open one, with the float the last shift closed with', async ({
  page,
  request,
}) => {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  // The last closed shift counted 77 000 in the drawer.
  await closeShift(request);
  expect(
    (await request.post(`${API}/admin/shift/open`, { headers, data: { openingCash: 7_700_000 } })).ok(),
  ).toBeTruthy();
  expect(
    (await request.post(`${API}/admin/shift/close`, { headers, data: { closingCash: 7_700_000 } })).ok(),
  ).toBeTruthy();

  // Without a shift the cashier takes no money (the owner's own money needs none, D-101).
  const overview = (await (await request.get(`${API}/admin/overview`, { headers })).json()) as {
    users: { id: string }[];
  };
  const refused = await request.post(`${API}/admin/wallet/topup`, {
    headers: auth(await tokenFor(request, CASHIER_PIN)),
    data: { userId: overview.users[0]!.id, amount: 1_000_000, method: 'cash' },
  });
  expect(refused.status()).toBe(409);
  expect(((await refused.json()) as { error: { details: { reason: string } } }).error.details.reason).toBe(
    'shiftClosed',
  );

  await signIn(page, CASHIER_PIN, { shift: false });
  const gate = page.getByRole('dialog', { name: 'Открыть смену' });
  await expect(gate).toBeVisible();
  // A cashier cannot put it off, only sign out.
  await expect(gate.getByRole('button', { name: 'Позже' })).toHaveCount(0);
  await expect(gate.getByRole('button', { name: 'Выйти' })).toBeVisible();
  await expect(gate.getByLabel('Наличные в кассе на начало')).toHaveValue('77000');
  await gate.getByRole('button', { name: 'Открыть смену' }).click();
  await expect(gate).toHaveCount(0);
  await expect(page.getByRole('button', { name: /Смена · Кассир Азиз/ })).toBeVisible();

  const state = (await (await request.get(`${API}/admin/shift`, { headers })).json()) as {
    shift: { staffName: string; openingCash: number } | null;
  };
  expect(state.shift?.staffName).toBe('Кассир Азиз');
  expect(state.shift?.openingCash).toBe(7_700_000);
});

test('a typed amount topped up by card from the client search lands in the X-report as card', async ({
  page,
  request,
}) => {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  const username = `e2e-card-${Date.now()}`;
  const created = await request.post(`${API}/admin/clients`, {
    headers,
    data: { gender: 'male', birthDate: ADULT_BIRTH_DATE, username, displayName: 'E2E Карта' },
  });
  expect(created.ok()).toBeTruthy();
  // A fresh shift: its X-report holds only this top-up.
  await closeShift(request);
  await signIn(page, CASHIER_PIN);

  // "/" jumps to the client search; the row's "Пополнить" opens the pay box without any PC.
  await expect(page.getByRole('heading', { name: 'Карта зала' })).toBeVisible();
  await page.keyboard.press('/');
  await expect(page.getByRole('combobox', { name: 'Поиск клиента' })).toBeFocused();
  await page.keyboard.type(username);
  await page.getByRole('option').filter({ hasText: username }).getByRole('button', { name: 'Пополнить' }).click();

  const sheet = page.getByRole('dialog', { name: 'Пополнить · E2E Карта' });
  const amount = sheet.getByLabel('Сумма');
  await amount.fill('45000');
  await expect(amount).toHaveValue('45 000');
  // The method button is the confirmation.
  await sheet.getByRole('radio', { name: 'Карта' }).click();
  await sheet.getByRole('button', { name: /^Пополнить · Карта/ }).click();
  await expect(sheet.getByRole('status')).toContainText(/Баланс пополнен · 45\s000 сум · Карта/);

  const x = (await (await request.get(`${API}/admin/shift`, { headers })).json()) as {
    x: { topUpCash: number; topUpOther: number; topUpByMethod: Record<string, number> };
  };
  expect(x.x.topUpByMethod['card']).toBe(4_500_000);
  expect(x.x.topUpByMethod['cash']).toBe(0);
  expect(x.x.topUpCash).toBe(0);
  expect(x.x.topUpOther).toBe(4_500_000);
  // The top-bar chip counts it as cashless (its name starts with «Смена ·»: the feed's «Принято за смену» headline says
  // «безнал …» too, and at 1920 px it is on the map next to the chip).
  await expect(page.getByRole('button', { name: /^Смена · .*безнал 45\s000/ })).toBeVisible();
});

test('a client is seated from the map: the pay box takes what the balance lacks, and ending asks first', async ({
  page,
  request,
}) => {
  const headers = auth(await tokenFor(request, OWNER_PIN));
  const username = `e2e-seat-${Date.now()}`;
  expect(
    (
      await request.post(`${API}/admin/clients`, {
        headers,
        data: { gender: 'male', birthDate: ADULT_BIRTH_DATE, username, displayName: 'E2E Посадка' },
      })
    ).ok(),
  ).toBeTruthy();
  const overview = (await (await request.get(`${API}/admin/overview`, { headers })).json()) as {
    seats: { pc: { id: string; number: number; status: string }; session: unknown }[];
  };
  const free = overview.seats.find((s) => s.pc.status === 'free' && !s.session)!;
  await signIn(page, CASHIER_PIN);

  // A PC by its number: digits, then Enter.
  await expect(page.locator(`#seat-${free.pc.id}`)).toBeVisible();
  await page.keyboard.type(String(free.pc.number));
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();

  await page.getByRole('combobox', { name: 'Кто' }).fill(username);
  await page.getByRole('option').filter({ hasText: username }).click();
  // A new client has nothing on the balance: the pay box holds the price and its button seats the client.
  await page.getByRole('button', { name: /^Посадить · Наличные/ }).click();
  await expect(page.getByText(/Сеанс открыт/)).toBeVisible();

  await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const confirm = page.getByRole('dialog', { name: /Завершить сеанс/ });
  await expect(confirm.getByText('Неиспользованное время вернётся на баланс')).toBeVisible();
  await confirm.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  await expect(confirm).toHaveCount(0);
  // What the server returned stays in the panel after the PC frees up.
  await expect(page.getByText(/Сеанс завершён/)).toBeVisible();
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
});

// ---------------------------------------------------------------------------------------------------------------------
// Cash desk, part 2: walk-in guests, postpaid, packages, settling, drawer moves, the operations feed, printing
// ---------------------------------------------------------------------------------------------------------------------

test('a walk-in guest is seated from the map with one exact payment and the «Гость» button on that PC signs in to it', async ({
  page,
  request,
}) => {
  const pc = await registerAgent(request, 'guest');
  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  // What the tile says (player, «ждёт входа», game): the full tiles of the zone view.
  await zonesView(page);
  const tile = page.locator(`#seat-${pc.pcId}`);
  await tile.click();
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
  await page.getByRole('group', { name: 'Кто садится' }).getByRole('button', { name: 'Гость' }).click();
  await page.getByRole('button', { name: '1 ч', exact: true }).click();
  // A guest pays exactly the price: the box holds it read-only and the method button seats the guest.
  await expect(page.getByLabel('Сумма')).toHaveAttribute('readonly', '');
  await page.getByRole('button', { name: /^Посадить гостя · Наличные/ }).click();
  await expect(page.getByText(/Сеанс открыт/)).toBeVisible();
  // Nobody has pressed «Гость» on the PC yet, and the clock already runs.
  await expect(tile).toContainText('ждёт входа');

  const seat = await seatOf(request, pc.pcId);
  expect(seat.user?.role).toBe('guest');
  const login = await agentCall(request, pc, 'POST', '/auth/guest', { pcId: pc.pcId, hwid: pc.hwid });
  expect(login.status(), await login.text()).toBe(200);
  const guest = (await login.json()) as {
    accessToken: string;
    user: { id: string; role: string };
    session: { id: string } | null;
  };
  expect(guest.session?.id).toBe(seat.session?.id);
  expect(guest.user.id).toBe(seat.user?.id);
  expect(guest.user.role).toBe('guest');
  await expect(tile).not.toContainText('ждёт входа');

  // The slip of the seat names the guest and the method, and says it is not a fiscal receipt.
  await page.getByRole('button', { name: 'Чек', exact: true }).click();
  await expect.poll(() => printed(page)).toContain('Не является фискальным чеком');
  const slip = await printed(page);
  expect(slip).toContain('Гость');
  expect(slip).toContain('Наличные');

  // Ended at the desk at once: the unused time goes back in cash, from the settle sheet over the map.
  const payoutsBefore = (await shiftState(request)).x?.payouts ?? 0;
  await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const confirm = page.getByRole('dialog', { name: /Завершить сеанс/ });
  await expect(confirm.getByText('Остаток времени выдаётся наличными только при завершении на кассе')).toBeVisible();
  await confirm.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const settle = page.getByRole('dialog', { name: /^Выдать наличными/ });
  await settle.getByRole('button', { name: /^Выдать .+ наличными$/ }).click();
  await expect(settle.getByRole('status')).toContainText('Выдано');
  await settle.getByRole('button', { name: 'Готово' }).click();
  await expect(settle).toHaveCount(0);
  expect((await shiftState(request)).x?.payouts ?? 0).toBeGreaterThan(payoutsBefore);

  // The desk end signed the guest out of the PC.
  const after = await agentCall(request, pc, 'GET', `/wallet/${guest.user.id}/balance`, undefined, guest.accessToken);
  expect(after.status()).toBe(401);
});

test('a minor is marked «до 18» and the desk cannot seat them in the night curfew (D-107, D-108)', async ({
  page,
  request,
}) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const now = new Date();
  const fourteen = new Date(now.getFullYear() - 14, now.getMonth(), now.getDate() - 2);
  const p = (n: number): string => String(n).padStart(2, '0');
  const minor = await newClient(
    request,
    'minor',
    `${fourteen.getFullYear()}-${p(fourteen.getMonth() + 1)}-${p(fourteen.getDate())}`,
  );
  const before = (
    (await (await request.get(`${API}/admin/club`, { headers: owner })).json()) as {
      limits: Record<string, unknown>;
    }
  ).limits;
  // The forbidden hours around the clock (whatever the time zone of the server), so the refusal is certain now.
  const limits = { ...before, minorCurfewEnabled: true, minorCurfew: '00:00', minorCurfewEnd: '23:59' };
  expect((await request.patch(`${API}/admin/club`, { headers: owner, data: { limits } })).ok()).toBeTruthy();
  try {
    await signIn(page, CASHIER_PIN);
    await page.goto('/#/clients');
    await page.getByPlaceholder('Имя, логин или телефон').fill(minor.username);
    await page.getByRole('row').filter({ hasText: minor.username }).click();
    await expect(page.locator('[data-minor-badge]').first()).toHaveText('до 18');
    await expect(page.locator('[data-age]')).toHaveText('возраст 14');

    const overview = (await (await request.get(`${API}/admin/overview`, { headers: owner })).json()) as {
      seats: { pc: { id: string; number: number; status: string }; session: unknown }[];
    };
    const free = overview.seats.find((s) => s.pc.status === 'free' && !s.session)!;
    await page.goto('/#/map');
    await expect(page.locator(`#seat-${free.pc.id}`)).toBeVisible();
    await page.keyboard.type(String(free.pc.number));
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
    await page.getByRole('combobox', { name: 'Кто' }).fill(minor.username);
    await page.getByRole('option').filter({ hasText: minor.username }).click();
    await page.getByRole('button', { name: /^Посадить · Наличные/ }).click();
    await expect(page.getByText('Несовершеннолетним нельзя играть с 00:00 до 23:59')).toBeVisible();
  } finally {
    await request.patch(`${API}/admin/club`, { headers: owner, data: { limits: before } });
  }
});

test("a password login on a PC holding someone else's desk session is refused", async ({ request }) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'occupied');
  const tariffId = await standardTariff(request);
  const seated = await newClient(request, 'occ-a');
  const other = await newClient(request, 'occ-b');
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const quote = (await (
    await request.post(`${API}/admin/quote`, {
      headers: cashier,
      data: { tariffId, pcId: pc.pcId, minutes: 60, userId: seated.id },
    })
  ).json()) as { total: { amount: number } };
  const open = await moneyPost(request, '/admin/sessions', {
    pcId: pc.pcId,
    userId: seated.id,
    tariffId,
    minutes: 60,
    payment: { amount: quote.total.amount, method: 'cash' },
  });
  expect(open.status(), await open.text()).toBe(201);
  const sessionId = ((await open.json()) as { session: { id: string } }).session.id;

  const login = (who: { username: string; password: string }): Promise<APIResponse> =>
    agentCall(request, pc, 'POST', '/auth/login', {
      kind: 'password',
      pcId: pc.pcId,
      hwid: pc.hwid,
      username: who.username,
      password: who.password,
    });
  const refused = await login(other);
  expect(refused.status()).toBe(403);
  expect(((await refused.json()) as { error: { details: { reason: string } } }).error.details.reason).toBe(
    'pcOccupied',
  );
  // The seated player still signs in to their own session.
  const own = await login(seated);
  expect(own.status(), await own.text()).toBe(200);
  expect(((await own.json()) as { session: { id: string } | null }).session?.id).toBe(sessionId);

  expect((await moneyPost(request, '/admin/sessions/end', { pcId: pc.pcId })).ok()).toBeTruthy();
});

test('a player whose session is open on another PC ends it there and signs in here; quote and PIN check for the kiosk', async ({
  request,
}) => {
  await ensureShift(request);
  const there = await registerAgent(request, 'ee-there');
  const here = await registerAgent(request, 'ee-here');
  const tariffId = await standardTariff(request);
  const client = await newClient(request, 'ee');
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const priceOf = async (pcId: string): Promise<number> =>
    (
      (await (
        await request.post(`${API}/admin/quote`, {
          headers: cashier,
          data: { tariffId, pcId, minutes: 60, userId: client.id },
        })
      ).json()) as { total: { amount: number } }
    ).total.amount;
  // The desk seats the client on the other PC; nobody has signed in there.
  const open = await moneyPost(request, '/admin/sessions', {
    pcId: there.pcId,
    userId: client.id,
    tariffId,
    minutes: 60,
    payment: { amount: await priceOf(there.pcId), method: 'cash' },
  });
  expect(open.status(), await open.text()).toBe(201);

  const login = (endElsewhere?: boolean): Promise<APIResponse> =>
    agentCall(request, here, 'POST', '/auth/login', {
      kind: 'password',
      pcId: here.pcId,
      hwid: here.hwid,
      username: client.username,
      password: client.password,
      ...(endElsewhere ? { endElsewhere: true } : {}),
    });
  const refused = await login();
  expect(refused.status()).toBe(409);
  const details = ((await refused.json()) as { error: { details: { reason: string; pcId: string; pcName: string } } })
    .error.details;
  expect(details.reason).toBe('activeSessionElsewhere');
  expect(details.pcId).toBe(there.pcId);
  expect(details.pcName).toBeTruthy();

  // «End the session on that PC and sign in here».
  const signedIn = await login(true);
  expect(signedIn.status(), await signedIn.text()).toBe(200);
  const { accessToken } = (await signedIn.json()) as { accessToken: string };
  expect((await seatOf(request, there.pcId)).session ?? null).toBeNull();

  // The kiosk's price is the desk's price for this player here.
  const quote = await agentCall(
    request,
    here,
    'POST',
    '/sessions/quote',
    { pcId: here.pcId, userId: client.id, tariffId, minutes: 60 },
    accessToken,
  );
  expect(quote.status(), await quote.text()).toBe(200);
  const q = (await quote.json()) as { total: { amount: number }; minutes: number; package: boolean };
  expect(q.total.amount).toBe(await priceOf(here.pcId));
  expect(q.minutes).toBe(60);
  expect(q.package).toBe(false);

  // The unlock PIN is checked against the server's.
  const verify = (pin: string): Promise<APIResponse> =>
    agentCall(request, here, 'POST', `/users/${client.id}/pin/verify`, { pin }, accessToken);
  expect((await verify('4321')).status()).toBe(404);
  const setPin = await agentCall(request, here, 'PATCH', `/users/${client.id}`, { pin: '4321' }, accessToken);
  expect(setPin.ok(), await setPin.text()).toBeTruthy();
  expect((await verify('4321')).status()).toBe(204);
  const wrong = await verify('1111');
  expect(wrong.status()).toBe(401);
  expect(((await wrong.json()) as { error: { details: { reason: string } } }).error.details.reason).toBe('badSecret');
});

test("a postpaid guest's bill is taken at the end with the exact pay box, and an unpaid one waits in the debts panel", async ({
  page,
  request,
}) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const club = (await (await request.get(`${API}/admin/club`, { headers: owner })).json()) as {
    limits: Record<string, unknown>;
  };
  const setLimits = async (extra: Record<string, unknown>): Promise<void> => {
    const res = await request.patch(`${API}/admin/club`, {
      headers: owner,
      data: { limits: { ...club.limits, ...extra } },
    });
    expect(res.ok(), await res.text()).toBeTruthy();
  };
  const first = await registerAgent(request, 'pp1');
  const second = await registerAgent(request, 'pp2');
  try {
    // Off in the settings: a guest cannot be seated postpaid.
    await setLimits({ guestPostpaid: false });
    await signIn(page, CASHIER_PIN);
    const guestMode = page.getByRole('group', { name: 'Кто садится' }).getByRole('button', { name: 'Гость' });
    const postpaid = page.getByRole('group', { name: 'Оплата' }).getByRole('button', { name: 'Постоплата' });
    await page.locator(`#seat-${first.pcId}`).click();
    await guestMode.click();
    await expect(postpaid).toBeDisabled();
    await expect(page.getByText('Постоплата для гостей выключена в настройках клуба')).toBeVisible();

    await setLimits({ guestPostpaid: true });
    await page.reload();
    const seatGuest = async (pc: AgentPc, name: string): Promise<void> => {
      await page.locator(`#seat-${pc.pcId}`).click();
      await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
      await guestMode.click();
      await page.getByLabel('Имя').fill(name);
      await postpaid.click();
      await page.getByRole('button', { name: 'Посадить · постоплата' }).click();
      await expect(page.getByText('Сеанс открыт · постоплата')).toBeVisible();
      // The bill runs from the first minute.
      await expect.poll(async () => (await seatOf(request, pc.pcId)).session?.cost.amount ?? 0).toBeGreaterThan(0);
    };
    const endSeat = async (): Promise<void> => {
      await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
      const confirm = page.getByRole('dialog', { name: /Завершить сеанс/ });
      await expect(confirm.getByText(/К оплате ≈/)).toBeVisible();
      await confirm.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
      await expect(confirm).toHaveCount(0);
    };
    const debtOf = async (name: string): Promise<number> =>
      (await overview(request)).guestDebts?.find((d) => d.displayName === name)?.debt.amount ?? 0;

    // At the end the settle sheet takes exactly the bill, to the tiyin.
    const name1 = `E2E Постоплата ${Date.now()}`;
    await seatGuest(first, name1);
    await endSeat();
    const settle = page.getByRole('dialog', { name: `Долг · ${name1}` });
    await expect(settle.getByLabel('Сумма')).toHaveAttribute('readonly', '');
    const debt = await debtOf(name1);
    expect(debt).toBeGreaterThan(0);
    const cashBefore = (await shiftState(request)).x?.topUpByMethod['cash'] ?? 0;
    await settle.getByRole('button', { name: /^Принять · Наличные/ }).click();
    await expect(settle.getByRole('status')).toContainText('Долг оплачен');
    await settle.getByRole('button', { name: 'Готово' }).click();
    expect(((await shiftState(request)).x?.topUpByMethod['cash'] ?? 0) - cashBefore).toBe(debt);
    expect(await debtOf(name1)).toBe(0);

    // A bill not taken at the end waits under the map and is taken from there.
    const name2 = `E2E Постоплата ${Date.now()}`;
    await seatGuest(second, name2);
    await endSeat();
    await page
      .getByRole('dialog', { name: `Долг · ${name2}` })
      .getByRole('button', { name: 'Закрыть' })
      .click();
    const row = page
      .getByRole('region', { name: 'Расчёт с гостями и долги' })
      .getByRole('listitem')
      .filter({ hasText: name2 });
    await row.getByRole('button', { name: /^Принять/ }).click();
    const later = page.getByRole('dialog', { name: `Долг · ${name2}` });
    await later.getByRole('button', { name: /^Принять · Наличные/ }).click();
    await expect(later.getByRole('status')).toContainText('Долг оплачен');
    await later.getByRole('button', { name: 'Готово' }).click();
    await expect(row).toHaveCount(0);
  } finally {
    await setLimits({});
  }
});

test('a member plays postpaid from the balance and is signed out by the desk end', async ({ page, request }) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'member-pp');
  const member = await newClient(request, 'pp-member');
  const topUp = await moneyPost(request, '/admin/wallet/topup', {
    userId: member.id,
    amount: 5_000_000,
    method: 'card',
  });
  expect(topUp.ok(), await topUp.text()).toBeTruthy();
  const balanceBefore = ((await topUp.json()) as { balance: { amount: number } }).balance.amount;
  // The player has signed in on that PC before the desk seats them.
  const login = await agentCall(request, pc, 'POST', '/auth/login', {
    kind: 'password',
    pcId: pc.pcId,
    hwid: pc.hwid,
    username: member.username,
    password: member.password,
  });
  expect(login.status(), await login.text()).toBe(200);
  const { accessToken } = (await login.json()) as { accessToken: string };

  await signIn(page, CASHIER_PIN);
  const tile = page.locator(`#seat-${pc.pcId}`);
  await tile.click();
  await page.getByRole('combobox', { name: 'Кто' }).fill(member.username);
  await page.getByRole('option').filter({ hasText: member.username }).click();
  await page.getByRole('group', { name: 'Оплата' }).getByRole('button', { name: 'Постоплата' }).click();
  await page.getByRole('button', { name: 'Посадить · постоплата' }).click();
  await expect(page.getByText('Сеанс открыт · постоплата')).toBeVisible();
  await expect(tile).toContainText('∞');
  await expect.poll(async () => (await seatOf(request, pc.pcId)).session?.cost.amount ?? 0).toBeGreaterThan(0);

  await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const confirm = page.getByRole('dialog', { name: /Завершить сеанс/ });
  await expect(confirm.getByText(/спишется с баланса/)).toBeVisible();
  await confirm.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  await expect(page.getByText(/Сеанс завершён · списано/)).toBeVisible();
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const found = (await (await request.get(`${API}/admin/clients?q=${member.username}`, { headers: owner })).json()) as {
    items: { balance: { amount: number }; bonus: { amount: number } }[];
  };
  // Play time takes the top-up's bonus first (D-106), then the balance: together they went down.
  const bonusBefore = ((await topUp.json()) as { bonus: { amount: number } }).bonus.amount;
  expect((found.items[0]?.balance.amount ?? 0) + (found.items[0]?.bonus.amount ?? 0)).toBeLessThan(
    balanceBefore + bonusBefore,
  );
  // The desk end signed the player out of that PC.
  const after = await agentCall(request, pc, 'GET', `/wallet/${member.id}/balance`, undefined, accessToken);
  expect(after.status()).toBe(401);

  // Desk postpaid needs no money on the balance: without a member debt cap (null or 0) it is open to every client.
  const club = (await (await request.get(`${API}/admin/club`, { headers: owner })).json()) as {
    limits: Record<string, unknown>;
  };
  const setLimits = async (extra: Record<string, unknown>): Promise<void> => {
    const res = await request.patch(`${API}/admin/club`, {
      headers: owner,
      data: { limits: { ...club.limits, ...extra } },
    });
    expect(res.ok(), await res.text()).toBeTruthy();
  };
  const broke = await newClient(request, 'pp-broke');
  const pick = async (): Promise<void> => {
    await page.reload();
    await tile.click();
    await page.getByRole('combobox', { name: 'Кто' }).fill(broke.username);
    await page.getByRole('option').filter({ hasText: broke.username }).click();
  };
  const postpaid = page.getByRole('group', { name: 'Оплата' }).getByRole('button', { name: 'Постоплата' });
  try {
    await setLimits({ memberDebtLimit: null });
    await pick();
    await expect(postpaid).toBeEnabled();
    // A cap (desk sessions only) below what the first minute costs closes it for a client with nothing on the balance.
    await setLimits({ memberDebtLimit: 100 });
    await pick();
    await expect(postpaid).toBeDisabled();
    await expect(page.getByText('Баланс и разрешённый долг не покрывают первую минуту')).toBeVisible();
  } finally {
    await setLimits({});
  }
});

test('package tariffs are cards priced by the quote and seat for the package minutes', async ({ page, request }) => {
  await ensureShift(request);
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const name = `E2E пакет ${Date.now()}`;
  const created = await request.post(`${API}/admin/tariffs`, {
    headers: owner,
    data: {
      name,
      pricePerHour: 0,
      zones: [],
      timeWindows: [],
      isPackage: true,
      packageMinutes: 180,
      packagePrice: 2_500_000,
    },
  });
  expect(created.ok(), await created.text()).toBeTruthy();
  const pkg = ((await created.json()) as { tariff: { id: string } }).tariff;
  const pc = await registerAgent(request, 'pkg');
  const client = await newClient(request, 'pkg');
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const quoteOf = async (
    tariffId: string,
  ): Promise<{ total: { amount: number }; rule?: string | null; minutes?: number }> =>
    (
      await request.post(`${API}/admin/quote`, {
        headers: cashier,
        data: { tariffId, pcId: pc.pcId, minutes: 60, userId: client.id },
      })
    ).json();
  // Always compared with the server's own quote: an earlier test left a day rate and an all-day happy hour.
  const quote = await quoteOf(pkg.id);
  expect(quote.minutes).toBe(180);
  const night = (await overview(request)).tariffs.find((t) => t.name === 'Night Pack (5h)');
  expect(night).toBeTruthy();
  const nightQuote = await quoteOf(night!.id);

  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${pc.pcId}`).click();
  await page.getByRole('combobox', { name: 'Кто' }).fill(client.username);
  await page.getByRole('option').filter({ hasText: client.username }).click();
  const card = page.getByRole('button', { name: new RegExp(name) });
  await expect(card).toContainText('3 ч');
  await expect(card).toContainText(sumPattern(quote.total.amount));
  // Outside its hours (or zone) a package card is off, exactly when the quote names the rule.
  const nightCard = page.getByRole('button', { name: /Night Pack/ });
  if (nightQuote.rule) await expect(nightCard).toBeDisabled();
  else await expect(nightCard).toBeEnabled();

  await card.click();
  await page.getByRole('button', { name: /^Посадить · Наличные/ }).click();
  await expect(page.getByText(/Сеанс открыт/)).toBeVisible();
  expect((await seatOf(request, pc.pcId)).session?.secondsLeft ?? 0).toBeGreaterThan(10_700);

  await page.getByRole('button', { name: 'Продлить', exact: true }).click();
  const extend = page.getByRole('dialog', { name: /^Продлить/ });
  await expect(extend.getByRole('button', { name: /Ещё пакет/ })).toBeVisible();
  await extend.getByRole('button', { name: 'Закрыть' }).click();

  await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const confirm = page.getByRole('dialog', { name: /Завершить сеанс/ });
  await expect(confirm.getByText('Время пакета не возвращается')).toBeVisible();
  await confirm.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  await expect(confirm).toHaveCount(0);
});

test('cash in and out move the expected cash, need a reason, and land in the Z report', async ({ page, request }) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  // A fresh shift with nothing in the drawer.
  await closeShift(request);
  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  const chip = page.getByRole('button', { name: /^Смена · .* · в кассе/ });
  await expect(chip).toHaveAccessibleName(/в кассе 0 ·/);
  const menu = page.getByRole('button', { name: 'Внесение и изъятие' });

  await menu.click();
  await page.getByRole('menuitem', { name: 'Внесение' }).click();
  const cashIn = page.getByRole('dialog', { name: 'Внесение' });
  await cashIn.getByLabel('Сумма').fill('50000');
  await cashIn.getByRole('button', { name: 'Размен' }).click();
  await cashIn.getByRole('button', { name: 'Внести' }).click();
  await expect(cashIn.getByRole('status')).toContainText('Внесено');
  await cashIn.getByRole('button', { name: 'Готово' }).click();
  await expect(chip).toHaveAccessibleName(/в кассе 50\s000/);

  await menu.click();
  await page.getByRole('menuitem', { name: 'Изъятие' }).click();
  const cashOut = page.getByRole('dialog', { name: 'Изъятие' });
  await cashOut.getByLabel('Сумма').fill('60000');
  await cashOut.getByRole('button', { name: 'Инкассация' }).click();
  await cashOut.getByRole('button', { name: 'Изъять' }).click();
  // No more than the drawer holds.
  await expect(cashOut.getByText(/В кассе только 50\s000/)).toBeVisible();
  await cashOut.getByLabel('Сумма').fill('30000');
  await cashOut.getByRole('button', { name: 'Изъять' }).click();
  await expect(cashOut.getByRole('status')).toContainText('Изъято');
  await cashOut.getByRole('button', { name: 'Готово' }).click();
  await expect(chip).toHaveAccessibleName(/в кассе 20\s000/);

  // The route: «Другое» needs a note, and every move needs its Idempotency-Key.
  expect(
    (await moneyPost(request, '/admin/shift/cash', { kind: 'in', amount: 100_000, reasonCode: 'other' })).status(),
  ).toBe(400);
  const keyless = await request.post(`${API}/admin/shift/cash`, {
    headers: auth(await tokenFor(request, CASHIER_PIN)),
    data: { kind: 'in', amount: 100_000, reasonCode: 'change' },
  });
  expect(keyless.status()).toBe(400);

  // Closed with exactly what the drawer should hold: the Z has the moves and no difference.
  const state = await shiftState(request);
  expect(state.expectedCash).toBe((state.shift?.openingCash ?? 0) + 2_000_000);
  await nav(page).getByRole('button', { name: 'Смена', exact: true }).click();
  await page.getByLabel('Посчитано в кассе').fill(String((state.expectedCash ?? 0) / 100));
  await page.getByRole('button', { name: 'Закрыть смену' }).click();
  await expect(page.getByText('Смена закрыта')).toBeVisible();
  const z = page.locator('section').filter({ has: page.getByRole('heading', { name: /^Z-отчёт/ }) });
  await expect(z.getByRole('group', { name: 'Внесения' })).toContainText(/50\s000/);
  await expect(z.getByRole('group', { name: 'Изъятия' })).toContainText(/30\s000/);
  await expect(z.getByRole('group', { name: 'Расхождение' }).locator('.num-dot')).toHaveText('0');
  await z.getByRole('button', { name: 'Печать Z' }).click();
  await expect.poll(() => printed(page)).toContain('Z-отчёт');
  expect(await printed(page)).toContain('Инкассация');

  // A move sent again under its key is the same move.
  await ensureShift(request);
  const key = randomUUID();
  const move = { kind: 'in', amount: 100_000, reasonCode: 'change' };
  const once = await moneyPost(request, '/admin/shift/cash', move, { key });
  expect(once.ok(), await once.text()).toBeTruthy();
  const twice = await moneyPost(request, '/admin/shift/cash', move, { key });
  expect(twice.ok()).toBeTruthy();
  expect(twice.headers()['idempotent-replayed']).toBe('true');
  expect((await shiftState(request)).x?.cashIn).toBe(100_000);

  // The owner can keep cash-outs to himself.
  const club = (await (await request.get(`${API}/admin/club`, { headers: owner })).json()) as {
    limits: Record<string, unknown>;
  };
  const patched = await request.patch(`${API}/admin/club`, {
    headers: owner,
    data: { limits: { ...club.limits, cashOutOwnerOnly: true } },
  });
  expect(patched.ok(), await patched.text()).toBeTruthy();
  try {
    await page.reload();
    await menu.click();
    await page.getByRole('menuitem', { name: 'Изъятие' }).click();
    const refused = page.getByRole('dialog', { name: 'Изъятие' });
    await refused.getByLabel('Сумма').fill('500');
    await refused.getByRole('button', { name: 'Инкассация' }).click();
    await refused.getByRole('button', { name: 'Изъять' }).click();
    await expect(refused.getByText(/Только владелец/)).toBeVisible();
  } finally {
    await request.patch(`${API}/admin/club`, { headers: owner, data: { limits: club.limits } });
  }
});

test("the operations feed shows each desk operation once with who, what and how it was paid, and today's total", async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'feed');
  const tariffId = await standardTariff(request);
  const seated = await newClient(request, 'feed-seat');
  const topped = await newClient(request, 'feed-card');
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const quote = (await (
    await request.post(`${API}/admin/quote`, {
      headers: cashier,
      data: { tariffId, pcId: pc.pcId, minutes: 60, userId: seated.id },
    })
  ).json()) as { total: { amount: number } };
  // A seat paid in cash, a card top-up of another client, cash put into the drawer.
  const open = await moneyPost(request, '/admin/sessions', {
    pcId: pc.pcId,
    userId: seated.id,
    tariffId,
    minutes: 60,
    payment: { amount: quote.total.amount, method: 'cash' },
  });
  expect(open.status(), await open.text()).toBe(201);
  const card = await moneyPost(request, '/admin/wallet/topup', {
    userId: topped.id,
    amount: 4_500_000,
    method: 'card',
  });
  expect(card.ok(), await card.text()).toBeTruthy();
  const note = `E2E лента ${Date.now()}`;
  const moved = await moneyPost(request, '/admin/shift/cash', {
    kind: 'in',
    amount: 2_000_000,
    reasonCode: 'change',
    note,
  });
  expect(moved.ok(), await moved.text()).toBeTruthy();
  // A bar sale for cash and its void (cash desk part 3): one row each.
  const drink = await newProduct(request, 'feed');
  const sold = await barSale(request, [{ product: drink, qty: 1 }]);
  expect(sold.status(), await sold.text()).toBe(201);
  const saleId = ((await sold.json()) as { sale: { id: string } }).sale.id;
  const voided = await moneyPost(request, `/admin/shop/sales/${saleId}/void`, { reasonCode: 'mistake' });
  expect(voided.ok(), await voided.text()).toBeTruthy();

  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  // 1920 px: the feed is a column of its own; today's money is the «Принято за смену» tile of the KPI strip above it.
  const feed = page.locator('[data-feed="column"]');
  await expect(feed).toBeVisible();
  const seatRow = feed.getByRole('listitem').filter({ hasText: seated.displayName });
  await expect(seatRow).toHaveCount(1);
  await expect(seatRow).toContainText('Посадка');
  await expect(seatRow).toContainText('Наличные');
  await expect(seatRow).not.toContainText('Пополнение');
  const cardRow = feed.getByRole('listitem').filter({ hasText: topped.displayName });
  await expect(cardRow).toContainText('Пополнение');
  await expect(cardRow).toContainText('Карта');
  await expect(feed.getByRole('listitem').filter({ hasText: note })).toContainText('Размен');
  const barRows = feed.getByRole('listitem').filter({ hasText: drink.title });
  await expect(barRows.filter({ hasText: 'Продажа бара' })).toHaveCount(1);
  await expect(barRows.filter({ hasText: 'Продажа бара' })).toContainText('аннулирован');
  await expect(barRows.filter({ hasText: 'Аннулирование' })).toHaveCount(1);
  // The feed's drawer column adds up to the cash the drawer should hold (DESIGN:1732).
  const rows = await shiftOperations(request);
  expect(rows.filter((r) => r.saleId === saleId)).toHaveLength(2);
  expect(rows.reduce((sum, r) => sum + r.drawer, 0)).toBe((await shiftState(request)).expectedCash);

  // Today's money (the KPI tile, which opens the split by method) covers at least these two payments.
  const headline = (await page.getByRole('button', { name: /^Принято за смену/ }).textContent()) ?? '';
  const taken = Number(/Принято за смену ([\d\s]+)/.exec(headline)?.[1]?.replace(/\s/g, '') ?? '0');
  expect(taken * 100).toBeGreaterThanOrEqual(quote.total.amount + 4_500_000);

  // A reprint is a «Копия».
  await seatRow.getByRole('button', { name: 'Печать копии' }).click();
  await expect.poll(() => printed(page)).toContain('Копия');

  // Below 1800 px the feed fills the right panel while no seat is picked.
  await page.setViewportSize({ width: 1600, height: 900 });
  await expect(page.locator('[data-feed="column"]')).toHaveCount(0);
  await expect(page.locator('[data-feed="panel"]')).toBeVisible();

  expect((await moneyPost(request, '/admin/sessions/end', { pcId: pc.pcId })).ok()).toBeTruthy();
});

// ---------------------------------------------------------------------------------------------------------------------
// Cash desk part 3: the bar, desk products, moving a session, the players' calls, commands to several PCs
// ---------------------------------------------------------------------------------------------------------------------

/** A seeded product by the start of its title, with at least `qty` on the shelf (the owner receives more if needed). */
async function shelf(request: APIRequestContext, title: string, qty: number): Promise<ProductRow> {
  const found = (await products(request)).find((p) => p.title.startsWith(title));
  expect(found, title).toBeTruthy();
  if (found!.stockQty != null && found!.stockQty < qty) {
    const owner = auth(await tokenFor(request, OWNER_PIN));
    const res = await request.post(`${API}/admin/products/${found!.id}/receive`, { headers: owner, data: { qty: 20 } });
    expect(res.ok(), await res.text()).toBeTruthy();
  }
  return (await productOf(request, found!.id))!;
}

const cartOf = (page: Page) => page.getByRole('complementary', { name: 'Корзина' });
const goods = (page: Page) => page.getByRole('list', { name: 'Товары' });

test('the bar sells to a walk-in for cash: stock goes down, X, expected cash and «Принято за смену» go up, the receipt lists the goods', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const cola = await shelf(request, 'Coca-Cola', 3);
  const lays = await shelf(request, "Lay's", 3);
  const total = cola.price.amount * 2 + lays.price.amount;
  const before = await shiftState(request);
  const takenBefore = (await today(request)).taken;

  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  await nav(page).getByRole('button', { name: 'Бар', exact: true }).click();
  const cart = cartOf(page);
  await goods(page)
    .getByRole('button', { name: /^Coca-Cola/ })
    .click();
  await goods(page)
    .getByRole('button', { name: /^Coca-Cola/ })
    .click();
  // Typing in the search after the first item takes no payment.
  await page.getByPlaceholder('Поиск товара').fill("Lay's");
  await goods(page)
    .getByRole('button', { name: /^Lay's/ })
    .click();
  await expect(cart).toContainText(sumPattern(total));
  await expect(cart.getByRole('status')).toHaveCount(0);
  await cart.getByRole('button', { name: /^Продать · Наличные/ }).click();
  await expect(cart.getByRole('status')).toContainText('Продано');
  // The next walk-in starts at once: the buyer is «Гость» again.
  await expect(cart.getByRole('group', { name: 'Покупатель' }).getByRole('button', { name: 'Гость' })).toHaveAttribute(
    'aria-pressed',
    'true',
  );

  // The slip prints from «Чек» (printing right after a sale is a console setting, off by default); it lists the goods
  // and says it is not fiscal.
  await cart.getByRole('status').getByRole('button', { name: 'Чек', exact: true }).click();
  await expect.poll(() => printed(page)).toContain('Не является фискальным чеком');
  const slip = await printed(page);
  expect(slip).toContain(`${cola.title} ×2`);
  expect(slip).toContain(lays.title);

  expect((await productOf(request, cola.id))?.stockQty).toBe((cola.stockQty ?? 0) - 2);
  expect((await productOf(request, lays.id))?.stockQty).toBe((lays.stockQty ?? 0) - 1);
  const after = await shiftState(request);
  expect((after.x?.shopByMethod?.cash ?? 0) - (before.x?.shopByMethod?.cash ?? 0)).toBe(total);
  expect((after.expectedCash ?? 0) - (before.expectedCash ?? 0)).toBe(total);
  expect((await today(request)).taken - takenBefore).toBe(total);

  // One «Продажа бара» row, and its cash is in the drawer.
  expect((await shiftOperations(request, 'shopSale'))[0]?.drawer).toBe(total);
  await nav(page).getByRole('button', { name: 'Карта', exact: true }).click();
  const row = page.locator('[data-feed="column"]').getByRole('listitem').filter({ hasText: 'Продажа бара' }).first();
  await expect(row).toContainText(`${cola.title} ×2`);
});

test("the bar charges a seated client's balance from the seat panel; a short balance pays the cart by card under the client's name", async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'bar-seat');
  const member = await newClient(request, 'bar-member');
  const topUp = await moneyPost(request, '/admin/wallet/topup', {
    userId: member.id,
    amount: 3_000_000,
    method: 'cash',
  });
  expect(topUp.ok(), await topUp.text()).toBeTruthy();
  await seatMember(request, pc, member.id);
  const water = await shelf(request, 'Still water', 2);
  const shirt = await shelf(request, 'Club T-shirt', 2);
  const balance = async (): Promise<number> => (await seatOf(request, pc.pcId)).user?.balance.amount ?? 0;
  const balanceBefore = await balance();
  expect(balanceBefore).toBeGreaterThanOrEqual(water.price.amount);
  expect(balanceBefore - water.price.amount).toBeLessThan(shirt.price.amount);

  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${pc.pcId}`).click();
  await page.locator('main').getByRole('button', { name: 'Бар', exact: true }).click();
  const cart = cartOf(page);
  // The seat's player is the buyer.
  await expect(cart).toContainText(member.displayName);
  await goods(page)
    .getByRole('button', { name: /^Still water/ })
    .click();
  await cart.getByRole('button', { name: /^Списать с баланса/ }).click();
  await expect(cart.getByRole('status')).toContainText('с баланса');
  expect(await balance()).toBe(balanceBefore - water.price.amount);

  // The same client with a cart the balance does not cover: paid by card, under their name, the balance untouched.
  const x0 = await shiftState(request);
  await cart.getByRole('group', { name: 'Покупатель' }).getByRole('button', { name: 'Клиент' }).click();
  await cart.getByRole('combobox', { name: 'Клиент' }).fill(member.username);
  await page.getByRole('option').filter({ hasText: member.username }).click();
  await expect(cart).toContainText(member.displayName);
  await goods(page)
    .getByRole('button', { name: /^Club T-shirt/ })
    .click();
  await expect(cart).toContainText('Не хватает');
  await cart.getByRole('radio', { name: 'Карта' }).click();
  await cart.getByRole('button', { name: /^Продать · Карта/ }).click();
  await expect(cart.getByRole('status')).toContainText('Продано');
  expect(await balance()).toBe(balanceBefore - water.price.amount);
  const x1 = await shiftState(request);
  expect(x1.x?.topUpByMethod).toEqual(x0.x?.topUpByMethod);
  expect((x1.x?.shopByMethod?.card ?? 0) - (x0.x?.shopByMethod?.card ?? 0)).toBe(shirt.price.amount);
  expect((await shiftOperations(request, 'shopSale'))[0]?.client?.id).toBe(member.id);
  await endAt(request, pc.pcId);
});

test('the bar refuses more than is in stock and a changed price, and books nothing; the same cart is booked once', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const item = await newProduct(request, 'stock', { price: 500_000, stockQty: 5 });
  const x0 = await shiftState(request);

  await signIn(page, CASHIER_PIN);
  await page.goto('/#/bar');
  const tile = goods(page).getByRole('button', { name: new RegExp(`^${item.title}`) });
  await tile.click();
  await tile.click();
  // The owner counts the shelf meanwhile: one left.
  const counted = await request.patch(`${API}/admin/products/${item.id}`, { headers: owner, data: { stockQty: 1 } });
  expect(counted.ok(), await counted.text()).toBeTruthy();
  const cart = cartOf(page);
  await cart.getByRole('button', { name: /^Продать · Наличные/ }).click();
  await expect(cart.getByText(/осталось 1/).first()).toBeVisible();
  await expect(cart.locator(`[data-line="${item.id}"] [data-qty]`)).toHaveText('1');
  expect((await shiftState(request)).x?.shopByMethod?.cash ?? 0).toBe(x0.x?.shopByMethod?.cash ?? 0);
  expect((await productOf(request, item.id))?.stockQty).toBe(1);

  // A total the server does not price so books nothing.
  const stale = await moneyPost(request, '/admin/shop/sales', {
    saleId: randomUUID(),
    items: [{ productId: item.id, qty: 1 }],
    total: item.price.amount + 100,
    payment: { method: 'cash', amount: item.price.amount + 100 },
  });
  expect(stale.status()).toBe(409);
  expect(await reasonOf(stale)).toBe('priceChanged');

  // One cart is booked once: its saleId under a new key is `saleExists`, its key with another body is refused.
  const saleId = randomUUID();
  const key = randomUUID();
  const first = await barSale(request, [{ product: item, qty: 1 }], { saleId, key });
  expect(first.status(), await first.text()).toBe(201);
  const again = await barSale(request, [{ product: item, qty: 1 }], { saleId });
  expect(again.status()).toBe(409);
  expect(await reasonOf(again)).toBe('saleExists');
  const reused = await barSale(request, [{ product: item, qty: 1 }], { key });
  expect(reused.status()).toBe(409);
  expect(await reasonOf(reused)).toBe('idempotencyKeyReused');
  expect((await productOf(request, item.id))?.stockQty).toBe(0);
});

test('a bar sale is voided with a reason in its shift: stock and expected cash come back, a second void is refused', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const item = await newProduct(request, 'void', { price: 600_000, stockQty: 5 });
  const sold = await barSale(request, [{ product: item, qty: 2 }]);
  expect(sold.status(), await sold.text()).toBe(201);
  const saleId = ((await sold.json()) as { sale: { id: string } }).sale.id;
  const before = await shiftState(request);

  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  const row = page
    .locator('[data-feed="column"]')
    .getByRole('listitem')
    .filter({ hasText: item.title })
    .filter({ hasText: 'Продажа бара' });
  await row.getByRole('button', { name: 'Аннулировать…' }).click();
  const sheet = page.getByRole('dialog', { name: 'Аннулировать продажу' });
  await sheet.getByRole('button', { name: 'Ошибка кассира' }).click();
  await sheet.getByRole('button', { name: 'Аннулировать', exact: true }).click();
  await expect(sheet.getByRole('status')).toContainText('Аннулировано');
  await sheet.getByRole('button', { name: 'Готово' }).click();
  await expect(row).toContainText('аннулирован');
  await expect(row.getByRole('button', { name: 'Аннулировать…' })).toHaveCount(0);

  expect((await productOf(request, item.id))?.stockQty).toBe(5);
  const after = await shiftState(request);
  expect((before.expectedCash ?? 0) - (after.expectedCash ?? 0)).toBe(item.price.amount * 2);
  expect((after.x?.shopVoidCount ?? 0) - (before.x?.shopVoidCount ?? 0)).toBe(1);
  const second = await moneyPost(request, `/admin/shop/sales/${saleId}/void`, { reasonCode: 'mistake' });
  expect(second.status()).toBe(409);
  expect(await reasonOf(second)).toBe('alreadyVoided');
});

test('the owner adds a product at the desk and it sells at the bar; a price change keeps the stock; archived it is gone', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  await stubPrint(page);
  // A cashier sees no «Новый товар».
  await signIn(page, CASHIER_PIN);
  await page.goto('/#/shop');
  await expect(page.getByRole('heading', { name: 'Магазин и склад' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Новый товар' })).toHaveCount(0);

  await signIn(page, OWNER_PIN);
  await page.goto('/#/shop');
  await page.getByRole('button', { name: 'Новый товар' }).click();
  const sheet = page.getByRole('dialog', { name: 'Новый товар' });
  const title = `E2E чай ${Date.now()}`;
  await sheet.getByLabel('Название').fill(title);
  await sheet.getByLabel('Цена').fill('7000');
  await sheet.getByLabel('Остаток').fill('4');
  await sheet.getByRole('button', { name: 'Добавить' }).click();
  await expect(page.getByText(`Товар добавлен · ${title}`)).toBeVisible();
  const created = (await products(request)).find((p) => p.title === title);
  expect(created?.price.amount).toBe(700_000);
  expect(created?.stockQty).toBe(4);

  // Sold at the bar.
  await nav(page).getByRole('button', { name: 'Бар', exact: true }).click();
  await goods(page)
    .getByRole('button', { name: new RegExp(`^${title}`) })
    .click();
  await cartOf(page)
    .getByRole('button', { name: /^Продать · Наличные/ })
    .click();
  await expect(cartOf(page).getByRole('status')).toContainText('Продано');
  expect((await productOf(request, created!.id))?.stockQty).toBe(3);

  // The bar sells one more while the owner edits the price: the save does not write the old quantity back.
  await nav(page).getByRole('button', { name: 'Магазин и склад', exact: true }).click();
  await page.getByRole('row').filter({ hasText: title }).click();
  const panel = page.locator('section').filter({ has: page.getByRole('heading', { name: title }) });
  await expect(panel.getByLabel('Остаток')).toHaveValue('3');
  const sold = await barSale(request, [{ product: created!, qty: 1 }]);
  expect(sold.status(), await sold.text()).toBe(201);
  await panel.getByLabel('Цена').fill('8000');
  await panel.getByRole('button', { name: 'Сохранить', exact: true }).click();
  await expect(panel.getByText('Сохранено')).toBeVisible();
  const repriced = await productOf(request, created!.id);
  expect(repriced?.price.amount).toBe(800_000);
  expect(repriced?.stockQty).toBe(2);

  // Archived: gone from the list and from the bar.
  await panel.getByRole('button', { name: 'В архив' }).click();
  await page
    .getByRole('dialog', { name: `В архив · ${title}` })
    .getByRole('button', { name: 'В архив' })
    .click();
  await expect(page.getByRole('row').filter({ hasText: title })).toHaveCount(0);
  expect(await productOf(request, created!.id)).toBeUndefined();
  await nav(page).getByRole('button', { name: 'Бар', exact: true }).click();
  await expect(goods(page).getByRole('button').first()).toBeVisible();
  await expect(goods(page).getByRole('button', { name: new RegExp(`^${title}`) })).toHaveCount(0);
});

test('a session is moved to another PC with its time and money, and the old PC is told it ended', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const a = await registerAgent(request, 'move-a');
  const b = await registerAgent(request, 'move-b');
  await heartbeat(request, b);
  const member = await newClient(request, 'move');
  const sessionId = await seatMember(request, a, member.id);
  const before = await seatOf(request, a.pcId);
  const t0 = Date.now();

  await signIn(page, CASHIER_PIN);
  // What the tile says (player, «ждёт входа», game): the full tiles of the zone view.
  await zonesView(page);
  await page.locator(`#seat-${a.pcId}`).click();
  await page.getByRole('button', { name: 'Пересадить на другой ПК…' }).click();
  await expect(page.getByText(/^Пересадка с .+: нажмите свободный ПК/)).toBeVisible();
  await page.locator(`#seat-${b.pcId}`).click();
  const sheet = page.getByRole('dialog', { name: /^Пересадить · / });
  await expect(sheet).toContainText('Часы идут');
  await sheet.getByRole('button', { name: 'Пересадить', exact: true }).click();
  await expect(sheet).toHaveCount(0);
  await expect(page.getByText(/^Пересажен на/)).toBeVisible();
  await expect(page.locator(`#seat-${b.pcId}`)).toContainText('ждёт входа');

  const onB = await seatOf(request, b.pcId);
  const elapsed = Math.round((Date.now() - t0) / 1000);
  expect(onB.session?.id).toBe(sessionId);
  expect(onB.session?.cost.amount).toBe(before.session?.cost.amount);
  expect(
    Math.abs((onB.session?.secondsLeft ?? 0) - ((before.session?.secondsLeft ?? 0) - elapsed)),
  ).toBeLessThanOrEqual(5);
  expect(onB.signedIn).toBe(false);
  expect((await seatOf(request, a.pcId)).session).toBeNull();

  // The old PC: its own end is a clean «not active» with the session ended there; its events change nothing.
  const end = await agentCall(request, a, 'POST', `/sessions/${sessionId}/end`, {
    reason: 'user',
    secondsUsed: 60,
    endedAt: new Date().toISOString(),
  });
  expect(end.status()).toBe(409);
  const ended = (await end.json()) as { error: { code: string; details: { session: { id: string; state: string } } } };
  expect(ended.error.code).toBe('sessionNotActive');
  expect(ended.error.details.session.state).toBe('ended');
  const events = await agentCall(
    request,
    a,
    'POST',
    `/sessions/${sessionId}/events`,
    { events: [{ sessionId, type: 'ended', at: new Date().toISOString(), data: { reason: 'user' } }] },
    undefined,
    { 'Idempotency-Key': randomUUID() },
  );
  expect(events.status(), await events.text()).toBe(204);
  expect((await seatOf(request, b.pcId)).session?.id).toBe(sessionId);

  // The player signs in on the new PC; the old one points elsewhere.
  const login = (pc: AgentPc): Promise<APIResponse> =>
    agentCall(request, pc, 'POST', '/auth/login', {
      kind: 'password',
      pcId: pc.pcId,
      hwid: pc.hwid,
      username: member.username,
      password: member.password,
    });
  const onNew = await login(b);
  expect(onNew.status(), await onNew.text()).toBe(200);
  const onOld = await login(a);
  expect(onOld.status()).toBe(409);
  expect(await reasonOf(onOld)).toBe('activeSessionElsewhere');

  // The feed tells the move.
  expect((await shiftOperations(request, 'sessionMove')).some((r) => r.sessionId === sessionId)).toBe(true);
  await expect(
    page.locator('[data-feed="column"]').getByRole('listitem').filter({ hasText: 'Пересадка' }).first(),
  ).toBeVisible();
  await endAt(request, b.pcId);
});

test('a move to a busy, maintenance or still-playing PC is refused with the reason', async ({ page, request }) => {
  await ensureShift(request);
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const a = await registerAgent(request, 'mv-a');
  const b = await registerAgent(request, 'mv-b');
  const c = await registerAgent(request, 'mv-c');
  await heartbeat(request, b);
  await heartbeat(request, c);
  const sessionId = await seatMember(request, a, (await newClient(request, 'mv-a')).id);
  await seatMember(request, c, (await newClient(request, 'mv-c')).id);

  const busy = await moveSession(request, { fromPcId: a.pcId, sessionId, toPcId: c.pcId });
  expect(busy.status()).toBe(409);
  expect(await reasonOf(busy)).toBe('pcBusy');

  const maintenance = async (on: boolean): Promise<void> => {
    const res = await request.patch(`${API}/admin/pcs/${b.pcId}`, { headers: owner, data: { maintenance: on } });
    expect(res.ok(), await res.text()).toBeTruthy();
  };
  await maintenance(true);
  const inService = await moveSession(request, { fromPcId: a.pcId, sessionId, toPcId: b.pcId });
  expect(inService.status()).toBe(403);
  expect(await reasonOf(inService)).toBe('pcMaintenance');

  // Picking the target, the map dims the PCs that cannot take the session.
  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${a.pcId}`).click();
  await page.getByRole('button', { name: 'Пересадить на другой ПК…' }).click();
  await expect(page.locator(`#seat-${b.pcId}`)).toHaveAttribute('aria-disabled', 'true');
  await expect(page.locator(`#seat-${c.pcId}`)).toHaveAttribute('aria-disabled', 'true');
  await page.keyboard.press('Escape');
  await expect(page.getByText(/^Пересадка с/)).toHaveCount(0);

  // A PC still holding a session of its own it has not sent.
  await maintenance(false);
  await heartbeat(request, b, { offlineQueue: 1 });
  const local = await moveSession(request, { fromPcId: a.pcId, sessionId, toPcId: b.pcId });
  expect(local.status()).toBe(409);
  expect(await reasonOf(local)).toBe('targetHasLocalSession');

  await heartbeat(request, b);
  const moved = await moveSession(request, { fromPcId: a.pcId, sessionId, toPcId: b.pcId });
  expect(moved.status(), await moved.text()).toBe(200);
  // The map's old view (the session on A) moves nothing a second time.
  const stale = await moveSession(request, { fromPcId: a.pcId, sessionId, toPcId: c.pcId });
  expect(stale.status()).toBe(409);
  expect(await reasonOf(stale)).toBe('sessionMoved');
  await endAt(request, b.pcId);
  await endAt(request, c.pcId);
});

test('a walk-in guest and a kiosk guest moved to another PC sign in there with «Гость»', async ({ request }) => {
  await ensureShift(request);
  const a = await registerAgent(request, 'g-a');
  const b = await registerAgent(request, 'g-b');
  const c = await registerAgent(request, 'g-c');
  const d = await registerAgent(request, 'g-d');
  await heartbeat(request, b);
  await heartbeat(request, d);
  const tariffId = await standardTariff(request);
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const guestSession = async (res: APIResponse): Promise<string | undefined> =>
    ((await res.json()) as { session: { id: string } | null }).session?.id;

  // A walk-in guest the desk seated.
  const quote = (await (
    await request.post(`${API}/admin/quote`, { headers: cashier, data: { tariffId, pcId: a.pcId, minutes: 60 } })
  ).json()) as { total: { amount: number } };
  const seated = await moneyPost(request, '/admin/sessions/guest', {
    pcId: a.pcId,
    tariffId,
    minutes: 60,
    prepaid: true,
    payment: { amount: quote.total.amount, method: 'cash' },
  });
  expect(seated.status(), await seated.text()).toBe(201);
  const deskSession = ((await seated.json()) as { session: { id: string } }).session.id;
  const movedDesk = await moveSession(request, { fromPcId: a.pcId, sessionId: deskSession, toPcId: b.pcId });
  expect(movedDesk.status(), await movedDesk.text()).toBe(200);
  const onB = await agentCall(request, b, 'POST', '/auth/guest', { pcId: b.pcId, hwid: b.hwid });
  expect(onB.status(), await onB.text()).toBe(200);
  expect(await guestSession(onB)).toBe(deskSession);

  // A guest who signed in at the kiosk and bought time there.
  const kiosk = await agentCall(request, c, 'POST', '/auth/guest', { pcId: c.pcId, hwid: c.hwid });
  expect(kiosk.status(), await kiosk.text()).toBe(200);
  const guest = (await kiosk.json()) as { accessToken: string; user: { id: string } };
  const paid = await moneyPost(request, '/admin/wallet/topup', {
    userId: guest.user.id,
    amount: 5_000_000,
    method: 'cash',
  });
  expect(paid.ok(), await paid.text()).toBeTruthy();
  const own = await agentCall(
    request,
    c,
    'POST',
    '/sessions',
    { pcId: c.pcId, userId: guest.user.id, tariffId, minutes: 60, prepaid: true },
    guest.accessToken,
    { 'Idempotency-Key': randomUUID() },
  );
  expect(own.status(), await own.text()).toBe(201);
  const kioskSession = ((await own.json()) as { id: string }).id;
  const movedKiosk = await moveSession(request, { fromPcId: c.pcId, sessionId: kioskSession, toPcId: d.pcId });
  expect(movedKiosk.status(), await movedKiosk.text()).toBe(200);
  const onD = await agentCall(request, d, 'POST', '/auth/guest', { pcId: d.pcId, hwid: d.hwid });
  expect(onD.status(), await onD.text()).toBe(200);
  expect(await guestSession(onD)).toBe(kioskSession);

  await endAt(request, b.pcId);
  await endAt(request, d.pcId);
});

test("a player's call rings at the desk until «Иду», and repeats do not ring again", async ({ page, request }) => {
  // Two beeps 5 s apart and two quiet windows longer than a ring, on top of the sign-in and the polls.
  test.setTimeout(60_000);
  const pc = await registerAgent(request, 'call');
  const call = (at: string): Promise<APIResponse> =>
    agentCall(
      request,
      pc,
      'POST',
      '/support/call-admin',
      { pcId: pc.pcId, category: 'technical', message: 'E2E мышь не работает', at },
      undefined,
      { 'Idempotency-Key': randomUUID() },
    );
  await stubAudio(page);
  await signIn(page, CASHIER_PIN);
  await expect(page.getByRole('heading', { name: 'Карта зала' })).toBeVisible();

  const first = await call(new Date().toISOString());
  expect(first.status(), await first.text()).toBe(201);
  expect(((await first.json()) as { queuePosition: number }).queuePosition).toBeGreaterThanOrEqual(1);
  const bell = page.getByRole('button', { name: /^Вызовы \d+$/ });
  await expect(bell).toBeVisible();
  await expect(page.locator(`#seat-${pc.pcId} [aria-label="Вызов администратора"]`)).toBeVisible();
  // It rings every 5 s while nobody answers.
  await expect.poll(() => beeps(page), { timeout: 15_000 }).toBeGreaterThanOrEqual(2);

  await bell.click();
  const row = page.getByRole('dialog', { name: 'Вызовы игроков' }).locator(`[data-call-pc="${pc.pcId}"]`);
  await expect(row).toContainText('E2E мышь не работает');
  await row.getByRole('button', { name: 'Иду' }).click();
  // A registered PC has no socket here: the player is not told, and the inbox says so.
  await expect(row).toContainText('ПК не на связи — игрок не получил сообщение');
  const answered = await beeps(page);
  await page.waitForTimeout(6_000);
  expect(await beeps(page)).toBe(answered);

  // Pressed again a second later: one more call of the same PC, shown, not ringing.
  const at = new Date(Date.now() + 1000).toISOString();
  expect((await call(at)).status()).toBe(201);
  await expect(row).toContainText('×2');
  const repeated = await beeps(page);
  await page.waitForTimeout(6_000);
  expect(await beeps(page)).toBeLessThanOrEqual(repeated + 1);
  // The same press again (its telemetry copy, a replay) is still that one call.
  expect((await call(at)).status()).toBe(201);
  expect(((await overview(request)).calls ?? []).filter((c) => c.pcId === pc.pcId)).toHaveLength(2);

  await row.getByRole('button', { name: 'Закрыть вызов' }).click();
  await expect(page.getByRole('button', { name: /^Вызовы \d+$/ })).toHaveCount(0);
});

test('a call that came only through telemetry and a «report a problem» text reach the inbox; a bad event does not break telemetry', async ({
  request,
}) => {
  const pc = await registerAgent(request, 'tele');
  const now = Date.now();
  const at = (ms: number): string => new Date(now - ms).toISOString();
  const res = await agentCall(request, pc, 'POST', `/agents/${pc.pcId}/telemetry`, {
    samples: [
      {
        cpuPct: 37,
        gpuPct: 12,
        ramUsedMb: 4096,
        temps: { cpu: 55, gpu: 48 },
        fps: null,
        netMbps: { up: 1, down: 5 },
        uptimeSec: 600,
        at: at(0),
      },
    ],
    events: [
      {
        kind: 'callAdmin',
        at: at(3000),
        data: { pcId: pc.pcId, userId: null, category: 'help', message: 'E2E телеметрия', at: at(3000) },
      },
      {
        kind: 'shellClientError',
        at: at(2000),
        data: { level: 'warn', message: '[user report] мышь не работает', stack: null, route: '/support' },
      },
      { kind: 'callAdmin', at: at(1000), data: { pcId: pc.pcId, category: 'x', message: null, at: at(1000) } },
    ],
  });
  expect(res.status(), await res.text()).toBe(204);

  const calls = ((await overview(request)).calls ?? []).filter((c) => c.pcId === pc.pcId);
  expect(calls.map((c) => c.category).sort()).toEqual(['help', 'problem']);
  expect(calls.find((c) => c.category === 'problem')?.message).toBe('мышь не работает');
  // The batch still counted: the PC's metrics are the sample.
  const hall = (await (
    await request.get(`${API}/admin/pcs`, { headers: auth(await tokenFor(request, OWNER_PIN)) })
  ).json()) as { items: { id: string; metrics: { cpuPct: number } | null }[] };
  expect(hall.items.find((p) => p.id === pc.pcId)?.metrics?.cpuPct).toBe(37);

  // Closed, so the inbox of the next tests starts empty.
  const headers = auth(await tokenFor(request, CASHIER_PIN));
  for (const c of calls) {
    const closed = await request.post(`${API}/admin/calls/${c.id}/resolve`, { headers, data: {} });
    expect(closed.ok(), await closed.text()).toBeTruthy();
  }
  expect(((await overview(request)).calls ?? []).filter((c) => c.pcId === pc.pcId)).toHaveLength(0);
});

test('bulk actions report each PC: offline PCs are skipped for power, a busy PC is ended first after asking', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const a = await registerAgent(request, 'bulk-a');
  const b = await registerAgent(request, 'bulk-b');
  const c = await registerAgent(request, 'bulk-c');
  // A never heartbeats: it is offline.
  await heartbeat(request, b);
  await heartbeat(request, c);
  const member = await newClient(request, 'bulk');
  const sessionId = await seatMember(request, c, member.id);

  await signIn(page, CASHIER_PIN);
  for (const pc of [a, b, c]) await page.locator(`#seat-${pc.pcId}`).click({ modifiers: ['Control'] });
  await expect(page.getByRole('heading', { name: 'Выбрано 3' })).toBeVisible();
  const panel = page.locator('aside').filter({ has: page.getByRole('heading', { name: 'Выбрано 3' }) });
  const result = (pc: AgentPc) =>
    panel.getByRole('list', { name: 'Результат по ПК' }).locator(`[data-pc-result="${pc.pcId}"]`);

  // A message reaches every PC, the offline one when it comes back.
  await panel.getByLabel('Сообщение на экран').fill('E2E: закрываемся');
  await panel.getByRole('button', { name: /^Сообщение \(3\)/ }).click();
  for (const pc of [a, b, c]) await expect(result(pc)).toContainText('в очереди');

  // A reboot asks first, naming the player it would interrupt.
  await panel.getByRole('button', { name: /^Перезагрузить/ }).click();
  const confirm = page.getByRole('dialog', { name: /^Перезагрузить/ });
  await expect(confirm).toContainText(member.displayName);
  await expect(confirm).toContainText('Сеанс будет завершён, неиспользованное время вернётся на баланс');
  await confirm.getByRole('button', { name: 'Перезагрузить', exact: true }).click();
  await expect(result(c)).toContainText('сеанс завершён');
  await expect(result(c)).toContainText('в очереди');
  await expect(result(a)).toContainText('пропущен: офлайн');
  await expect(result(b)).toContainText('в очереди');
  expect((await seatOf(request, c.pcId)).session).toBeNull();
  expect((await shiftOperations(request, 'sessionEnd')).some((r) => r.sessionId === sessionId)).toBe(true);

  // A plain click is one PC again.
  await page.locator(`#seat-${b.pcId}`).click();
  await expect(page.getByRole('heading', { name: 'Выбрано 3' })).toHaveCount(0);
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
});

test('several PCs at once: a switched-off one is woken through a PC that is on, free ones get guest postpaid, and the sessions end together', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const off = await registerAgent(request, 'wake-a');
  const b = await registerAgent(request, 'post-b');
  const c = await registerAgent(request, 'post-c');
  // `off` never heartbeats: it is switched off. b and c are on and free.
  await heartbeat(request, b);
  await heartbeat(request, c);

  await signIn(page, CASHIER_PIN);
  for (const pc of [off, b, c]) await page.locator(`#seat-${pc.pcId}`).click({ modifiers: ['Control'] });
  const panel = page.locator('aside').filter({ has: page.getByRole('heading', { name: 'Выбрано 3' }) });
  await expect(panel).toBeVisible();

  // «Включить» goes to the switched-off PC only: a PC that is on sends it the Wake-on-LAN packet.
  await panel.getByRole('button', { name: /^Включить \(1 из 3\)/ }).click();
  const wake = panel.getByRole('list', { name: 'Результат по ПК' }).locator(`[data-pc-result="${off.pcId}"]`);
  await expect(wake).toContainText('сигнал');
  await expect(wake).toContainText('через');

  // Guest postpaid on the two free PCs, after a confirm listing them with their tariff.
  await panel.getByRole('button', { name: /^Открыть постоплату \(2 из 3\)/ }).click();
  await panel.getByRole('button', { name: 'Открыть', exact: true }).click();
  const rows = panel.getByRole('list', { name: 'Сеансы по ПК' });
  for (const pc of [b, c])
    await expect(rows.locator(`[data-pc-result="${pc.pcId}"]`)).toContainText('постоплата открыта');
  for (const pc of [b, c]) {
    const seat = await seatOf(request, pc.pcId);
    expect(seat.session?.isPrepaid).toBe(false);
  }

  // Both sessions end together; the bills go to «Расчёт с гостями и долги».
  await panel.getByRole('button', { name: /^Завершить сеансы \(2 из 3\)/ }).click();
  await panel.getByRole('button', { name: 'Завершить', exact: true }).click();
  for (const pc of [b, c]) await expect(rows.locator(`[data-pc-result="${pc.pcId}"]`)).toContainText('сеанс завершён');
  for (const pc of [b, c]) expect((await seatOf(request, pc.pcId)).session).toBeNull();

  // One switched-off PC: «Включить» heads its card.
  await page.keyboard.press('Escape');
  await page.locator(`#seat-${off.pcId}`).click();
  const offCard = page.getByRole('region', { name: 'ПК выключен' });
  await offCard.getByRole('button', { name: 'Включить', exact: true }).click();
  await expect(page.getByText(/сигнал (включения отправлен|уйдёт) через/)).toBeVisible();

  // A whole group in one press: «Все» picks every PC of the map.
  await page.keyboard.press('Escape');
  await page.getByRole('button', { name: 'Выбрать', exact: true }).click();
  await page
    .getByRole('group', { name: 'Выбрать группу' })
    .getByRole('button', { name: /^Все \d+/ })
    .click();
  await expect(page.getByRole('heading', { name: /^Выбрано \d+/ })).toBeVisible();
});

test('a single PC command says when the PC is offline or busy instead of claiming success', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const offline = await registerAgent(request, 'one-off');
  const seated = await registerAgent(request, 'one-busy');
  await heartbeat(request, seated);
  const member = await newClient(request, 'one-busy');
  await seatMember(request, seated, member.id);

  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${offline.pcId}`).click();
  await page.getByRole('button', { name: /^Ещё ⋯/ }).click();
  await page.getByRole('button', { name: 'Заблокировать', exact: true }).click();
  await expect(page.getByText(/офлайн — команда в очереди/)).toBeVisible();

  // Rebooting a busy PC asks first and offers to move the player instead.
  await page.locator(`#seat-${seated.pcId}`).click();
  await page.getByRole('button', { name: /^Ещё ⋯/ }).click();
  await page.getByRole('button', { name: 'Перезагрузить', exact: true }).click();
  const confirm = page.getByRole('dialog', { name: /^Перезагрузить/ });
  await expect(confirm).toContainText(member.displayName);
  await expect(confirm.getByRole('button', { name: 'Пересадить' })).toBeVisible();
  await confirm.getByRole('button', { name: 'Отмена' }).click();
  expect((await seatOf(request, seated.pcId)).session).not.toBeNull();
  await endAt(request, seated.pcId);
});

// ---------------------------------------------------------------------------------------------------------------------
// Cash desk F («Командный центр»): the game on a busy seat
// ---------------------------------------------------------------------------------------------------------------------

test('a busy seat shows the game its PC reports', async ({ page, request }) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'game');
  await heartbeat(request, pc);
  const member = await newClient(request, 'game');
  const sessionId = await seatMember(request, pc, member.id);
  // «Counter-Strike 2» is in the mock's catalog and in games.e2e.json (the real server's seed).
  const games = (await (
    await request.get(`${API}/admin/games`, { headers: auth(await tokenFor(request, OWNER_PIN)) })
  ).json()) as { items: { id: string; title: string }[] };
  const cs2 = games.items.find((g) => g.title === 'Counter-Strike 2');
  expect(cs2, 'Counter-Strike 2 in the catalog').toBeTruthy();
  await heartbeat(request, pc, {
    currentSessionId: sessionId,
    runningGames: [{ gameId: cs2!.id, pid: 4242, startedAt: new Date().toISOString() }],
  });
  expect((await seatOf(request, pc.pcId)).game?.title).toBe('Counter-Strike 2');

  // The tile names the game, with its cover art or without (a catalog game may have none).
  await signIn(page, CASHIER_PIN);
  // What the tile says (player, «ждёт входа», game): the full tiles of the zone view.
  await zonesView(page);
  const tile = page.locator(`#seat-${pc.pcId}`);
  await expect(tile).toContainText('Counter-Strike 2');

  // The game closed: the next heartbeat lists none, and the tile forgets it.
  await heartbeat(request, pc, { currentSessionId: sessionId, runningGames: [] });
  expect((await seatOf(request, pc.pcId)).game ?? null).toBeNull();
  await expect(tile).not.toContainText('Counter-Strike 2');
  await endAt(request, pc.pcId);
});

// ---------------------------------------------------------------------------------------------------------------------
// The machine: games disk and hardware (D-73)
// ---------------------------------------------------------------------------------------------------------------------

test('«Состояние ПК» shows the games disk a PC reports, and the hall list carries its hardware', async ({
  page,
  request,
}) => {
  const pc = await registerAgent(request, 'disk');
  await heartbeat(request, pc, {
    gamesVolume: { owner: 'agent', mounted: false, driveLetter: 'G', since: new Date().toISOString() },
  });
  const hall = (await (
    await request.get(`${API}/admin/pcs`, { headers: auth(await tokenFor(request, OWNER_PIN)) })
  ).json()) as {
    items: {
      id: string;
      name: string;
      gamesVolume?: { mounted?: boolean } | null;
      hardware: { cpu: { model: string } } | null;
    }[];
  };
  const mine = hall.items.find((p) => p.id === pc.pcId);
  expect(mine, 'the PC in the hall list').toBeTruthy();
  expect(mine!.gamesVolume?.mounted).toBe(false);
  // What registerAgent sent at registration.
  expect(mine!.hardware?.cpu.model).toBe('E2E CPU');

  await signIn(page, CASHIER_PIN);
  await page.goto('/#/health');
  const row = page.locator('tbody tr').filter({ has: page.locator(`[title="${mine!.name}"]`) });
  await expect(row).toContainText(/не подключён с \d{2}:\d{2}/);

  // Back: the next heartbeat says it is connected again.
  await heartbeat(request, pc, {
    gamesVolume: { owner: 'agent', mounted: true, driveLetter: 'G', since: new Date().toISOString() },
  });
  await page.reload();
  await expect(row).toContainText(/(?<!не )подключён с \d{2}:\d{2}/);
});

test('the hall editor shows the hardware the selected PC reported', async ({ page, request }) => {
  test.skip(
    REAL,
    "The server's dev seed puts its seats at pixel positions (x up to 660): the hall grid is hundreds of cells wide and " +
      'too slow to drive. The hardware in GET /admin/pcs is checked on the server by the games-disk test above.',
  );
  const pc = await registerAgent(request, 'hw');
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const hall = (await (await request.get(`${API}/admin/pcs`, { headers: owner })).json()) as {
    items: { id: string; name: string; x: number; y: number }[];
  };
  const mine = hall.items.find((p) => p.id === pc.pcId);
  expect(mine, 'the PC in the hall list').toBeTruthy();
  // A cell of its own: a PC registers onto the first cell unless the owner set up its seat, and a cell shows one device.
  const taken = new Set(hall.items.map((p) => `${p.x}:${p.y}`));
  let x = 0;
  let y = 0;
  while (taken.has(`${x}:${y}`)) {
    x = (x + 1) % 10;
    y += x === 0 ? 1 : 0;
  }
  const placed = await request.patch(`${API}/admin/pcs/${pc.pcId}`, { headers: owner, data: { x, y } });
  expect(placed.ok(), await placed.text()).toBeTruthy();

  await signIn(page, OWNER_PIN);
  await page.goto('/#/hall');
  await page.locator(`button[title^="${mine!.name} · "]`).click();
  // The selected device's panel, with what registerAgent sent at registration under «Железо».
  const panel = page.locator('section').filter({ has: page.getByText('Железо', { exact: true }) });
  await expect(panel.locator('h2').first()).toHaveText(mine!.name);
  await expect(panel).toContainText('E2E CPU');
  await expect(panel).toContainText('ядер: 4, потоков: 8');
  await expect(panel).toContainText('8 ГБ');
  await expect(panel).toContainText('10.0.22631');

  // A diskless seat is marked in the same panel (SHELL_CHANGES 25).
  const diskless = panel.getByRole('switch', { name: 'Без постоянного диска' });
  await expect(diskless).toHaveAttribute('aria-checked', 'false');
  await diskless.click();
  await expect(diskless).toHaveAttribute('aria-checked', 'true');
});

test('one machine registered twice is a pending duplicate with its own number, which the owner merges back (D-110)', async ({
  page,
  request,
}) => {
  // The field bug «два ПК с номером 17»: a PC whose hardware id changed came back as a new PC with the old number.
  const mac = `A8:A1:59:${randomBytes(3).toString('hex').match(/../g)!.join(':').toUpperCase()}`;
  const body = (hwid: string, machineGuid: string): Record<string, unknown> => ({
    hwid,
    machineName: 'E2E-DUP',
    agentVersion: '1.0.33',
    hardware: {
      cpu: { model: 'E2E CPU', cores: 4, threads: 8 },
      gpu: [],
      ramMb: 8192,
      disks: [],
      monitors: [],
      network: { mac, ip: '10.0.9.17', adapter: 'Ethernet' },
      os: { version: '10.0.22631', build: '22631' },
      peripherals: [],
    },
    ipAddress: '10.0.9.17',
    macAddress: mac,
    machineGuid,
    macAddresses: [mac],
  });
  const register = (hwid: string, machineGuid: string): Promise<APIResponse> =>
    request.post(`${API}/agents/register`, { headers: { 'X-Club-Key': 'e2e' }, data: body(hwid, machineGuid) });
  const original = await register(`e2e-dup-a-${Date.now()}`, randomUUID());
  expect(original.ok(), await original.text()).toBeTruthy();
  const { pcId: kept } = (await original.json()) as { pcId: string };

  // Windows reinstalled (another MachineGuid) and another hardware id: only the network card is the same.
  const hwid = `e2e-dup-b-${Date.now()}`;
  const guid = randomUUID();
  const again = await register(hwid, guid);
  expect(again.status()).toBe(403);
  const duplicate = ((await again.json()) as { error: { details: { reason: string; pcId: string } } }).error.details;
  expect(duplicate.reason).toBe('pendingApproval');
  expect(duplicate.pcId).not.toBe(kept);

  const owner = auth(await tokenFor(request, OWNER_PIN));
  const hall = (await (await request.get(`${API}/admin/pcs`, { headers: owner })).json()) as {
    items: { id: string; name: string; number: number; duplicateOf?: string | null }[];
  };
  const keptPc = hall.items.find((p) => p.id === kept)!;
  const dupPc = hall.items.find((p) => p.id === duplicate.pcId)!;
  expect(dupPc.duplicateOf).toBe(kept);
  expect(dupPc.number).not.toBe(keptPc.number);
  expect(hall.items.filter((p) => p.number === keptPc.number)).toHaveLength(1);

  await signIn(page, OWNER_PIN);
  await page.goto('/#/hall');
  const row = page.getByTestId('duplicate-pc').filter({ hasText: dupPc.name });
  await expect(row).toContainText(`похоже, тот же компьютер, что ${keptPc.name}`);
  await row.getByRole('button', { name: `Объединить с ${keptPc.name}` }).click();
  await expect(row).toContainText(`Объединить ${dupPc.name} с ${keptPc.name}?`);
  await row.getByRole('button', { name: 'Объединить', exact: true }).click();
  await expect(page.getByText(`${dupPc.name} объединён с ${keptPc.name}`)).toBeVisible();
  await expect(page.getByTestId('duplicate-pc').filter({ hasText: dupPc.name })).toHaveCount(0);

  // The agent, still asking with its backoff, now gets the original PC with its number.
  const merged = await register(hwid, guid);
  expect(merged.ok(), await merged.text()).toBeTruthy();
  const back = (await merged.json()) as { pcId: string; pc: { number: number } };
  expect([back.pcId, back.pc.number]).toEqual([kept, keptPc.number]);

  // Out of the way of the hall tests below, which count on the PCs the other tests registered.
  const gone = await request.delete(`${API}/admin/pcs/${kept}`, { headers: owner });
  expect(gone.ok(), await gone.text()).toBeTruthy();
});

test('the owner marks a PC as without persistent storage, a cashier cannot (SHELL_CHANGES 25)', async ({ request }) => {
  const pc = await registerAgent(request, 'stateless');
  const owner = auth(await tokenFor(request, OWNER_PIN));
  const stateless = async (): Promise<boolean | undefined> => {
    const hall = (await (await request.get(`${API}/admin/pcs`, { headers: owner })).json()) as {
      items: { id: string; stateless?: boolean }[];
    };
    return hall.items.find((p) => p.id === pc.pcId)?.stateless;
  };
  expect(await stateless()).toBe(false);
  const marked = await request.patch(`${API}/admin/pcs/${pc.pcId}`, { headers: owner, data: { stateless: true } });
  expect(marked.ok(), await marked.text()).toBeTruthy();
  expect(await stateless()).toBe(true);
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  expect(
    (await request.patch(`${API}/admin/pcs/${pc.pcId}`, { headers: cashier, data: { stateless: false } })).status(),
  ).toBe(403);
  expect(await stateless()).toBe(true);
});

test('the owner keeps a PC policy of the club, a cashier cannot (SHELL_CHANGES 27)', async ({ request }) => {
  const owner = auth(await tokenFor(request, OWNER_PIN));
  type ClubPolicy = {
    policy: Record<string, unknown> & { version: number; webFilter: { dnsServers: string[] } };
    custom: boolean;
  };
  const read = async (): Promise<ClubPolicy> => {
    const res = await request.get(`${API}/admin/policy`, { headers: owner });
    expect(res.ok(), await res.text()).toBeTruthy();
    return (await res.json()) as ClubPolicy;
  };
  const before = await read();
  // The seed sets no DNS servers: the club's DHCP decides (the boot NIC of a diskless seat keeps its resolver).
  expect(before.policy.webFilter.dnsServers).toEqual([]);

  const edited = { ...before.policy, webFilter: { ...before.policy.webFilter, dnsServers: ['10.10.0.1'] } };
  const saved = await request.put(`${API}/admin/policy`, { headers: owner, data: edited });
  expect(saved.ok(), await saved.text()).toBeTruthy();
  const mine = await read();
  expect(mine.custom).toBe(true);
  expect(mine.policy.version).toBe(before.policy.version + 1);
  expect(mine.policy.webFilter.dnsServers).toEqual(['10.10.0.1']);

  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  expect((await request.get(`${API}/admin/policy`, { headers: cashier })).status()).toBe(403);
  expect((await request.put(`${API}/admin/policy`, { headers: cashier, data: before.policy })).status()).toBe(403);
  expect((await request.delete(`${API}/admin/policy`, { headers: cashier })).status()).toBe(403);
  const broken = { ...before.policy, processAllowlist: { mode: 'maybe', patterns: [] } };
  expect((await request.put(`${API}/admin/policy`, { headers: owner, data: broken })).status()).toBe(400);

  const reset = await request.delete(`${API}/admin/policy`, { headers: owner });
  expect(reset.ok(), await reset.text()).toBeTruthy();
  const back = await read();
  expect(back.custom).toBe(false);
  expect(back.policy.webFilter.dnsServers).toEqual([]);
});

test('the owner edits the PC policy on the hall page and goes back to the default (SHELL_CHANGES 27)', async ({
  page,
}) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/hall');
  const section = page.locator('section').filter({ has: page.getByRole('heading', { name: 'Политика ПК' }) });
  const editor = section.getByRole('textbox', { name: 'Политика ПК (JSON)' });
  await expect(section).toContainText('Политика по умолчанию');
  await expect(editor).toHaveValue(/"dnsServers": \[\]/);

  await editor.fill('{ not json');
  await section.getByRole('button', { name: 'Сохранить политику' }).click();
  await expect(section).toContainText('Это не JSON');

  await section.getByRole('button', { name: 'Отменить правки' }).click();
  const text = await editor.inputValue();
  await editor.fill(text.replace('"dnsServers": []', '"dnsServers": ["10.10.0.1"]'));
  await section.getByRole('button', { name: 'Сохранить политику' }).click();
  await expect(section).toContainText(/Политика сохранена, версия \d+/);
  await expect(section).toContainText('Своя политика клуба');

  await page.reload();
  await expect(editor).toHaveValue(/"10\.10\.0\.1"/);
  await section.getByRole('button', { name: 'Вернуть по умолчанию' }).click();
  await section.getByRole('button', { name: 'Вернуть', exact: true }).click();
  await expect(section).toContainText(/Возвращена политика по умолчанию, версия \d+/);
  await expect(section).toContainText('Политика по умолчанию');
  await expect(editor).toHaveValue(/"dnsServers": \[\]/);
});

type HallItem = { id: string; name: string; number: number; zone: string; x: number; y: number; rotation?: number };

async function hallOf(request: APIRequestContext): Promise<{ items: HallItem[]; plan?: unknown }> {
  const res = await request.get(`${API}/admin/pcs`, { headers: auth(await tokenFor(request, OWNER_PIN)) });
  expect(res.ok(), await res.text()).toBeTruthy();
  return (await res.json()) as { items: HallItem[]; plan?: unknown };
}

test('the owner drags PCs on the hall plan, lines a group up, turns it and draws the bar; two PCs never share a cell (SHELL_CHANGES 94)', async ({
  page,
  request,
}) => {
  const a = await registerAgent(request, 'hall-a');
  const b = await registerAgent(request, 'hall-b');
  let hall = await hallOf(request);
  const find = (id: string): HallItem => hall.items.find((p) => p.id === id)!;
  // A new PC takes a free cell: none shares it.
  for (const id of [a.pcId, b.pcId]) {
    const p = find(id);
    expect(hall.items.filter((o) => o.x === p.x && o.y === p.y).map((o) => o.id)).toEqual([id]);
  }
  // A free strip below the hall to work in.
  const free = Math.max(...hall.items.map((p) => p.y)) + 2;

  await signIn(page, OWNER_PIN);
  await page.goto('/#/hall');
  const plan = page.getByTestId('hall-plan');
  await expect(plan).toBeVisible();
  const tile = (id: string) => plan.locator(`button[data-pc="${find(id).number}"]`);
  const cellCenter = async (x: number, y: number): Promise<{ x: number; y: number }> => {
    const box = (await plan.boundingBox())!;
    return { x: box.x + x * 44 + 22, y: box.y + y * 44 + 22 };
  };
  const drag = async (id: string, x: number, y: number): Promise<void> => {
    const from = (await tile(id).boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    const to = await cellCenter(x, y);
    await page.mouse.move(to.x, to.y, { steps: 8 });
    await page.mouse.up();
  };

  // Drag a PC to a free cell: one save, the server has it there.
  await drag(a.pcId, 1, free);
  await expect.poll(async () => ((hall = await hallOf(request)), [find(a.pcId).x, find(a.pcId).y])).toEqual([1, free]);

  // Onto another PC: refused, named, nothing moves.
  const bBefore = find(b.pcId);
  await drag(b.pcId, 1, free);
  await expect(page.getByText(`Клетка занята: ${find(a.pcId).name}`)).toBeVisible();
  hall = await hallOf(request);
  expect([find(b.pcId).x, find(b.pcId).y]).toEqual([bBefore.x, bBefore.y]);

  // Shift-click picks both; «Расставить» lines them up by number from the cell given, a gap between.
  await tile(a.pcId).click();
  await tile(b.pcId).click({ modifiers: ['Shift'] });
  const panel = page.locator('section').filter({ hasText: 'Выбрано: 2 ПК' });
  await expect(panel).toBeVisible();
  await panel.getByLabel('С колонки (x)').fill('4');
  await panel.getByLabel('С ряда (y)').fill(String(free + 2));
  await panel.getByLabel('Промежуток, клеток').fill('1');
  await panel.getByRole('button', { name: 'Расставить' }).click();
  const [first, second] = [find(a.pcId), find(b.pcId)].sort((p, q) => p.number - q.number);
  await expect
    .poll(async () => {
      hall = await hallOf(request);
      return [find(first!.id).x, find(first!.id).y, find(second!.id).x, find(second!.id).y];
    })
    .toEqual([3, free + 1, 5, free + 1]);

  // The group turns together: where the monitors face.
  await panel.getByRole('button', { name: 'Повернуть вправо' }).click();
  await expect
    .poll(async () => {
      hall = await hallOf(request);
      return [find(a.pcId).rotation, find(b.pcId).rotation];
    })
    .toEqual([90, 90]);

  // The plan: the bar, saved once.
  await page.keyboard.press('Escape');
  const planSection = page.locator('section').filter({ has: page.getByText('План зала', { exact: true }) });
  await planSection.getByRole('button', { name: '+ Бар / касса' }).click();
  await planSection.getByLabel('Подпись').fill('Бар E2E');
  await page.getByRole('button', { name: 'Сохранить', exact: true }).last().click();
  await expect(planSection).toContainText('План зала сохранён');
  await expect(plan.locator('[data-object="bar"]')).toContainText('Бар E2E');
  const saved = (await hallOf(request)).plan as { objects: { kind: string; text: string | null }[] };
  expect(saved.objects.some((o) => o.kind === 'bar' && o.text === 'Бар E2E')).toBeTruthy();

  // Leave the hall without a plan for the other tests.
  await request.delete(`${API}/admin/pcs/plan`, { headers: auth(await tokenFor(request, OWNER_PIN)) });
});

test('a left click picks a PC, a right click opens all its actions; each step opens in a window over the map', async ({
  page,
  request,
}) => {
  const busy = await registerAgent(request, 'quick-busy');
  const free = await registerAgent(request, 'quick-free');
  const member = await newClient(request, 'quick');
  await ensureShift(request);
  await seatMember(request, busy, member.id);
  await signIn(page, CASHIER_PIN);
  const menu = page.getByRole('menu');

  // A left click only picks: no menu.
  await page.locator(`#seat-${busy.pcId}`).click();
  await expect(page.locator(`#seat-${busy.pcId}`)).toHaveAttribute('data-selected', 'true');
  await expect(menu).toBeHidden();

  // A right click: the session's steps at the pointer; each opens the seat card's own sheet.
  await page.locator(`#seat-${busy.pcId}`).click({ button: 'right' });
  await expect(menu).toBeVisible();
  await expect(menu.getByRole('menuitem')).toHaveText([
    'Продлить',
    /^Пополнить/,
    'Пересадить на другой ПК…',
    'Бар',
    'Управление ПК: сообщение, блокировка, перезагрузка…',
    'Открыть карточку',
    'Завершить сеанс',
  ]);
  await menu.getByRole('menuitem', { name: /^Пополнить/ }).click();
  await expect(menu).toBeHidden();
  await expect(page.getByRole('dialog', { name: `Пополнить · ${member.displayName}` })).toBeVisible();
  await page.keyboard.press('Escape');
  // The card is in the window, the right column only says so.
  const window = page.getByRole('dialog', { name: /^ПК/ });
  await expect(window).toBeVisible();
  await expect(page.getByText('Действия открыты в окне над картой')).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(window).toBeHidden();

  // Esc folds the menu and keeps the PC picked.
  await page.locator(`#seat-${busy.pcId}`).click({ button: 'right' });
  await expect(menu).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(menu).toBeHidden();
  await expect(page.locator(`#seat-${busy.pcId}`)).toHaveAttribute('data-selected', 'true');
  await page.locator(`#seat-${busy.pcId}`).click({ button: 'right' });
  await menu.getByRole('menuitem', { name: 'Завершить сеанс' }).click();
  await expect(page.getByRole('dialog').filter({ hasText: member.displayName }).last()).toBeVisible();
  await page.keyboard.press('Escape');
  await page.keyboard.press('Escape');

  // A free PC: «Посадить клиента» puts the cursor in the client field of the card, in the window.
  await page.locator(`#seat-${free.pcId}`).click({ button: 'right' });
  await expect(menu.getByRole('menuitem', { name: 'Посадить гостя · постоплата' })).toBeVisible();
  await menu.getByRole('menuitem', { name: 'Посадить клиента' }).click();
  await expect(page.getByRole('dialog').getByLabel('Кто', { exact: true })).toBeFocused();
  await page.keyboard.press('Escape');
  await page.keyboard.press('Escape');

  // «Посадить гостя · постоплата»: the guest form, postpaid already chosen.
  await page.locator(`#seat-${free.pcId}`).click({ button: 'right' });
  await menu.getByRole('menuitem', { name: 'Посадить гостя · постоплата' }).click();
  const guestWindow = page.getByRole('dialog', { name: /^ПК/ });
  await expect(guestWindow.getByRole('button', { name: /Посадить · постоплата/ })).toBeVisible();
});

test('the map shows the hall as it stands, every PC in view at 1366×768, and the zones on request (SHELL_CHANGES 94)', async ({
  page,
  request,
}) => {
  const hall = await hallOf(request);
  await page.setViewportSize({ width: 1366, height: 768 });
  await signIn(page, OWNER_PIN);
  const plan = page.getByTestId('map-plan');
  await expect(plan).toBeVisible();
  const frame = (await plan.boundingBox())!;
  // Every PC inside the panel without scrolling, at its place: left of a PC further right in its row.
  for (const p of hall.items) {
    const box = (await page.locator(`#seat-${p.id}`).boundingBox())!;
    expect(box.x).toBeGreaterThanOrEqual(frame.x - 1);
    expect(box.y).toBeGreaterThanOrEqual(frame.y - 1);
    expect(box.x + box.width).toBeLessThanOrEqual(frame.x + frame.width + 1);
    expect(box.y + box.height).toBeLessThanOrEqual(frame.y + frame.height + 1);
  }
  const row = hall.items.filter((p) => p.y === hall.items[0]!.y).sort((p, q) => p.x - q.x);
  if (row.length >= 2) {
    const left = (await page.locator(`#seat-${row[0]!.id}`).boundingBox())!;
    const right = (await page.locator(`#seat-${row[row.length - 1]!.id}`).boundingBox())!;
    expect(left.x).toBeLessThan(right.x);
  }

  // «+» enlarges, «Весь зал» fits again; «По зонам» is the old view, remembered.
  await page.getByRole('button', { name: 'Крупнее' }).click();
  await expect(page.getByRole('button', { name: 'Весь зал' })).toBeEnabled();
  await page.getByRole('button', { name: 'Весь зал' }).click();
  await page.getByRole('button', { name: 'По зонам' }).click();
  await expect(plan).toBeHidden();
  await expect(page.locator(`#seat-${hall.items[0]!.id}`)).toBeVisible();
  await page.reload();
  await expect(page.locator(`#seat-${hall.items[0]!.id}`)).toBeVisible();
  await expect(plan).toBeHidden();
  await page.getByRole('button', { name: 'План зала' }).click();
  await expect(plan).toBeVisible();
});

test('a PC without a loaded Vanguard is not offered the games it could not start (D-74)', async ({ request }) => {
  const pc = await registerAgent(request, 'vgk');
  const listed = async (): Promise<{ id: string; launcher: string; antiCheat: string }[]> => {
    const res = await agentCall(request, pc, 'GET', '/games');
    expect(res.ok(), await res.text()).toBeTruthy();
    return ((await res.json()) as { items: { id: string; launcher: string; antiCheat: string }[] }).items;
  };
  await heartbeat(request, pc, { antiCheat: { vanguardInstalled: true, vanguardLoaded: true } });
  const all = await listed();

  // Installed but not loaded until a reboot. The seed policy requires no anti-cheat for every launch (Q-16), so only the
  // games whose own anti-cheat is Vanguard are left out: tagged `vanguard`, or Riot's untagged ones, which the Agent treats
  // as Vanguard.
  await heartbeat(request, pc, { antiCheat: { vanguardInstalled: true, vanguardLoaded: false } });
  const needsVanguard = (g: { launcher: string; antiCheat: string }): boolean =>
    g.antiCheat === 'vanguard' || (g.launcher === 'riot' && g.antiCheat === 'none');
  expect(all.some(needsVanguard)).toBeTruthy();
  expect((await listed()).map((g) => g.id)).toEqual(all.filter((g) => !needsVanguard(g)).map((g) => g.id));

  // Loaded after the reboot: the whole catalog again.
  await heartbeat(request, pc, { antiCheat: { vanguardInstalled: true, vanguardLoaded: true } });
  expect((await listed()).map((g) => g.id)).toEqual(all.map((g) => g.id));
});

test('the owner allows a cashier to sign in to Windows on the PCs, and the PC checks that PIN (staff sign-in)', async ({
  page,
  request,
}) => {
  const pc = await registerAgent(request, 'staff-signin');
  const pin = String(10_000_000 + (randomBytes(4).readUInt32BE() % 90_000_000));
  const name = `E2E техник ${pin.slice(-4)}`;
  const verify = async (p: string): Promise<{ status: number; body: Record<string, unknown> }> => {
    const res = await agentCall(request, pc, 'POST', `/agents/${pc.pcId}/staff/verify`, { pin: p });
    return { status: res.status(), body: (await res.json()) as Record<string, unknown> };
  };
  const reason = (body: Record<string, unknown>): unknown =>
    ((body['error'] as Record<string, unknown>)['details'] as Record<string, unknown>)['reason'];

  await signIn(page, OWNER_PIN);
  await page.goto('/#/staff');
  await page.getByRole('textbox').first().fill(name);
  await page.locator('input[type="password"]').last().fill(pin);
  await page.getByRole('button', { name: 'Добавить', exact: true }).click();
  const row = page.getByRole('row').filter({ hasText: name });
  await expect(row).toBeVisible();

  // Without the mark the PC refuses the cashier's PIN; the owner's always works.
  const refused = await verify(pin);
  expect([refused.status, reason(refused.body)]).toEqual([403, 'pcService']);
  expect((await verify(OWNER_PIN)).status).toBe(200);
  const wrong = await verify('86420975');
  expect([wrong.status, reason(wrong.body)]).toEqual([401, 'invalidPin']);

  await row.getByRole('switch', { name: 'Нет' }).click();
  await expect(row.getByRole('switch', { name: 'Разрешён' })).toBeVisible();
  const allowed = await verify(pin);
  expect(allowed.status).toBe(200);
  expect(allowed.body).toMatchObject({ name, role: 'cashier' });

  const owner = auth(await tokenFor(request, OWNER_PIN));
  const journal = (await (await request.get(`${API}/admin/control?days=1`, { headers: owner })).json()) as {
    log: { action: string; detail: string; staffName: string }[];
  };
  expect(
    journal.log.some((e) => e.action === 'pcCommand' && e.staffName === name && e.detail.endsWith('serviceSignIn')),
  ).toBe(true);
});

test('the owner sees the ClubShell release and the PCs behind it, turns on automatic updates and updates the PCs', async ({
  page,
}) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/updates');
  await expect(page.getByRole('heading', { name: 'Обновления ClubShell' })).toBeVisible();
  const auto = page.getByRole('switch', {
    name: 'Обновлять автоматически ночью (04:00–07:00), когда за ПК никого нет',
  });
  await expect(auto).toHaveAttribute('aria-checked', 'false');
  await auto.click();
  await expect(page.getByText('Автообновление включено', { exact: false })).toBeVisible();
  await expect(auto).toHaveAttribute('aria-checked', 'true');
  await auto.click();
  await expect(auto).toHaveAttribute('aria-checked', 'false');

  // D-122: «Автоочистка» is on by default; off and back on, the switch follows the server.
  const cleanup = page.getByRole('switch', { name: 'Автоочистка' });
  await expect(cleanup).toHaveAttribute('aria-checked', 'true');
  await cleanup.click();
  await expect(page.getByText('Автоочистка выключена', { exact: false })).toBeVisible();
  await expect(cleanup).toHaveAttribute('aria-checked', 'false');
  await cleanup.click();
  await expect(page.getByText('Автоочистка включена', { exact: false })).toBeVisible();
  await expect(cleanup).toHaveAttribute('aria-checked', 'true');
  await expect(auto).toHaveAttribute('aria-checked', 'false');

  if (REAL) {
    // The e2e server has no publisher token: nothing published.
    await expect(
      page.getByText('На сервер ещё не опубликован ни один выпуск ClubShell', { exact: false }),
    ).toBeVisible();
    return;
  }

  // The mock's demo release is newer than its PCs; none is connected over the socket, so nothing is sent.
  await expect(page.getByText('ClubShell 1.5.0')).toBeVisible();
  await expect(page.getByText('нужно обновить:', { exact: false })).toBeVisible();
  await page.getByRole('button', { name: 'Обновить все ПК' }).click();
  await expect(page.getByText('ПК офлайн — не отправлено', { exact: false })).toBeVisible();
});

test('a cashier cannot read or start ClubShell updates', async ({ request }) => {
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  expect((await request.get(`${API}/admin/updates`, { headers: cashier })).status()).toBe(403);
  expect((await request.post(`${API}/admin/updates/apply`, { headers: cashier, data: {} })).status()).toBe(403);
});

test("the owner writes a guest's debt off without money: the drawer stays and the cashier's X does not count it (D-101)", async ({
  page,
  request,
}) => {
  const pc = await registerAgent(request, 'writeoff');
  await signIn(page, OWNER_PIN);
  const name = `E2E Списание ${Date.now()}`;
  await page.locator(`#seat-${pc.pcId}`).click();
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
  await page.getByRole('group', { name: 'Кто садится' }).getByRole('button', { name: 'Гость' }).click();
  await page.getByLabel('Имя').fill(name);
  await page.getByRole('group', { name: 'Оплата' }).getByRole('button', { name: 'Постоплата' }).click();
  await page.getByRole('button', { name: 'Посадить · постоплата' }).click();
  await expect(page.getByText('Сеанс открыт · постоплата')).toBeVisible();
  await expect.poll(async () => (await seatOf(request, pc.pcId)).session?.cost.amount ?? 0).toBeGreaterThan(0);
  await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const confirm = page.getByRole('dialog', { name: /Завершить сеанс/ });
  await confirm.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();

  const sheet = page.getByRole('dialog', { name: `Долг · ${name}` });
  const before = (await shiftState(request)).x;
  await sheet.getByLabel('Или списать долг (без денег)').fill('тестовый сеанс');
  await sheet.getByRole('button', { name: /^Списать / }).click();
  await sheet.getByRole('button', { name: /^Точно списать/ }).click();
  await expect(sheet.getByRole('status')).toContainText('Долг списан');
  await sheet.getByRole('button', { name: 'Готово' }).click();

  const after = (await shiftState(request)).x;
  expect(after?.topUpByMethod['cash']).toBe(before?.topUpByMethod['cash']);
  // The owner's money operation stays out of the cashier's shift (D-101): X neither counts it nor moves the drawer.
  expect((after as { writeOffs?: number } | null)?.writeOffs ?? 0).toBe(
    (before as { writeOffs?: number } | null)?.writeOffs ?? 0,
  );
  expect((await overview(request)).guestDebts?.some((d) => d.displayName === name) ?? false).toBe(false);
});

// ---------------------------------------------------------------------------------------------------------------------
// Time «по сумме» (D-90) and correcting a desk top-up (D-91)
// ---------------------------------------------------------------------------------------------------------------------

/** `1 ч 40 мин`, as the map says the time an amount buys. */
function hoursMinutes(min: number): string {
  const h = Math.floor(min / 60);
  const m = min % 60;
  return [h > 0 ? `${h} ч` : '', m > 0 || h === 0 ? `${m} мин` : ''].filter(Boolean).join(' ');
}

test('time «по сумме»: the typed amount becomes the minutes it buys, and the seat and the extension sell exactly them (D-90)', async ({
  page,
  request,
}) => {
  const pc = await registerAgent(request, 'amount');
  const client = await newClient(request, 'amount');
  const tariffId = await standardTariff(request);
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const priced = async (amount: number, sessionId?: string): Promise<{ minutes: number; total: { amount: number } }> =>
    (
      await request.post(`${API}/admin/quote`, {
        headers: cashier,
        data: { tariffId, pcId: pc.pcId, minutes: 60, userId: client.id, amount, ...(sessionId ? { sessionId } : {}) },
      })
    ).json();
  const seatWant = await priced(2_000_000);
  expect(seatWant.total.amount).toBeLessThanOrEqual(2_000_000);
  const said = (min: number): RegExp => new RegExp(`^≈ ${hoursMinutes(min)}( ·|$)`);

  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${pc.pcId}`).click();
  await expect(page.getByRole('heading', { name: /Посадить на/ })).toBeVisible();
  await page.getByRole('combobox', { name: 'Кто' }).fill(client.username);
  await page.getByRole('option').filter({ hasText: client.username }).click();
  await page.getByRole('combobox', { name: /^Тариф/ }).selectOption(tariffId);
  await page.getByRole('button', { name: 'По сумме' }).click();
  await page.getByLabel('На какую сумму').fill('20000');
  await expect(page.getByTestId('amount-time')).toHaveText(said(seatWant.minutes));
  // An amount below the shortest purchase is refused before anything is sent.
  await page.getByLabel('На какую сумму').fill('1');
  await expect(page.getByTestId('amount-time')).toContainText('Мало');
  await page.getByLabel('На какую сумму').fill('20000');
  await expect(page.getByTestId('amount-time')).toHaveText(said(seatWant.minutes));
  // Nothing on the new client's balance: the pay box takes the price of those minutes.
  await page.getByRole('button', { name: /^Посадить · Наличные/ }).click();
  await expect(page.getByText(/Сеанс открыт/)).toBeVisible();
  const seated = await seatOf(request, pc.pcId);
  expect(seated.session?.cost.amount).toBe(seatWant.total.amount);
  expect(seated.session?.secondsLeft ?? 0).toBeGreaterThan(seatWant.minutes * 60 - 30);
  expect(seated.session?.secondsLeft ?? 0).toBeLessThanOrEqual(seatWant.minutes * 60);

  // Extend for 5 000 сум: the quote of this session, paid at the desk.
  const extendWant = await priced(500_000, seated.session!.id);
  await page.getByRole('button', { name: 'Продлить', exact: true }).click();
  const extend = page.getByRole('dialog', { name: /^Продлить/ });
  await extend.getByRole('button', { name: 'По сумме' }).click();
  await extend.getByLabel('На какую сумму').fill('5000');
  await expect(extend.getByTestId('amount-time')).toHaveText(said(extendWant.minutes));
  await extend.getByRole('button', { name: /^Продлить · Наличные/ }).click();
  await expect(extend).toHaveCount(0);
  await expect
    .poll(async () => (await seatOf(request, pc.pcId)).session?.cost.amount ?? 0)
    .toBe(seatWant.total.amount + extendWant.total.amount);
  const rows = (await shiftOperations(request, 'sessionExtend')) as (OperationRow & { minutes: number | null })[];
  expect(rows.find((r) => r.sessionId === seated.session!.id)?.minutes).toBe(extendWant.minutes);
  await endAt(request, pc.pcId);
});

test('a wrong desk top-up is corrected from the feed in one step: the difference leaves the drawer, a second cancel and a spent one are refused (D-91)', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const client = await newClient(request, 'fix');
  // 200 000 сум in cash instead of 20 000.
  const wrong = await moneyPost(request, '/admin/wallet/topup', {
    userId: client.id,
    amount: 20_000_000,
    method: 'cash',
  });
  expect(wrong.status(), await wrong.text()).toBe(200);
  const wrongId = ((await wrong.json()) as { transaction: { id: string } }).transaction.id;
  const before = await shiftState(request);

  await signIn(page, CASHIER_PIN);
  const row = page
    .locator('[data-feed="column"]')
    .getByRole('listitem')
    .filter({ hasText: client.displayName })
    .filter({ hasText: 'Пополнение' })
    .first();
  await row.getByRole('button', { name: 'Исправить / отменить…' }).click();
  const sheet = page.getByRole('dialog', { name: 'Исправить пополнение' });
  await sheet.getByLabel('Правильная сумма').fill('20000');
  await expect(sheet).toContainText(/Выдайте 180\s000 сум наличными из кассы/);
  await sheet.getByRole('button', { name: 'Исправить', exact: true }).click();
  await expect(sheet.getByRole('status')).toContainText('Исправлено');
  await sheet.getByRole('button', { name: 'Готово' }).click();
  await expect(
    page
      .locator('[data-feed="column"]')
      .getByRole('listitem')
      .filter({ hasText: client.displayName })
      .filter({ hasText: 'отменено' }),
  ).toHaveCount(1);

  const after = await shiftState(request);
  expect((before.expectedCash ?? 0) - (after.expectedCash ?? 0)).toBe(18_000_000);
  const counts = (s: typeof after): number => (s.x as { topUpCancelCount?: number } | null)?.topUpCancelCount ?? 0;
  expect(counts(after) - counts(before)).toBe(1);
  const cancels = await shiftOperations(request, 'topUpCancel');
  expect(cancels.find((r) => r.client?.id === client.id)?.drawer).toBe(-20_000_000);
  const again = await moneyPost(request, '/admin/wallet/topup/cancel', {
    transactionId: wrongId,
    reasonCode: 'wrongAmount',
  });
  expect(again.status()).toBe(409);
  expect(await reasonOf(again)).toBe('alreadyCancelled');

  // Money already spent at the bar is not taken back.
  const spent = await newClient(request, 'spent');
  const topUp = await moneyPost(request, '/admin/wallet/topup', {
    userId: spent.id,
    amount: 1_000_000,
    method: 'card',
  });
  const topUpId = ((await topUp.json()) as { transaction: { id: string } }).transaction.id;
  const item = await newProduct(request, 'spent', { price: 600_000, stockQty: null });
  const sale = await barSale(request, [{ product: item, qty: 1 }], { method: 'balance', userId: spent.id });
  expect(sale.status(), await sale.text()).toBe(201);
  const refused = await moneyPost(request, '/admin/wallet/topup/cancel', {
    transactionId: topUpId,
    reasonCode: 'wrongClient',
  });
  expect(refused.status()).toBe(409);
  expect(await reasonOf(refused)).toBe('topUpSpent');
});

test('the «Закрытие смены» row opens the full report of the closed shift: drawer, methods, top-ups with bonus, refunds, bar (D-116)', async ({
  page,
  request,
}) => {
  test.setTimeout(60_000);
  await closeShift(request);
  const cashier = auth(await tokenFor(request, CASHIER_PIN));
  const opened = await request.post(`${API}/admin/shift/open`, { headers: cashier, data: { openingCash: 10_000_000 } });
  expect(opened.ok(), await opened.text()).toBeTruthy();
  const alice = await newClient(request, 'rep-a');
  const bob = await newClient(request, 'rep-b');
  // 600 000 сум in cash to Alice (a tier bonus on it), 30 000 by Payme to Bob taken back as the wrong client.
  const top = await moneyPost(request, '/admin/wallet/topup', { userId: alice.id, amount: 60_000_000, method: 'cash' });
  expect(top.ok(), await top.text()).toBeTruthy();
  const bonus = ((await top.json()) as { bonus: { amount: number } }).bonus.amount;
  const wrong = await moneyPost(request, '/admin/wallet/topup', { userId: bob.id, amount: 3_000_000, method: 'payme' });
  expect(wrong.ok(), await wrong.text()).toBeTruthy();
  const wrongId = ((await wrong.json()) as { transaction: { id: string } }).transaction.id;
  const cancel = await moneyPost(request, '/admin/wallet/topup/cancel', {
    transactionId: wrongId,
    reasonCode: 'wrongClient',
  });
  expect(cancel.ok(), await cancel.text()).toBeTruthy();
  // The bar: two of a drink for cash; one chocolate by card, voided.
  const drink = await newProduct(request, 'rep-drink', { price: 1_500_000, stockQty: null });
  const sweet = await newProduct(request, 'rep-sweet', { price: 800_000, stockQty: null });
  expect((await barSale(request, [{ product: drink, qty: 2 }])).status()).toBe(201);
  const card = await barSale(request, [{ product: sweet, qty: 1 }], { method: 'card' });
  expect(card.status(), await card.text()).toBe(201);
  const saleId = ((await card.json()) as { sale: { id: string } }).sale.id;
  const voided = await moneyPost(request, `/admin/shop/sales/${saleId}/void`, { reasonCode: 'returned' });
  expect(voided.ok(), await voided.text()).toBeTruthy();
  // 100 000 + 600 000 + 30 000 bar cash = 730 000 сум expected; the cashier counts 729 000.
  const state = await shiftState(request);
  expect(state.expectedCash).toBe(73_000_000);

  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  await nav(page).getByRole('button', { name: 'Смена', exact: true }).click();
  await page.getByLabel('Посчитано в кассе').fill('729000');
  await page.getByRole('button', { name: 'Закрыть смену' }).click();
  await page.getByRole('button', { name: /^Закрыть с расхождением −1\s000/ }).click();
  await expect(page.getByText('Смена закрыта')).toBeVisible();

  // The closed shift's feed, «Касса»: the closing row opens the report.
  const feedSection = page.locator('section').filter({ has: page.getByRole('heading', { name: 'Операции смены' }) });
  await feedSection.getByRole('button', { name: 'Касса', exact: true }).click();
  await feedSection.locator('[data-report-row]').filter({ hasText: 'Закрытие смены' }).click();
  const report = page.getByRole('dialog', { name: /^Отчёт смены № / });
  await expect(report).toBeVisible();

  const drawer = report.getByRole('group', { name: 'Касса' });
  await expect(drawer.getByRole('group', { name: 'На начало смены' })).toContainText(/100\s000/);
  await expect(drawer.getByRole('group', { name: '+ наличные пополнения' })).toContainText(/600\s000/);
  await expect(drawer.getByRole('group', { name: '+ наличные продажи бара' })).toContainText(/30\s000/);
  await expect(drawer.getByRole('group', { name: 'Ожидалось в кассе' })).toContainText(/730\s000/);
  await expect(drawer.getByRole('group', { name: 'Посчитано' })).toContainText(/729\s000/);
  const diff = drawer.getByRole('group', { name: 'Расхождение' });
  await expect(diff).toContainText(/−1\s000/);
  await expect(diff).toContainText('недостача');
  await expect(diff.locator('.num-dot')).toHaveClass(/text-warning/);

  // By method: the cash top-up and the bar's cash; Payme nets out to 0, the card sale voided.
  const methods = report.getByRole('table', { name: 'Деньги по способам оплаты' });
  await expect(methods.getByRole('row', { name: 'Наличные' })).toContainText(/600\s000\s*30\s000\s*630\s000/);
  await expect(methods.getByRole('row', { name: 'Payme' })).toHaveText(/^Payme\s*0\s*0\s*0$/);

  // Top-ups: who, how much, the bonus; the cancelled one marked; the refund with its reason.
  const topUps = report.getByRole('list', { name: 'Пополнения' });
  const aliceRow = topUps.getByRole('listitem').filter({ hasText: alice.displayName });
  await expect(aliceRow).toContainText(alice.username);
  await expect(aliceRow).toContainText(/600\s000/);
  await expect(aliceRow).toContainText('Наличные');
  if (bonus > 0) await expect(aliceRow).toContainText(wholeSum(bonus));
  await expect(topUps.getByRole('listitem').filter({ hasText: bob.displayName })).toContainText('отменено');
  const refunds = report.getByRole('list', { name: 'Возвраты и отмены' });
  await expect(refunds.getByRole('listitem').filter({ hasText: 'Отмена пополнения' })).toContainText('Не тот клиент');
  await expect(refunds.getByRole('listitem').filter({ hasText: 'Аннулирование бара' })).toContainText(sweet.title);

  // The bar's goods: the drink sold, the voided chocolate not.
  const goods = report.getByRole('table', { name: 'Проданные товары' });
  await expect(goods.getByRole('row', { name: drink.title })).toContainText(/2\s*30\s000/);
  await expect(goods.getByRole('row', { name: sweet.title })).toHaveCount(0);

  // Every operation of the shift, in full; a tap unfolds a row.
  const all = report.getByRole('list', { name: 'Все операции' });
  await expect(all.getByRole('listitem').first()).toContainText('Открытие смены');
  await expect(all.getByRole('listitem').last()).toContainText('Закрытие смены');
  await all.getByRole('listitem').filter({ hasText: 'Отмена пополнения' }).getByRole('button').first().click();
  await expect(report.locator('[data-row-details]')).toContainText('Не тот клиент');

  // The same figures from the server, and the Z slip from the report.
  const history = (await (await request.get(`${API}/admin/shift`, { headers: cashier })).json()) as {
    history: { id: string }[];
  };
  const r = (await (
    await request.get(`${API}/admin/shift/${history.history[0]!.id}/report`, { headers: cashier })
  ).json()) as {
    difference: number;
    topUps: { amount: number; bonus: number; cancelled: boolean }[];
    bar: { items: { title: string; qty: number; total: number }[] };
  };
  expect(r.difference).toBe(-100_000);
  expect(r.topUps.map((x) => [x.amount, x.bonus, x.cancelled])).toEqual([
    [60_000_000, bonus, false],
    [3_000_000, 0, true],
  ]);
  expect(r.bar.items).toEqual([{ title: drink.title, qty: 2, total: 3_000_000 }]);
  await report.getByRole('button', { name: 'Печать Z' }).click();
  await expect.poll(() => printed(page)).toContain('Z-отчёт');
});

/** Lets the server do the first POST of `path` and loses its answer; the keys and bodies of every one sent. */
async function loseFirstAnswer(page: Page, path: string): Promise<{ key: string; body: unknown }[]> {
  const sent: { key: string; body: unknown }[] = [];
  await page.route(`**${path}`, async (route) => {
    if (route.request().method() !== 'POST') return route.continue();
    sent.push({ key: route.request().headers()['idempotency-key'] ?? '', body: route.request().postDataJSON() });
    if (sent.length > 1) return route.continue();
    await route.fetch();
    return route.abort('failed');
  });
  return sent;
}

/** The next poll of the map after now has been drawn. */
async function mapPolled(page: Page): Promise<void> {
  for (let i = 0; i < 2; i += 1) await page.waitForResponse((r) => r.url().endsWith('/admin/overview') && r.ok());
}

test('an extension whose answer was lost is repeated as it was, though the balance changed meanwhile (D-46)', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'lost-extend');
  await heartbeat(request, pc);
  const client = await newClient(request, 'lost-extend');
  const sessionId = await seatMember(request, pc, client.id);
  const hour = (await seatOf(request, pc.pcId)).session!.cost.amount;
  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${pc.pcId}`).click();
  const dialog = page.getByRole('dialog', { name: /^Продлить/ });
  const open = async (): Promise<void> => {
    await page.getByRole('button', { name: 'Продлить', exact: true }).click();
    await expect(dialog.getByRole('button', { name: /^\+1 ч/ })).toContainText('сум');
  };

  // Paid in cash with an hour more than needed: the lost answer leaves the balance able to pay the hour by itself.
  let sent = await loseFirstAnswer(page, '/admin/sessions/extend');
  await open();
  await dialog.getByLabel('Сумма', { exact: true }).fill(String((hour * 2) / 100));
  await dialog.getByRole('button', { name: /^Продлить · Наличные/ }).click();
  await expect(dialog.getByRole('alert')).toContainText('Ответ сервера не пришёл');
  await mapPolled(page);
  await expect(dialog.getByRole('button', { name: /^Продлить на/ })).toHaveCount(0);
  await expect(dialog.getByRole('button', { name: /^\+1 ч/ })).toBeDisabled();
  await dialog.getByRole('button', { name: /^Повторить/ }).click();
  await expect(dialog).toHaveCount(0);
  expect(sent).toHaveLength(2);
  expect(sent[1]).toEqual(sent[0]);
  expect(sent[0]?.body).toMatchObject({ pcId: pc.pcId, sessionId });
  let seat = await seatOf(request, pc.pcId);
  expect([seat.session?.cost.amount, seat.user?.balance.amount]).toEqual([hour * 2, hour]);

  // From the balance, which that hour empties: the pay box must not take its place and ask for the hour again.
  await page.unroute('**/admin/sessions/extend');
  sent = await loseFirstAnswer(page, '/admin/sessions/extend');
  await mapPolled(page);
  await open();
  const extend = dialog.getByRole('button', { name: /^Продлить на/ });
  await extend.click();
  await expect(dialog.getByText(/Ответ сервера не пришёл/)).toBeVisible();
  await mapPolled(page);
  await expect(dialog.getByRole('button', { name: /^\+1 ч/ })).toBeDisabled();
  await extend.click();
  await expect(dialog).toHaveCount(0);
  expect(sent).toHaveLength(2);
  expect(sent[1]).toEqual(sent[0]);
  seat = await seatOf(request, pc.pcId);
  expect([seat.session?.cost.amount, seat.user?.balance.amount]).toEqual([hour * 3, 0]);
  await endAt(request, pc.pcId);
});

test('a guest seat whose answer was lost is only repeated: the choices are off until the server answers', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'lost-seat');
  await heartbeat(request, pc);
  await signIn(page, CASHIER_PIN);
  await page.locator(`#seat-${pc.pcId}`).click();
  await page
    .getByRole('radio', { name: 'Гость' })
    .or(page.getByRole('button', { name: 'Гость', exact: true }))
    .click();
  // The request never reaches the server.
  const keys: string[] = [];
  await page.route('**/admin/sessions/guest', async (route) => {
    keys.push(route.request().headers()['idempotency-key'] ?? '');
    return keys.length > 1 ? route.continue() : route.abort('failed');
  });
  await page.getByRole('button', { name: /^Посадить гостя · Наличные/ }).click();
  await expect(page.getByRole('button', { name: /^Повторить/ })).toBeVisible();
  await expect(page.getByRole('button', { name: '30 мин', exact: true })).toBeDisabled();
  await page.getByRole('button', { name: /^Повторить/ }).click();
  await expect(page.getByText(/Сеанс открыт/)).toBeVisible();
  expect(keys[1]).toBe(keys[0]);
  await endAt(request, pc.pcId);
});

test('ending names the session the cashier saw: the next player on that PC keeps playing', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const pcs = [await registerAgent(request, 'end-a'), await registerAgent(request, 'end-b')];
  const seatNew = async (): Promise<string[]> => {
    const ids: string[] = [];
    for (const pc of pcs) ids.push(await seatMember(request, pc, (await newClient(request, 'end')).id));
    return ids;
  };
  for (const pc of pcs) await heartbeat(request, pc);
  await seatNew();
  await signIn(page, CASHIER_PIN);

  // One PC: its session ends and another player sits down while the question is on the screen, before the next poll.
  const [a] = pcs;
  await page.locator(`#seat-${a!.pcId}`).click();
  await page.getByRole('button', { name: 'Завершить сеанс', exact: true }).click();
  const ask = page.getByRole('dialog', { name: /^Завершить сеанс/ });
  await expect(ask).toBeVisible();
  await page.route('**/admin/overview', (route) => route.abort('failed'));
  for (const pc of pcs) await endAt(request, pc.pcId);
  let next = await seatNew();
  await ask.getByRole('button', { name: 'Завершить сеанс' }).click();
  await expect(page.getByText('Сеанс уже завершён — карта обновлена')).toBeVisible();
  expect((await seatOf(request, a!.pcId)).session?.id).toBe(next[0]);
  await page.unroute('**/admin/overview');
  await mapPolled(page);

  // Several PCs: the same between the list and «Завершить».
  await page.keyboard.press('Escape');
  for (const pc of pcs) await page.locator(`#seat-${pc.pcId}`).click({ modifiers: ['Control'] });
  await page.getByRole('button', { name: /^Завершить сеансы/ }).click();
  for (const pc of pcs) await endAt(request, pc.pcId);
  next = await seatNew();
  await page.getByRole('region', { name: 'Подтверждение' }).getByRole('button', { name: 'Завершить' }).click();
  const rows = page.getByRole('list', { name: 'Сеансы по ПК' });
  for (const [i, pc] of pcs.entries()) {
    await expect(rows.locator(`[data-pc-result="${pc.pcId}"]`)).toContainText('Сеанс уже завершён');
    expect((await seatOf(request, pc.pcId)).session?.id).toBe(next[i]);
    await endAt(request, pc.pcId);
  }
});

test('a page that does not load says so and leaves the rest of the console; a stale one reloads unless money is pending', async ({
  page,
}) => {
  await page.route(/\/pages\/ClientsPage\.tsx/, (route) => route.abort('failed'));
  await signIn(page, CASHIER_PIN);
  await nav(page).getByRole('button', { name: 'Клиенты' }).click();
  await expect(page.getByText('Страница не открылась')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Обновить страницу' })).toBeVisible();
  await nav(page).getByRole('button', { name: 'Карта' }).click();
  await expect(page.getByRole('button', { name: 'По зонам' })).toBeVisible();

  // What Vite's build raises for a chunk the server no longer has.
  const stale = (): Promise<unknown> =>
    page.evaluate(() => {
      (window as unknown as { __same: boolean }).__same = true;
      window.dispatchEvent(new Event('vite:preloadError'));
    });
  const same = (): Promise<boolean> =>
    page.evaluate(() => Boolean((window as unknown as { __same?: boolean }).__same)).catch(() => true);
  await loseFirstAnswer(page, '/admin/shift/cash');
  await page.getByRole('button', { name: 'Внесение и изъятие' }).click();
  await page.getByRole('menuitem', { name: 'Внесение' }).click();
  const sheet = page.getByRole('dialog', { name: 'Внесение' });
  await sheet.getByLabel('Сумма').fill('1000');
  await sheet.getByRole('button', { name: 'Размен' }).click();
  await sheet.getByRole('button', { name: 'Внести' }).click();
  await expect(sheet.getByText(/Ответ сервера не пришёл/)).toBeVisible();
  await stale();
  await page.waitForTimeout(500);
  expect(await same()).toBe(true);
  await sheet.getByRole('button', { name: /^Повторить/ }).click();
  await expect(sheet.getByRole('status')).toContainText('Внесено');
  await stale();
  await expect.poll(same).toBe(false);
});

test('a server that does not answer at start does not sign the console out', async ({ page }) => {
  await signIn(page, CASHIER_PIN);
  await expect(page.getByRole('button', { name: 'По зонам' })).toBeVisible();
  await page.route('**/admin/me', (route) => route.abort('failed'));
  await page.reload();
  await expect(page.getByText('Нет связи', { exact: true })).toBeVisible();
  await page.unroute('**/admin/me');
  await page.getByRole('button', { name: 'Повторить' }).click();
  await expect(page.getByRole('button', { name: 'По зонам' })).toBeVisible();

  // A token the server refuses does.
  await page.evaluate(() => localStorage.setItem('clubshell.admin.token', 'revoked'));
  await page.reload();
  await expect(page.getByText('Введите PIN')).toBeVisible();
});

test('on a slow link the map asks once at a time, and an old answer never replaces a newer one', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const pc = await registerAgent(request, 'slow');
  await heartbeat(request, pc);
  await signIn(page, CASHIER_PIN);
  const seat = page.locator(`#seat-${pc.pcId}`);
  await expect(seat).toBeVisible();

  // The first polls (the map's and the header's) hang; those of an action do not.
  const held: (() => void)[] = [];
  let asked = 0;
  const freed = JSON.stringify(
    await (await request.get(`${API}/admin/overview`, { headers: auth(await tokenFor(request, CASHIER_PIN)) })).json(),
  );
  let hold = true;
  await page.route('**/admin/overview', async (route) => {
    asked += 1;
    if (!hold) return route.continue();
    await new Promise<void>((resolve) => held.push(resolve));
    return route.fulfill({ contentType: 'application/json', body: freed }).catch(() => undefined);
  });
  await page.waitForTimeout(6500);
  expect(asked).toBeLessThanOrEqual(2);

  hold = false;
  await seat.click();
  await page
    .getByRole('radio', { name: 'Гость' })
    .or(page.getByRole('button', { name: 'Гость', exact: true }))
    .click();
  await page.getByRole('button', { name: /^Посадить гостя · Наличные/ }).click();
  await expect(page.getByRole('button', { name: 'Завершить сеанс', exact: true })).toBeVisible();
  // The hung answers, from before the seat, arrive now: the PC stays taken.
  hold = true;
  held.splice(0).forEach((go) => go());
  await page.waitForTimeout(700);
  await expect(page.getByRole('button', { name: 'Завершить сеанс', exact: true })).toBeVisible();
  await page.unroute('**/admin/overview');
  held.splice(0).forEach((go) => go());
  await endAt(request, pc.pcId);
});

test('a bar sale answered after the page was left ends there: a fresh cart, no second sale under its number', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  const item = await newProduct(request, 'left', { stockQty: 5 });
  await signIn(page, CASHIER_PIN);
  await page.goto('/#/bar');
  const cart = cartOf(page);
  const tile = goods(page).getByRole('button', { name: new RegExp(`^${item.title}`) });
  let answer = (): void => undefined;
  let sales = 0;
  await page.route('**/admin/shop/sales', async (route) => {
    if (route.request().method() !== 'POST') return route.continue();
    sales += 1;
    const response = await route.fetch();
    if (sales === 1) await new Promise<void>((resolve) => (answer = resolve));
    // The second answer is lost.
    return sales === 2 ? route.abort('failed') : route.fulfill({ response });
  });
  const leave = async (): Promise<void> => {
    await nav(page).getByRole('button', { name: 'Карта', exact: true }).click();
    await expect(page.getByRole('button', { name: 'По зонам' })).toBeVisible();
  };
  const back = (): Promise<void> => nav(page).getByRole('button', { name: 'Бар', exact: true }).click();

  await tile.click();
  await cart.getByRole('button', { name: /^Продать · Наличные/ }).click();
  await expect.poll(() => sales).toBe(1);
  await leave();
  await back();
  // Still on its way: the cart is as sent and cannot be paid again.
  await expect(cart.getByText('Эта продажа уже отправлена')).toBeVisible();
  await expect(cart.getByRole('button', { name: /^Продать · Наличные/ })).toBeDisabled();
  await leave();
  answer();
  await page.waitForTimeout(300);
  await back();
  await expect(cart.getByText(/^Продано/)).toBeVisible();
  await expect(cart.locator(`[data-line="${item.id}"]`)).toHaveCount(0);

  // The next sale, whose answer is lost after leaving, waits frozen and is booked once.
  await tile.click();
  await tile.click();
  await cart.getByRole('button', { name: /^Продать · Наличные/ }).click();
  await leave();
  await expect.poll(() => sales).toBe(2);
  await page.waitForTimeout(300);
  await back();
  await expect(cart.getByText(/Корзина заморожена/)).toBeVisible();
  await cart.getByRole('button', { name: /^Продать · Наличные/ }).click();
  await expect(cart.getByText(/^Продано/)).toBeVisible();
  expect((await productOf(request, item.id))?.stockQty).toBe(2);
});

test('the result of a PC command stays with its PC when the cashier has moved on to another', async ({
  page,
  request,
}) => {
  const [a, b] = [await registerAgent(request, 'note-a'), await registerAgent(request, 'note-b')];
  await signIn(page, CASHIER_PIN);
  let answer = (): void => undefined;
  let asked = 0;
  await page.route('**/admin/pcs/commands', async (route) => {
    asked += 1;
    await new Promise<void>((resolve) => (answer = resolve));
    return route.abort('failed');
  });
  await page.locator(`#seat-${a.pcId}`).click();
  const wake = page.getByRole('region', { name: 'ПК выключен' }).getByRole('button', { name: 'Включить', exact: true });
  await wake.click();
  await expect.poll(() => asked).toBe(1);
  await page.locator(`#seat-${b.pcId}`).click();
  // The other PC is not busy with it.
  await expect(wake).toBeEnabled();
  answer();
  await page.waitForTimeout(500);
  const failed = page.getByText('Нет связи с сервером клуба');
  await expect(failed).toHaveCount(0);
  await page.locator(`#seat-${a.pcId}`).click();
  await expect(failed).toBeVisible();
});

test('a hall plan being drawn survives a reload of the PCs', async ({ page, request }) => {
  const pc = await registerAgent(request, 'plan-draft');
  const number = (await hallOf(request)).items.find((p) => p.id === pc.pcId)!.number;
  await signIn(page, OWNER_PIN);
  await page.goto('/#/hall');
  const plan = page.getByTestId('hall-plan');
  const section = page.locator('section').filter({ has: page.getByText('План зала', { exact: true }) });
  await section.getByRole('button', { name: '+ Бар / касса' }).click();
  await section.getByLabel('Подпись').fill('Черновик');
  await expect(plan.locator('[data-object="bar"]')).toContainText('Черновик');

  // A move the server refuses: the page takes the PCs from the server again.
  await page.route('**/admin/pcs/layout', (route) => route.abort('failed'));
  const reloaded = page.waitForResponse((r) => r.url().endsWith('/admin/pcs') && r.ok());
  await plan.locator(`button[data-pc="${number}"]`).click();
  await page.keyboard.press('ArrowDown');
  await reloaded;
  await page.waitForTimeout(300);
  await expect(plan.locator('[data-object="bar"]')).toContainText('Черновик');
  await page.unroute('**/admin/pcs/layout');

  await page.getByRole('button', { name: 'Сохранить', exact: true }).last().click();
  await expect(section).toContainText('План зала сохранён');
  await section.getByRole('button', { name: 'Убрать план' }).click();
  await expect(plan.locator('[data-object="bar"]')).toHaveCount(0);
  expect((await hallOf(request)).plan ?? null).toBeNull();
});

test('an X report is not printed without its cash moves when the server does not give them', async ({
  page,
  request,
}) => {
  await ensureShift(request);
  await stubPrint(page);
  await signIn(page, CASHIER_PIN);
  await page.route('**/admin/shift/operations*', (route) => route.abort('failed'));
  const printX = async (): Promise<void> => {
    await page.getByRole('button', { name: 'Внесение и изъятие' }).click();
    await page.getByRole('menuitem', { name: 'Печать X' }).click();
  };
  await printX();
  const menu = page.getByRole('button', { name: 'Внесение и изъятие' }).locator('..');
  await expect(menu.getByText('Нет связи с сервером клуба')).toBeVisible();
  expect(await printed(page)).toBe('');
  await page.unroute('**/admin/shift/operations*');
  await printX();
  await expect.poll(() => printed(page)).toContain('X-отчёт');
});

test('a console on plain http (no crypto.randomUUID) adds a banner', async ({ page }) => {
  await page.addInitScript(() => {
    Object.defineProperty(crypto, 'randomUUID', { value: undefined });
  });
  await signIn(page, OWNER_PIN);
  await page.goto('/#/club');
  const banners = page.locator('section').filter({ has: page.getByRole('heading', { name: 'Баннеры' }) });
  const before = await banners.getByRole('row').count();
  await banners.getByRole('button', { name: 'Добавить баннер' }).click();
  await expect(banners.getByRole('row')).toHaveCount(before > 1 ? before + 1 : 2);
});

test('a picture uploaded while the owner goes on editing keeps those edits', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  await page.goto('/#/interface');
  let answer = (): void => undefined;
  await page.route('**/admin/media*', async (route) => {
    await new Promise<void>((resolve) => (answer = resolve));
    return route.fulfill({
      status: 201,
      contentType: 'application/json',
      body: JSON.stringify({ url: '/media/e2e.png' }),
    });
  });
  const logo = page.getByTestId('picture-logo');
  await logo
    .locator('input[type=file]')
    .setInputFiles({ name: 'logo.png', mimeType: 'image/png', buffer: Buffer.from('png') });
  await expect(logo.getByText('Загрузка…')).toBeVisible();
  const name = page.getByLabel('Название клуба');
  await name.fill('Во время загрузки');
  answer();
  await expect(logo.getByLabel('Или ссылка')).toHaveValue('/media/e2e.png');
  await expect(name).toHaveValue('Во время загрузки');
});

test('a repair ticket the server refuses to move says so', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  // One ticket of our own: only the mock's telemetry simulator opens any, the server's hall is healthy.
  await page.route('**/admin/health', async (route) => {
    const response = await route.fetch();
    const report = (await response.json()) as { pcs: { id: string }[] };
    const now = new Date().toISOString();
    const own = {
      id: '0198a000-0000-7000-8000-00000000e2e0',
      pcId: report.pcs[0]?.id,
      pcName: 'PC-E2E',
      kind: 'gpuHot',
      severity: 'high',
      params: { temp: 91, limit: 85 },
      status: 'open',
      note: '',
      autoMaintenance: false,
      openedAt: now,
      updatedAt: now,
      resolvedAt: null,
    };
    await route.fulfill({ response, json: { ...report, tickets: [own] } });
  });
  await page.route('**/admin/health/tickets/*', (route) => route.abort('failed'));
  await page.goto('/#/health');
  const ticket = page.getByRole('list', { name: 'Заявки на ремонт' }).getByRole('listitem').filter({ hasText: 'E2E' });
  await ticket.getByRole('button', { name: 'Решено' }).click();
  await expect(ticket.getByText(/сервер/i)).toBeVisible();
});

test('a new game whose zones were not saved is not added a second time', async ({ page }) => {
  await signIn(page, OWNER_PIN);
  // The mock server has no routes for adding a game.
  const sent: string[] = [];
  let refuse = true;
  await page.route(/\/admin\/games(\/added(\/zones)?)?$/, (route) => {
    const method = route.request().method();
    if (method === 'GET') return route.continue();
    const path = route.request().url().split('/admin/games')[1];
    sent.push(`${method} ${path}`);
    if (path === '/added/zones') return refuse ? route.abort('failed') : route.fulfill({ json: { zones: ['VIP'] } });
    return route.fulfill({ json: { game: { id: 'added' } } });
  });
  await page.goto('/#/catalog');
  await page.getByRole('button', { name: 'Добавить игру' }).click();
  const editor = page.locator('section').filter({ has: page.getByRole('heading', { name: 'Новая игра' }) });
  await editor.getByLabel('Название').fill('Повтор');
  await editor.getByLabel('Как запускается').selectOption('steam');
  await editor.getByLabel('Номер игры в Steam').fill('730');
  await editor.getByRole('button', { name: 'VIP', exact: true }).click();
  const add = editor.getByRole('button', { name: 'Добавить', exact: true });
  await add.click();
  await expect(editor.getByText('Нет связи с сервером клуба')).toBeVisible();
  refuse = false;
  await add.click();
  await expect(editor).toHaveCount(0);
  expect(sent).toEqual(['POST ', 'PUT /added/zones', 'PUT /added', 'PUT /added/zones']);
});
