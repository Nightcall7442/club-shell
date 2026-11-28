/**
 * D-114: what a member sets up in the Shell is waiting for them at their next sign-in — theme, language-independent
 * sound, the mouse — and the Shell says when it reached their account («Настройки сохранены»). The PC's own come back
 * for the next player in between. In mock mode the mock agent keeps each account's preferences as the server does (in
 * memory, so the test moves inside the app instead of reloading it); the native mouse is the mock's `pc_mouse_*`, put
 * back to the club's at sign-out like the Shell's native side does. `?mock=auth` signs in `demo` / `1234`.
 */
import { expect, test, type Page } from '@playwright/test';

interface MockState {
  settings: { theme: string; accountPrefs?: boolean; mouse?: { speed: number } | null };
  prefsSaves: { prefs: { theme?: string; mouse?: { speed: number } | null } }[];
}

function mockState(page: Page): Promise<MockState> {
  return page.evaluate(() => (window as unknown as { __clubshellMock: { state: MockState } }).__clubshellMock.state);
}

async function signOut(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'Завершить и выйти', exact: true }).click();
  await page
    .getByRole('dialog', { name: 'Завершить игру и выйти?' })
    .getByRole('button', { name: 'Завершить и выйти' })
    .click();
  await expect(page).toHaveURL(/#\/lock$/);
}

async function signIn(page: Page): Promise<void> {
  await page.getByRole('tab', { name: 'Пароль' }).click();
  await page.getByLabel('Логин', { exact: true }).and(page.locator('input')).fill('demo');
  const password = page.getByLabel('Пароль', { exact: true }).and(page.locator('input'));
  await password.fill('1234');
  await password.press('Enter');
  await expect(page).toHaveURL(/#\/home$/);
}

test('the theme and the mouse a member set come back at their next sign-in, the club’s in between', async ({
  page,
}) => {
  await page.goto('/?mock=auth#/home');
  const html = page.locator('html');
  const mouse = page.getByRole('region', { name: 'Мышь' });
  const speed = mouse.getByRole('slider', { name: 'Скорость указателя' });
  await expect(speed).toHaveValue('10');
  await expect(mouse.getByText(/Сохраняется в вашем аккаунте/)).toBeVisible();

  await page.getByRole('button', { name: /Неоновая ночь/ }).click();
  await mouse.getByRole('button', { name: 'Увеличить: Скорость указателя' }).click();
  await mouse.getByRole('button', { name: 'Увеличить: Скорость указателя' }).click();
  await expect(speed).toHaveValue('12');
  await expect.poll(async () => (await mockState(page)).prefsSaves.at(-1)?.prefs.mouse?.speed).toBe(12);
  expect((await mockState(page)).prefsSaves.at(-1)?.prefs.theme).toBe('neon');
  // The Agent said the save went through: the theme card shows it.
  await expect(page.getByRole('status').filter({ hasText: 'Настройки сохранены в аккаунте' })).toBeVisible();

  await signOut(page);
  await expect(html).toHaveAttribute('data-theme', 'default');
  expect((await mockState(page)).settings.accountPrefs).toBe(false);

  await signIn(page);
  await expect(html).toHaveAttribute('data-theme', 'neon');
  // The member's pointer speed is applied on this PC again (pc_mouse_set from their account).
  await expect(
    page.getByRole('region', { name: 'Мышь' }).getByRole('slider', { name: 'Скорость указателя' }),
  ).toHaveValue('12');
});

test('a game’s settings say when they are saved to the account, and when they could not be', async ({ page }) => {
  await page.goto('/?mock=auth#/home');
  const emit = (state: string): Promise<void> =>
    page.evaluate(
      (s) =>
        (
          window as unknown as { __clubshellMock: { emit: (name: string, payload: unknown) => void } }
        ).__clubshellMock.emit('agent://sync.status', {
          kind: 'gameSettings',
          state: s,
          at: new Date().toISOString(),
          gameId: '00000000-0000-4000-8000-0000000000aa',
          title: 'Counter-Strike 2',
        }),
      state,
    );

  // The Shell listens once Home is up.
  await expect(page.getByRole('region', { name: 'Мышь' })).toBeVisible();
  await emit('saved');
  await expect(page.getByText('Настройки Counter-Strike 2 сохранены')).toBeVisible();
  await emit('failed');
  await expect(page.getByText('Настройки Counter-Strike 2 пока не сохранены')).toBeVisible();
  await expect(page.getByText(/уйдут в аккаунт, как только появится связь/)).toBeVisible();
});
