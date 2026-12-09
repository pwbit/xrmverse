import { randomUUID } from 'node:crypto';
import { expect, request, test, type APIRequestContext, type Browser, type Page } from '@playwright/test';
import { ADMIN_OBJECT_ID, mintDevToken, runEnv, uniqueSuffix } from './harness';

/**
 * Plan X.17c, task 5: the web admin session bar and the read-only designers, end to end in Chromium, with a REAL Git edit session.
 *
 * A form of `account` is made through the Web API and added to an unmanaged solution; the solution is bound to the Git host stand-in of
 * the run (e2e/git-host-stub.ts, started by the global setup; the host trusts its certificate) and the administrator starts a session
 * through `POST /authoring/git/sessions/{solution}`. Then:
 * - the owner (the administrator) opens the form designer: editable, with the session bar;
 * - a second System Administrator (not the owner) opens it: read-only with the banner, no Save, and the session bar shows the session.
 * Before the session starts, the real lock query says the form is free: editable and no bar.
 *
 * Local only (not in CI).
 */

const env = runEnv();
test.use({ baseURL: env.baseURL });

const sfx = uniqueSuffix();
const FORM_NAME = `E2E lock form ${sfx}`;
const FORM_XML =
  '<form><tabs><tab name="tab_1" id="{7a1f0c52-3b7d-4e18-9c40-1d2e3f4a5b01}" expanded="true" showlabel="true" verticallayout="true">' +
  '<labels><label description="Main" languagecode="1033"/></labels><columns><column width="100%"><sections>' +
  '<section name="section_1" id="{7a1f0c52-3b7d-4e18-9c40-1d2e3f4a5b02}" showlabel="false" showbar="false" columns="1"><labels><label description="Main" languagecode="1033"/></labels>' +
  '<rows><row><cell id="{7a1f0c52-3b7d-4e18-9c40-1d2e3f4a5b03}" showlabel="true"><labels><label description="Account Name" languagecode="1033"/></labels>' +
  '<control id="name" classid="{4273EDBD-AC1D-40d3-9FB2-095C621B552D}" datafieldname="name"/></cell></row></rows></section></sections></column></columns></tab></tabs></form>';
const SYSTEM_ADMINISTRATOR = '627090ff-40a3-4053-8790-584edc5be201';
const other = { objectId: randomUUID(), name: `Lock Other ${sfx}` };
const webApi = (path: string) => `/api/data/v9.2/${path}`;

let admin: APIRequestContext;
let formId = '';
let otherUserId = '';
let solutionName = '';
let sessionStarted = false;
const owner = { objectId: ADMIN_OBJECT_ID, name: 'Administrator' };

async function apiAs(baseURL: string): Promise<APIRequestContext> {
  const token = mintDevToken(env.signingKey, `${baseURL}/`, ADMIN_OBJECT_ID, 'Administrator');
  return request.newContext({
    baseURL,
    extraHTTPHeaders: { Authorization: `Bearer ${token}`, Accept: 'application/json', 'OData-Version': '4.0' },
  });
}

async function create(api: APIRequestContext, set: string, data: Record<string, unknown>): Promise<string> {
  const res = await api.post(webApi(set), { data });
  expect(res.status(), await res.text()).toBe(204);
  return /\(([^)]+)\)$/.exec(res.headers()['odata-entityid'])![1];
}

async function signedIn(browser: Browser, path: string, user: { objectId: string; name: string }): Promise<Page> {
  const context = await browser.newContext({ baseURL: env.baseURL, viewport: { width: 1440, height: 900 } });
  const page = await context.newPage();
  await page.goto(path);
  await page.getByRole('textbox', { name: 'Dev signing key (Auth:DevSigningKey)', exact: true }).fill(env.signingKey);
  await page.getByRole('textbox', { name: 'User object id (oid)', exact: true }).fill(user.objectId);
  await page.getByRole('textbox', { name: 'Display name', exact: true }).fill(user.name);
  await page.getByRole('button', { name: 'Sign in' }).click();
  return page;
}

