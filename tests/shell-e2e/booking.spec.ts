/** Seat booking (`/booking`): the day chips and what the screen shows for the chosen day. */
import { expect, test } from '@playwright/test';

test('an answer for a day the player has left is not shown under the new one', async ({ page }) => {
  await page.goto('/?mock=auth#/booking');
  const days = page.getByRole('group', { name: 'Выберите дату' }).getByRole('button');
  const cancel = page.getByRole('button', { name: 'Отменить бронь' }).or(page.getByRole('button', { name: 'Отмена' }));
  // The demo player's booking starts in three hours: today, or tomorrow late in the evening.
  await expect(days.first()).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByText(/^Свободно: \d/)).toBeVisible();
  const day = days.nth((await cancel.isVisible()) ? 0 : 1);
  await day.click();
  await expect(cancel).toBeVisible();

  // The mock host's latency is random: the next answer takes about four seconds, the one after it is quick.
  await page.evaluate(() => {
    const w = window as unknown as { __random: () => number };
    w.__random = Math.random;
    Math.random = () => 22;
  });
  await days.nth(3).click();
  await page.waitForTimeout(100);
  await page.evaluate(() => {
    Math.random = (window as unknown as { __random: () => number }).__random;
  });
  await day.click();
  await page.waitForTimeout(5000);
  await expect(day).toHaveAttribute('aria-pressed', 'true');
  await expect(cancel).toBeVisible();
});
