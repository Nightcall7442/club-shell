/**
 * Pay as you go on sign-in (D-115, the owner's decision in 1.0.32), in mock mode: no tariff picker — a member signs in
 * and plays, charged by the minute from the balance (the bonus account first, D-106); signing out ends the session and
 * bills the minutes played. Without money (`?money=none`) the sign-in card says «Пополните баланс на кассе» and a top-up
 * at the desk starts the game by itself. A refused start is shown in the card with the server's own words.
 */
import { readFileSync } from 'node:fs';
import { expect, test, type Locator, type Page } from '@playwright/test';

type Strings = Record<string, unknown>;

const en = (
  (bundle: Strings) =>
  (key: string, vars: Record<string, string> = {}): string => {
    const value = key
      .split('.')
      .reduce<unknown>(
        (node, part) => (typeof node === 'object' && node !== null ? (node as Strings)[part] : undefined),
        bundle,
      );
    if (typeof value !== 'string') throw new Error(`missing i18n key: ${key}`);
    return value.replace(/\{\{\s*(\w+)\s*\}\}/g, (_, name: string) => vars[name] ?? '');
  }
)(JSON.parse(readFileSync(new URL('../../apps/shell/src/i18n/en.json', import.meta.url), 'utf8')) as Strings);

interface MockTx {
  type: string;
  amount: { amount: number };
  description: string;
  ref: string | null;
}

function field(page: Page, label: string): Locator {
  return page.getByLabel(label, { exact: true }).and(page.locator('input'));
}

async function simulate(page: Page, name: string, ...args: unknown[]): Promise<void> {
  await page.waitForFunction(() => Boolean((window as unknown as { __clubshellMock?: unknown }).__clubshellMock));
  await page.evaluate(
    ([fn, rest]) =>
      (
        window as unknown as { __clubshellMock: { simulate: Record<string, (...a: unknown[]) => void> } }
      ).__clubshellMock.simulate[fn as string]?.(...(rest as unknown[])),
    [name, args] as const,
  );
}

/** The lock screen in English, signed in as `demo` with the password form. */
async function signIn(page: Page, query = ''): Promise<void> {
  await page.goto(`/${query ? `?${query}` : ''}#/lock`);
  const english = page.getByRole('button', { name: 'English', exact: true });
  await expect(english).toBeVisible();
  if ((await english.getAttribute('aria-pressed')) !== 'true') await english.click();
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await page.getByRole('tab', { name: en('lock.methodPassword') }).click();
  await field(page, en('lock.username')).fill('demo');
  const secret = field(page, en('lock.password'));
  await secret.fill('1234');
  await secret.press('Enter');
}

const gate = (page: Page): Locator => page.getByTestId('payg-gate');
const meter = (page: Page): Locator => page.getByTestId('payg-meter');

test.describe('pay as you go on sign-in (D-115)', () => {
  test('sign in → home with pay as you go running → sign out → billed for the minutes played', async ({ page }) => {
    await signIn(page);
    // Straight home: no picker, no question.
    await expect(page).toHaveURL(/#\/home$/);
    await expect(page.getByRole('dialog')).toHaveCount(0);
    // The status line: the rate of the PC's zone (Standard, 12 000 an hour) and what the money still covers.
    await expect(meter(page)).toBeVisible();
    await expect(meter(page)).toContainText(en('session.payg.rateLabel'));
    await expect(meter(page)).toContainText(/12[\s  ,.]?000/);
    await expect(meter(page)).toContainText(en('session.payg.coversLabel'));

    // Nine minutes later the player leaves: «Завершить и выйти» is theirs (not the desk's postpaid).
    await simulate(page, 'playedSeconds', 9 * 60);
    await page.getByRole('button', { name: en('session.leave'), exact: true }).click();
    await page
      .getByRole('dialog')
      .getByRole('button', { name: en('session.leaveConfirm') })
      .click();
    await expect(page).toHaveURL(/#\/lock$/);

    // Billed by the minute: 12 000 an hour = 200 a minute, the bonus account first (D-106), then the balance.
    const charges = await page.evaluate(
      () =>
        (window as unknown as { __clubshellMock: { state: { transactions: MockTx[] } } }).__clubshellMock.state
          .transactions,
    );
    const postpaid = charges.filter((t) => t.type === 'charge' && t.description.startsWith('Постоплата'));
    const minutes = Number(/Постоплата (\d+) мин/.exec(postpaid[0]?.description ?? '')?.[1]);
    expect(minutes).toBeGreaterThanOrEqual(10);
    expect(minutes).toBeLessThanOrEqual(11);
    const charged = -postpaid.reduce((a, t) => a + t.amount.amount, 0);
    expect(charged).toBe(minutes * 200 * 100);
    // The lock screen says what the visit cost.
    await expect(page.getByText(en('session.endedTitle'))).toBeVisible();
    await expect(page.getByText(/Charged/)).toBeVisible();
  });

  test('no money → «Top up your balance at the desk» → a top-up starts the game by itself', async ({ page }) => {
    await signIn(page, 'money=none');
    await expect(gate(page).getByRole('heading', { name: en('session.payg.noFundsTitle') })).toBeVisible();
    // In the card itself, never a modal hidden behind something; the way out is there.
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await expect(gate(page).getByRole('button', { name: en('lock.logoutInstead') })).toBeVisible();
    await page.waitForTimeout(1_000);
    await expect(page).toHaveURL(/#\/lock$/);

    await simulate(page, 'counterTopUp', 50_000);
    await expect(page).toHaveURL(/#\/home$/);
    await expect(meter(page)).toBeVisible();
  });

  test('a refused start is shown in the card with the server’s words and can be tried again', async ({ page }) => {
    await page.goto('/#/lock');
    await simulate(page, 'failNext', 'session_start', 'internal', {}, 'Tariff rules not loaded');
    await signIn(page);
    await expect(gate(page).getByRole('heading', { name: en('session.payg.errorTitle') })).toBeVisible();
    await expect(page.getByTestId('payg-error-detail')).toHaveText('internal: Tariff rules not loaded');
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await gate(page)
      .getByRole('button', { name: en('session.payg.retry') })
      .click();
    await expect(page).toHaveURL(/#\/home$/);
  });

  test('without the club server pay as you go waits for it and starts once it is back', async ({ page }) => {
    await signIn(page, 'money=none');
    await expect(gate(page).getByRole('heading', { name: en('session.payg.noFundsTitle') })).toBeVisible();
    await simulate(page, 'connectivity', 'offline');
    await simulate(page, 'counterTopUp', 50_000);
    await expect(gate(page).getByRole('heading', { name: en('session.payg.offlineTitle') })).toBeVisible();
    await expect(page).toHaveURL(/#\/lock$/);

    await simulate(page, 'connectivity', 'online');
    await expect(page).toHaveURL(/#\/home$/);
  });
});
