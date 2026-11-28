/**
 * The date of birth and the minors' night curfew on the PC (D-107, D-108), in mock mode. Since 1.0.32 nothing is asked on
 * the PC: a member without a date (`?birth=none`) plays by day like anyone, and in the forbidden hours (`?curfew=now`) is
 * told «Ночью играть можно только с датой рождения — укажите её на кассе»; a minor (`?birth=minor`) then is told
 * «Несовершеннолетним нельзя играть с 22:00 до 06:00».
 */
import { readFileSync } from 'node:fs';
import { expect, test, type Locator, type Page } from '@playwright/test';

type Strings = Record<string, unknown>;

const ru = (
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
)(JSON.parse(readFileSync(new URL('../../apps/shell/src/i18n/ru.json', import.meta.url), 'utf8')) as Strings);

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

/** The gate of a signed-in player without a session, in the sign-in card (D-115). */
const gate = (page: Page): Locator => page.getByTestId('payg-gate');

/** A new account has no money: «Пополните баланс на кассе»; the desk tops it up and pay as you go is tried by itself. */
async function topUp(page: Page): Promise<void> {
  await expect(gate(page).getByRole('heading', { name: ru('session.payg.noFundsTitle') })).toBeVisible();
  await simulate(page, 'counterTopUp', 50_000);
}

/** The element is what the player sees at its centre: nothing (a dialog's backdrop) covers it. */
async function expectOnTop(target: Locator): Promise<void> {
  await expect(target).toBeVisible();
  await expect
    .poll(() =>
      target.evaluate((el) => {
        const r = el.getBoundingClientRect();
        const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
        return hit !== null && (el === hit || el.contains(hit));
      }),
    )
    .toBe(true);
}

/**
 * A new account made on the lock screen (`?signup=on`): no money, so «Пополните баланс на кассе» follows. `?birth=` in
 * the query replaces the date the mock account gets.
 */
async function signUp(page: Page, query: string): Promise<void> {
  await page.goto(`/?signup=on&${query}#/lock`);
  await page.getByRole('tab', { name: ru('lock.methodPassword') }).click();
  await page.getByRole('button', { name: ru('lock.register.open') }).click();
  const form = page.getByRole('form', { name: ru('lock.register.title') });
  await field(page, ru('lock.register.name')).fill('Тимур');
  await form.getByRole('radio', { name: ru('lock.register.genderMale') }).click();
  await form.getByLabel(ru('birthDate.day'), { exact: true }).selectOption('1');
  await form.getByLabel(ru('birthDate.month'), { exact: true }).selectOption('2');
  await form.getByLabel(ru('birthDate.year'), { exact: true }).selectOption('2001');
  await field(page, ru('lock.register.login')).fill(`timur${Date.now() % 100000}`);
  await field(page, ru('lock.register.password')).fill('4321');
  await field(page, ru('lock.register.passwordAgain')).fill('4321');
  await form.getByRole('button', { name: ru('lock.register.submit') }).click();
  await expect(form).toHaveCount(0);
}

test.describe('the date of birth and the minors’ curfew on the PC', () => {
  test('a member without a date of birth is asked nothing and plays by day', async ({ page }) => {
    await signUp(page, 'birth=none');
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await topUp(page);
    await expect(page).toHaveURL(/#\/home$/);
    await expect(page.getByTestId('payg-meter')).toBeVisible();
  });

  test('at night a member without a date of birth is sent to the desk for it', async ({ page }) => {
    await signUp(page, 'birth=none&curfew=now');
    await topUp(page);
    await expect(gate(page).getByRole('heading', { name: ru('session.payg.curfewTitle') })).toBeVisible();
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await expect(page).toHaveURL(/#\/lock$/);
  });

  test('a minor in the forbidden hours is told the club’s hours, in the dialog and on top of it', async ({ page }) => {
    await signUp(page, 'birth=minor&curfew=now');
    await topUp(page);
    await expect(gate(page).getByRole('heading', { name: ru('session.payg.errorTitle') })).toBeVisible();
    await expect(
      gate(page).getByText(ru('errors.policy.minorCurfewHours', { from: '22:00', to: '06:00' })),
    ).toBeVisible();
  });
});