test.beforeAll(async () => {
  admin = await apiAs(env.baseURL);
  formId = await create(admin, 'systemforms', { name: FORM_NAME, objecttypecode: 'account', type: 2, formxml: FORM_XML });
  const businessUnit = (await (await admin.get(webApi('businessunits?$select=businessunitid&$filter=_parentbusinessunitid_value eq null'))).json()).value[0]
    .businessunitid as string;
  otherUserId = await create(admin, 'systemusers', {
    fullname: other.name,
    azureactivedirectoryobjectid: other.objectId,
    'businessunitid@odata.bind': `/businessunits(${businessUnit})`,
  });
  const res = await admin.post(webApi(`systemusers(${otherUserId})/systemuserroles_association/$ref`), {
    data: { '@odata.id': `${env.baseURL}${webApi(`roles(${SYSTEM_ADMINISTRATOR})`)}` },
  });
  expect(res.status(), await res.text()).toBe(204);

  // An unmanaged solution that holds the form, bound to the run's Git host stand-in.
  const publisher = (await (await admin.get(webApi('publishers?$select=publisherid&$top=1'))).json()).value[0].publisherid as string;
  solutionName = `e2e_lock${sfx}`;
  await create(admin, 'solutions', {
    uniquename: solutionName,
    friendlyname: `E2E lock ${sfx}`,
    version: '1.0.0.0',
    'publisherid@odata.bind': `/publishers(${publisher})`,
  });
  const added = await admin.post(webApi('AddSolutionComponent'), {
    data: { ComponentId: formId, ComponentType: 60, SolutionUniqueName: solutionName, AddRequiredComponents: false },
  });
  expect(added.status(), await added.text()).toBeLessThan(300);
  const remote = process.env.XRMD_E2E_GIT_REMOTE;
  if (!remote) throw new Error('The E2E global setup did not start the Git host stand-in (XRMD_E2E_GIT_REMOTE is not set).');
  const bound = await admin.put(`/authoring/git/bindings/${solutionName}`, {
    data: { remote, host: 'github', branch: 'main', credential: { kind: 'token', token: 'e2e-token' } },
  });
  expect(bound.status(), await bound.text()).toBe(201);
});

test.afterAll(async () => {
  if (!admin) return;
  if (sessionStarted) await admin.post(`/authoring/git/sessions/${solutionName}/break`);
  if (solutionName) {
    await admin.delete(`/authoring/git/bindings/${solutionName}`);
    const found = await (await admin.get(webApi(`solutions?$select=solutionid&$filter=uniquename eq '${solutionName}'`))).json();
    for (const row of found.value ?? []) await admin.delete(webApi(`solutions(${row.solutionid})`));
  }
  if (formId) {
    await admin.patch(webApi(`systemforms(${formId})`), { data: { isdefault: false } });
    await admin.delete(webApi(`systemforms(${formId})`));
  }
  if (otherUserId) await admin.delete(webApi(`systemusers(${otherUserId})`));
});

test('the form designer is editable without a session, and under a real session editable for its owner and read-only, with the bar, for another user', async ({ browser }) => {
  const path = `/manage/tables/account/forms/${formId}`;

  // No session yet: the real lock query says the form is free.
  const free = await signedIn(browser, path, other);
  const freeName = free.getByRole('textbox', { name: 'Name', exact: true });
  await expect(freeName).toHaveValue(FORM_NAME);
  await expect(freeName).toBeEnabled();
  await expect(free.getByRole('button', { name: 'Save', exact: true })).toBeVisible();
  await expect(free.getByRole('region', { name: 'Git edit sessions' })).toHaveCount(0);
  await free.context().close();

  // A real session of the administrator, started through the API (branch created on the stand-in host).
  const started = await admin.post(`/authoring/git/sessions/${solutionName}`);
  expect(started.status(), await started.text()).toBe(201);
  sessionStarted = true;

  // The other user (not the owner): read-only, banner, no Save; the bar shows the session.
  const page = await signedIn(browser, path, other);
  await expect(page.getByText(new RegExp(`locked by the Git edit session of the solution "${solutionName}" started by Administrator`))).toBeVisible();
  await expect(page.getByRole('textbox', { name: 'Name', exact: true })).toBeDisabled();
  await expect(page.getByRole('button', { name: 'Save', exact: true })).toHaveCount(0);
  const bar = page.getByRole('region', { name: 'Git edit sessions' });
  await expect(bar).toContainText(`Solution ${solutionName}, edit session of Administrator`);
  // The other user is a System Administrator: Break is offered (and Finish and Cancel, which an administrator may also use).
  await expect(bar.getByRole('button', { name: 'Break' })).toBeVisible();
  await page.context().close();

  // The owner: editable, with Save, and the bar.
  const mine = await signedIn(browser, path, owner);
  const mineName = mine.getByRole('textbox', { name: 'Name', exact: true });
  await expect(mineName).toHaveValue(FORM_NAME);
  await expect(mineName).toBeEnabled();
  await expect(mine.getByRole('button', { name: 'Save', exact: true })).toBeVisible();
  await expect(mine.getByText(/locked by the Git edit session/)).toHaveCount(0);
  const mineBar = mine.getByRole('region', { name: 'Git edit sessions' });
  await expect(mineBar.getByRole('button', { name: 'Finish' })).toBeVisible();
  await mine.context().close();
});
