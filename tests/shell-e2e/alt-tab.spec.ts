/**
 * The kiosk's own Alt+Tab list (D-113: `/#/overlay` + `kiosk://overlay { kind: "switcher" }`) against the Vite dev
 * server in mock mode. The keys and the switching are Rust-side (`kiosk::switcher`); here the overlay route is driven
 * through `window.__clubshellMock.emit`, the way Rust shows the list while Alt is held and hides it on release.
 */
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';

type Strings = Record<string, unknown>;

function homeLabel(locale: string): string {
  const url = new URL(`../../apps/shell/src/i18n/${locale}.json`, import.meta.url);
  const bundle = JSON.parse(readFileSync(url, 'utf8')) as { kiosk: Strings };
  return String(bundle.kiosk['switcherHome']);
}

const ICON =
  'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==';

function emit(page: Page, kind: string, payload?: unknown): Promise<void> {
  return page.evaluate(
    ([k, p]) =>
      (window as unknown as { __clubshellMock: { emit: (e: string, p: unknown) => void } }).__clubshellMock.emit(
        'kiosk://overlay',
        { kind: k, payload: p },
      ),
    [kind, payload] as const,
  );
}

function list(selected: number): unknown {
  return {
    items: [
      { title: 'Counter-Strike 2', icon: ICON, shell: false },
      { title: '', icon: null, shell: true },
      { title: 'Discord', icon: null, shell: false },
    ],
    selected,
  };
}

test('Alt+Tab shows the Shell and the programs, follows the selection and hides on release', async ({ page }) => {
  await page.goto('/?mock=auth#/overlay');
  await page.waitForFunction(() => Boolean((window as unknown as { __clubshellMock?: unknown }).__clubshellMock));
  const lang = (await page.locator('html').getAttribute('lang')) ?? 'ru';
  const home = homeLabel(lang);
  const switcher = page.getByRole('listbox');
  // The mock installs before the overlay route subscribes: retry until the list shows.
  await expect
    .poll(
      async () => {
        await emit(page, 'switcher', list(1));
        await page.waitForTimeout(250);
        return switcher.isVisible();
      },
      { timeout: 15_000 },
    )
    .toBe(true);

  const options = switcher.getByRole('option');
  await expect(options).toHaveCount(3);
  await expect(options.nth(0)).toHaveAccessibleName('Counter-Strike 2');
  await expect(options.nth(1)).toHaveAccessibleName(home);
  await expect(options.nth(1)).toHaveAttribute('aria-selected', 'true');
  await expect(options.nth(0).locator('img')).toHaveCount(1);
  // A program without an icon gets its first letter instead.
  await expect(options.nth(2).locator('img')).toHaveCount(0);

  // Another Tab while Alt is held: Rust sends the list again with the next selection.
  await emit(page, 'switcher', list(2));
  await expect(options.nth(2)).toHaveAttribute('aria-selected', 'true');
  await expect(options.nth(1)).toHaveAttribute('aria-selected', 'false');
  await expect(switcher).toContainText('Discord');

  // Alt released (or Esc): the overlay hides.
  await emit(page, 'none');
  await expect(switcher).toBeHidden();
});
