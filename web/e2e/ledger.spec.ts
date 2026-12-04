import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Page } from '@playwright/test';

// Runs against the SYNTHETIC demo seed (fixed random seed), not real CI data.

const isPhone = (page: Page) => (page.viewportSize()?.width ?? 1000) < 600;

async function openTest(page: Page, name: string) {
  await page.getByRole('button', { name: new RegExp(name) }).click();
  await expect(page.getByRole('heading', { level: 2, name })).toBeVisible();
}

test('lists seeded tests, most severe first', async ({ page }) => {
  await page.goto('/');
  const names = page.locator('tbody .name');
  await expect(names.first()).toHaveText('writes csv with utc dates');
  await expect(page.locator('tbody tr').first().locator('.pill')).toHaveText('Broken');
  await expect(page.getByRole('button', { name: /^Broken 1$/ })).toBeVisible();
  await expect(page.getByText('synthetic', { exact: false })).toBeVisible();
  await page.screenshot({ path: `test-results/list-${isPhone(page) ? 'phone' : 'desktop'}.png`, fullPage: true });
});

test('verdict chip and search filter the list', async ({ page }) => {
  await page.goto('/');
  await page.getByRole('button', { name: /^Flaky \d+$/ }).click();
  const pills = page.locator('tbody .pill:not([data-verdict=quarantined])');
  await expect(pills.first()).toHaveText('Flaky');
  for (const text of await pills.allTextContents()) expect(text).toBe('Flaky');

  await page.getByRole('button', { name: /^Flaky \d+$/ }).click();
  await page.getByPlaceholder('Search by suite or name').fill('SyncWorker');
  await expect(page.locator('tbody tr')).toHaveCount(3);
});

test('detail groups history by commit and shows failure signatures', async ({ page }) => {
  await page.goto('/');
  await openTest(page, 'reserves stock concurrently');
  await expect(page.locator('.detail .pill').first()).toHaveText('Flaky');
  await expect(page.locator('.detail .pill').first()).toBeVisible();
  await expect(page.locator('.strip .commit.mixed').first()).toBeVisible();
  await expect(page.locator('.strip .cell[data-outcome=retried]').first()).toBeVisible();
  await expect(page.locator('.fingerprints code').first()).toHaveText('deadlock detected on row <n>');
  await page.screenshot({ path: `test-results/detail-${isPhone(page) ? 'phone' : 'desktop'}.png`, fullPage: true });

  if (isPhone(page)) {
    // On a phone the detail replaces the list; Back returns to it.
    await expect(page.locator('table')).toBeHidden();
    await page.getByRole('button', { name: '← All tests' }).click();
    await expect(page.locator('table')).toBeVisible();
  }
});

test('quarantine a flaky test, see it in the skiplist, then release it', async ({ page, request }) => {
  await page.goto('/');
  await openTest(page, 'reserves stock concurrently');

  await page.getByRole('button', { name: 'Quarantine', exact: true }).click();
  await expect(page.getByText('Say why it is being quarantined.')).toBeVisible();

  await page.getByLabel('Reason').fill('Deadlocks under parallel CI load');
  await page.getByLabel('Owner').fill('inventory team');
  await page.getByRole('button', { name: 'Quarantine', exact: true }).click();
  await expect(page.getByText('0 / 10 clean passes since quarantine')).toBeVisible();
  await expect(page.locator('.tabs .badge')).toHaveText('1');

  const skiplist = await (await request.get('http://localhost:5269/api/quarantine/skiplist')).text();
  expect(skiplist).toBe('api.InventoryTests::reserves stock concurrently\n');

  await page.locator('.tabs button').nth(1).click();
  await expect(page.locator('.q-list li')).toHaveCount(1);
  await page.screenshot({ path: `test-results/quarantine-${isPhone(page) ? 'phone' : 'desktop'}.png`, fullPage: true });
  await page.locator('.q-list').getByRole('button', { name: 'Release' }).click();
  await expect(page.getByText('Nothing is quarantined.')).toBeVisible();
});

test('switching branch shows that branch only', async ({ page }) => {
  await page.goto('/');
  await expect(page.locator('tbody tr').first()).toBeVisible();
  await page.getByLabel('Branch').selectOption('feat/bulk-export');
  await expect(page.locator('.chip').filter({ hasText: 'Not enough data' })).toContainText(/\d+/);
  // Six commits on the feature branch: every test has at most a handful of runs.
  const runs = await page.locator('tbody td[data-label=Runs]').allTextContents();
  for (const r of runs) expect(Number(r)).toBeLessThanOrEqual(12);
});

test('no horizontal scroll', async ({ page }) => {
  await page.goto('/');
  await expect(page.locator('tbody tr').first()).toBeVisible();
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow).toBeLessThanOrEqual(0);
  await openTest(page, 'applies coupon after reload');
  const overflow2 = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow2).toBeLessThanOrEqual(0);
});

for (const scheme of ['light', 'dark'] as const) {
  test(`no axe WCAG A/AA violations (${scheme})`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme });
    await page.goto('/');
    await expect(page.locator('tbody tr').first()).toBeVisible();
    const list = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa']).analyze();
    expect(list.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(', ')}`)).toEqual([]);

    await openTest(page, 'reserves stock concurrently');
    const detail = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa']).analyze();
    expect(detail.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(', ')}`)).toEqual([]);
  });
}
