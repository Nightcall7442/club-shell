/**
 * Contrast of the Shell's text in every bundled theme (WCAG AA, measured against the pixels under each text: see
 * contrast.ts): the lock screen, the desktop, the wallet and the bar, with and without the club's picture and accent
 * (`?club=demo`: the orange accent and a dark wallpaper, which the light theme has to keep readable), and the HUD
 * over a game. Catches a colour, an opacity or a veil that slips under AA.
 */
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';
import { contrastMisses, report } from './contrast';

const THEMES = ['default', 'light', 'neon'] as const;

function themeFile(name: string): unknown {
  return JSON.parse(readFileSync(new URL(`../../config/themes/${name}.json`, import.meta.url), 'utf8'));
}

async function open(page: Page, url: string, theme: string): Promise<void> {
  await page.goto(url);
  await page.waitForFunction(() => Boolean((window as unknown as { __clubshellMock?: unknown }).__clubshellMock));
  if (theme !== 'default') {
    await page.evaluate(
      ([name, file]) => {
        const mock = (
          window as unknown as {
            __clubshellMock: { state: { settings: { theme: string } }; emit: (e: string, p: unknown) => void };
          }
        ).__clubshellMock;
        mock.state.settings.theme = name as string;
        mock.emit('kiosk://themeChanged', file);
      },
      [theme, themeFile(theme)] as const,
    );
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
  }
}

async function check(page: Page, screen: string): Promise<void> {
  // Pictures fade in and panels slide in: measure what stays on screen, again after a pause if something was mid-way.
  let misses = [] as Awaited<ReturnType<typeof contrastMisses>>;
  for (let attempt = 0; attempt < 3; attempt += 1) {
    await page.waitForTimeout(1_200);
    misses = await contrastMisses(page);
    if (misses.length === 0) break;
  }
  expect(misses, `${screen}:\n${report(misses)}`).toEqual([]);
}

test.use({ reducedMotion: 'reduce' });

for (const theme of THEMES) {
  test(`${theme}: lock, desktop, wallet and bar read at AA`, async ({ page }) => {
    await open(page, '/#/lock', theme);
    await check(page, 'lock');
    await open(page, '/?mock=auth#/home', theme);
    await check(page, 'home');
    for (const route of ['wallet', 'shop']) {
      await page.evaluate((hash) => (location.hash = hash), `#/${route}`);
      await check(page, route);
    }
  });

  test(`${theme}: the club's picture and accent stay readable`, async ({ page }) => {
    await open(page, '/?club=demo&mock=auth#/home', theme);
    await check(page, 'home (club)');
    for (const route of ['wallet', 'shop']) {
      await page.evaluate((hash) => (location.hash = hash), `#/${route}`);
      await check(page, `${route} (club)`);
    }
  });
}

test('the HUD over a game reads at AA in every theme', async ({ page }) => {
  for (const theme of THEMES) {
    await open(page, '/?mock=auth#/overlay', theme);
    await page.evaluate(() => {
      document.body.style.background = 'radial-gradient(circle at 30% 40%, #3b4a3f 0%, #1b2420 45%, #0b0f0d 100%)';
    });
    const dialog = page.getByRole('dialog');
    await expect
      .poll(
        async () => {
          await page.evaluate(() =>
            (window as unknown as { __clubshellMock: { emit: (e: string, p: unknown) => void } }).__clubshellMock.emit(
              'kiosk://overlay',
              { kind: 'hud' },
            ),
          );
          await page.waitForTimeout(250);
          return dialog.isVisible();
        },
        { timeout: 15_000 },
      )
      .toBe(true);
    await check(page, `HUD (${theme})`);
  }
});
