/**
 * D-127: the video card's panel over the Shell. The administrator (PIN) gets «Панель NVIDIA» / «Настройки AMD» for the
 * PC's card and «Сохранить настройки видеокарты как стандарт ПК» on NVIDIA; a player in a session gets the NVIDIA panel
 * in the "Компьютер и настройки" block (its settings come back after a reboot), AMD's only with the owner's second switch.
 * Mock mode: `?gpu=nvidia|amd|none` picks the card, `?gpuPlayers=all` is that second switch, `?gpuPanels=none` finds no
 * panel on the PC; the admin PIN is 0000.
 */
import { expect, test, type Page } from '@playwright/test';

const ADMIN_PIN = '0000';

async function unlockAdmin(page: Page): Promise<void> {
  // The exit hotkey as the Rust layer forwards it.
  const dialog = page.getByRole('dialog', { name: 'Выход из режима киоска' });
  await page.waitForFunction(
    () => 'emit' in ((window as unknown as { __clubshellMock?: object }).__clubshellMock ?? {}),
  );
  // Again until the app listens (it subscribes after its first render).
  await expect(async () => {
    await page.evaluate(() =>
      (
        window as unknown as { __clubshellMock: { emit: (name: string, payload: unknown) => void } }
      ).__clubshellMock.emit('kiosk://hotkey', { name: 'exit', combo: 'Ctrl+Alt+Shift+F12' }),
    );
    await expect(dialog).toBeVisible({ timeout: 500 });
  }).toPass();
  // Before the PIN nothing of the admin menu shows.
  await expect(page.getByRole('button', { name: 'Панель NVIDIA' })).toHaveCount(0);
  await dialog.getByLabel('PIN администратора').fill(ADMIN_PIN);
  await dialog.getByRole('button', { name: 'Разблокировать админа' }).click();
  await expect(page.getByRole('dialog', { name: 'Панель администратора' })).toBeVisible();
}

test('the administrator opens the NVIDIA panel and saves its settings as the PC standard', async ({ page }) => {
  await page.goto('/?gpu=nvidia#/lock');
  await unlockAdmin(page);
  const menu = page.getByRole('dialog', { name: 'Панель администратора' });
  await expect(menu.getByRole('button', { name: 'Настройки AMD' })).toHaveCount(0);

  await menu.getByRole('button', { name: 'Сохранить настройки видеокарты как стандарт ПК' }).click();
  await expect(page.getByText('Настройки видеокарты сохранены как стандарт ПК')).toBeVisible();

  await menu.getByRole('button', { name: 'Панель NVIDIA' }).click();
  await expect(menu).toBeHidden();
});

test('the administrator menu asks for the PIN again after it was closed', async ({ page }) => {
  await page.goto('/?gpu=nvidia#/lock');
  await unlockAdmin(page);
  const menu = page.getByRole('dialog', { name: 'Панель администратора' });
  await menu.getByRole('button', { name: 'Закрыть' }).last().click();
  await expect(menu).toBeHidden();
  // The next person at the PC presses the hotkey: the PIN prompt, not the menu.
  await unlockAdmin(page);
});

test('an AMD PC offers AMD settings, without the standard button', async ({ page }) => {
  await page.goto('/?gpu=amd#/lock');
  await unlockAdmin(page);
  const menu = page.getByRole('dialog', { name: 'Панель администратора' });
  await expect(menu.getByRole('button', { name: 'Настройки AMD' })).toBeVisible();
  await expect(menu.getByRole('button', { name: 'Панель NVIDIA' })).toHaveCount(0);
  await expect(menu.getByRole('button', { name: 'Сохранить настройки видеокарты как стандарт ПК' })).toHaveCount(0);
});

test('a PC without NVIDIA or AMD offers no panel', async ({ page }) => {
  await page.goto('/?gpu=none#/lock');
  await unlockAdmin(page);
  const menu = page.getByRole('dialog', { name: 'Панель администратора' });
  await expect(menu.getByRole('button', { name: 'Перезагрузить' }).first()).toBeVisible();
  await expect(
    menu.getByRole('button', { name: /Панель NVIDIA|Настройки AMD|Сохранить настройки видеокарты/ }),
  ).toHaveCount(0);
});

test('a player in a session opens the NVIDIA panel and is told it rolls back', async ({ page }) => {
  await page.goto('/?mock=auth&gpu=nvidia#/home');
  const gpu = page.getByRole('region', { name: 'Видеокарта' });
  await expect(gpu.getByText('NVIDIA GeForce RTX 4070')).toBeVisible();
  await expect(gpu.getByTestId('gpu-rollback-hint')).toHaveText(
    'Настройки видеокарты вернутся к стандартным клуба после перезагрузки ПК',
  );
  await gpu.getByRole('button', { name: 'Открыть NVIDIA Control Panel' }).click();
  await expect(gpu.getByRole('button', { name: 'Открыть NVIDIA Control Panel' })).toBeEnabled();
});

test("AMD's panel is a player's only with the owner's second switch", async ({ page }) => {
  await page.goto('/?mock=auth&gpu=amd#/home');
  await expect(page.getByRole('region', { name: 'Мышь' })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Видеокарта' })).toHaveCount(0);

  await page.goto('/?mock=auth&gpu=amd&gpuPlayers=all#/home');
  const gpu = page.getByRole('region', { name: 'Видеокарта' });
  await expect(gpu.getByRole('button', { name: 'Открыть AMD Software' })).toBeVisible();
  await expect(gpu.getByTestId('gpu-rollback-hint')).toHaveCount(0);
});

test('an NVIDIA card keeps its button when no panel was found; the click says it is not installed', async ({
  page,
}) => {
  await page.goto('/?mock=auth&gpu=nvidia&gpuPanels=none#/home');
  const gpu = page.getByRole('region', { name: 'Видеокарта' });
  await expect(gpu.getByText('NVIDIA GeForce RTX 4070')).toBeVisible();
  const open = gpu.getByRole('button', { name: 'Открыть NVIDIA Control Panel' });
  await open.click();
  await expect(gpu.getByRole('alert')).toHaveText('Панель NVIDIA не установлена');
  await expect(open).toBeEnabled();
});
