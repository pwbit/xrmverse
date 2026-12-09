// Screenshots of the manuals (docs/manuals/*/images). Needs the server (eng/manuals/server.sh up) and the sample app with
// its data (node eng/manuals/seed.mjs <zip>). Usage: node eng/manuals/shots.mjs [user|administrator|all]
import { ADMIN, app, list, open, record, seed, shot, signIn, start, stop } from './lib.mjs';

const S = seed();
if (!S) { console.error('Run eng/manuals/seed.mjs first.'); process.exit(2); }
const which = process.argv[2] || 'all';
const alex = S.users['Alex Morgan'];
const cold = S.requests['Cold room temperature alarm'];
const brightwater = S.customers['Brightwater Supplies'];

async function userManual() {
  const page = await signIn(alex);

  await open(page, '/apps');
  await shot(page, 'user', 'app-picker');

  await app(page, S.appId);
  await shot(page, 'user', 'app-home');

  // Views.
  await list(page, S.appId, 'smp_request');
  await shot(page, 'user', 'view');
  await page.getByRole('button', { name: /Open service requests/ }).first().click();
  await shot(page, 'user', 'view-selector');
  await page.keyboard.press('Escape');
  const search = page.getByPlaceholder('Search this view');
  await search.fill('*cold');
  await search.press('Enter');
  await page.waitForTimeout(1500);
  await shot(page, 'user', 'view-search');
  await list(page, S.appId, 'smp_request');
  const boxes = page.getByRole('checkbox');
  await boxes.nth(3).check();
  await boxes.nth(5).check();
  await shot(page, 'user', 'view-selected');

  // Forms.
  await record(page, S.appId, 'smp_request', cold);
  await shot(page, 'user', 'form');
  await page.getByTitle('Open Brightwater Supplies').first().click();
  await page.getByRole('dialog').first().waitFor({ timeout: 15000 }).catch(() => {});
  await shot(page, 'user', 'form-side-pane', null, { wait: 2500 });
  await page.keyboard.press('Escape');
  await page.waitForTimeout(1000);
  const visits = page.getByText('Visits', { exact: true }).first();
  await visits.scrollIntoViewIfNeeded();
  await page.getByRole('button', { name: 'Commands' }).first().click();
  await shot(page, 'user', 'form-subgrid');
  await page.keyboard.press('Escape');
  await page.getByRole('button', { name: 'Share' }).first().click();
  await shot(page, 'user', 'share-pane', null, { wait: 2000 });
  await page.keyboard.press('Escape');

  // Timeline, email.
  await record(page, S.appId, 'smp_customer', brightwater);
  const timeline = page.locator('section, div').filter({ has: page.getByPlaceholder('Search timeline') }).last();
  await page.getByRole('button', { name: 'Expand all' }).click().catch(() => {});
  await shot(page, 'user', 'timeline', timeline);
  await app(page, S.appId, `pagetype=entityrecord&etn=email&extraqs=${encodeURIComponent('subject=Your cold room visit on Thursday')}`);
  await shot(page, 'user', 'email-form', null, { wait: 2500 });

  // Dashboard.
  await app(page, S.appId, `pagetype=dashboard&id=${S.dashboardId}`);
  await shot(page, 'user', 'dashboard', null, { wait: 3000 });

  // Personalization.
  await app(page, S.appId);
  await page.getByRole('button', { name: alex.name }).click();
  await page.getByRole('menuitem', { name: 'Personalization' }).click();
  await shot(page, 'user', 'personalization', page.getByRole('dialog'));
  await page.context().close();
}

async function administratorManual() {
  const page = await signIn(ADMIN);
  for (const [path, name] of [
    ['/manage/environment', 'manage-environment'],
    ['/manage/security/users', 'manage-users'],
    ['/manage/security/roles', 'manage-security-roles'],
    ['/manage/solutions', 'manage-solutions'],
    [`/manage/tables/smp_request`, 'manage-table'],
    ['/manage/audit', 'manage-audit'],
  ]) {
    await open(page, path);
    await shot(page, 'administrator', name);
  }
  await page.context().close();
}

await start();
try {
  if (which === 'user' || which === 'all') await userManual();
  if (which === 'administrator' || which === 'all') await administratorManual();
} finally {
  await stop();
}
