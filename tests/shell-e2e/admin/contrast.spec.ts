/**
 * Contrast of the console's text (WCAG AA, measured against the pixels under each text: see ../contrast.ts) on the
 * desk's and the owner's main pages, on a desktop and on a phone. Opens a shift first so no gate covers the pages.
 */
import { expect, test, type Page } from '@playwright/test';
import { contrastMisses, report } from '../contrast';

const API = process.env['ADMIN_API_URL'] ?? 'http://localhost:8091/api/v1';
const PAGES = ['map', 'bar', 'shift', 'clients', 'health', 'pricing', 'bonuses', 'hall', 'reports', 'updates'];

async function signIn(page: Page): Promise<void> {
  const login = await page.request.post(`${API}/admin/login`, { data: { pin: '0000' } });
  const { token } = (await login.json()) as { token: string };
  const headers = { Authorization: `Bearer ${token}` };
  const state = (await (await page.request.get(`${API}/admin/shift`, { headers })).json()) as { shift: unknown };
  if (!state.shift) await page.request.post(`${API}/admin/shift/open`, { headers, data: { openingCash: 0 } });
  await page.goto('/');
  await page.evaluate(() => localStorage.clear());
  await page.reload();
  await expect(page.getByText('Введите PIN')).toBeVisible();
  for (const d of '0000') await page.keyboard.press(d);
  await page.keyboard.press('Enter');
}

test.use({ reducedMotion: 'reduce' });

for (const [width, height] of [
  [1440, 900],
  [390, 844],
] as const) {
  test(`the console's pages read at AA at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height });
    await signIn(page);
    for (const id of PAGES) {
      await page.evaluate((hash) => (location.hash = hash), `#/${id}`);
      // Measure what stays on screen, again after a pause if a panel was still sliding in.
      let misses = [] as Awaited<ReturnType<typeof contrastMisses>>;
      for (let attempt = 0; attempt < 3; attempt += 1) {
        await page.waitForTimeout(1_200);
        misses = await contrastMisses(page);
        if (misses.length === 0) break;
      }
      expect(misses, `${id}:\n${report(misses)}`).toEqual([]);
    }
  });
}
