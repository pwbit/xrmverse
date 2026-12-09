// Helpers of the manuals' scripts (eng/manuals/seed.mjs, eng/manuals/shots.mjs): development tokens, Web API calls as any
// seeded user, pages of the sample app and screenshots into docs/manuals/<manual>/images/.
//
// The server is the one eng/manuals/server.sh starts: AUTH_MODE=Development, its .env in .manuals-server/ (git-ignored).
import { createRequire } from 'node:module';
import { createHmac } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

export const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
export const STATE_DIR = process.env.MANUALS_SERVER_DIR || join(ROOT, '.manuals-server');
const env = readFileSync(join(STATE_DIR, '.env'), 'utf8');
const KEY = env.match(/^AUTH_DEV_SIGNING_KEY=(.*)$/m)[1].trim();
export const ORG = (process.env.MANUALS_URL || 'http://localhost:5000').replace(/\/$/, '');
export const ADMIN = { oid: '00000000-0000-0000-0000-000000000001', name: 'Administrator' };
export const SEED_FILE = join(STATE_DIR, 'manuals-seed.json');
export const seed = () => (existsSync(SEED_FILE) ? JSON.parse(readFileSync(SEED_FILE, 'utf8')) : null);

const b64 = (s) => Buffer.from(s).toString('base64url');
/** A development token (Auth:Mode Development): HS256 with the server's dev signing key. */
export function token({ oid, name }) {
  const now = Math.floor(Date.now() / 1000);
  const h = b64(JSON.stringify({ alg: 'HS256', typ: 'JWT' }));
  const p = b64(JSON.stringify({ iss: 'xrmverse-dev', aud: `${ORG}/`, oid, name, nbf: now, exp: now + 3600 }));
  return `${h}.${p}.${createHmac('sha256', KEY).update(`${h}.${p}`).digest('base64url')}`;
}

/** A Web API call; POST returns the new id (from OData-EntityId) or the JSON answer. */
export async function api(method, path, body, who = ADMIN) {
  const r = await fetch(`${ORG}/api/data/v9.2/${path}`, {
    method,
    headers: {
      Authorization: `Bearer ${token(who)}`, 'Content-Type': 'application/json', Accept: 'application/json',
      'OData-Version': '4.0', Prefer: 'odata.include-annotations="*"',
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${await r.text()}`);
  if (method === 'POST') {
    const loc = r.headers.get('OData-EntityId');
    if (loc) return loc.match(/\(([^)]+)\)$/)[1];
    return r.status === 204 ? null : r.json();
  }
  return r.status === 204 ? null : r.json();
}

export const poll = async (fn, ms, what) => {
  const end = Date.now() + ms;
  for (;;) {
    const v = await fn();
    if (v) return v;
    if (Date.now() > end) throw new Error(`timed out after ${ms} ms: ${what}`);
    await new Promise((r) => setTimeout(r, 500));
  }
};

let browser;
export async function start() {
  const { chromium } = createRequire(import.meta.url)('playwright');
  browser = await chromium.launch();
}
export async function stop() { await browser?.close(); }

/** A page signed in as `who` through the development sign-in, viewport 1440 x 900. */
export async function signIn(who, { width = 1440, height = 900 } = {}) {
  const ctx = await browser.newContext({ viewport: { width, height }, deviceScaleFactor: 1 });
  const page = await ctx.newPage();
  await page.addInitScript(([k, o, n]) => sessionStorage.setItem('xrmverse.devSignIn',
    JSON.stringify({ signingKey: k, objectId: o, name: n })), [KEY, who.oid, who.name]);
  return page;
}

export async function open(page, path) {
  await page.goto(`${ORG}${path}`);
  await page.waitForLoadState('networkidle').catch(() => {});
  await page.waitForTimeout(2000);
}
export const app = (page, appId, query = '') => open(page, `/main.aspx?appid=${appId}${query ? '&' + query : ''}`);
export const record = (page, appId, etn, id) => app(page, appId, `pagetype=entityrecord&etn=${etn}&id=${id}`);
export const list = (page, appId, etn, viewid) =>
  app(page, appId, `pagetype=entitylist&etn=${etn}${viewid ? '&viewid=' + viewid : ''}`);

/** Screenshot to docs/manuals/<manual>/images/<name>.png; `target` is a locator (element clip) or omitted (viewport). */
export async function shot(page, manual, name, target, opts = {}) {
  const dir = join(ROOT, 'docs', 'manuals', manual, 'images');
  mkdirSync(dir, { recursive: true });
  const path = join(dir, `${name}.png`);
  await page.waitForTimeout(opts.wait ?? 800);
  if (target) await target.screenshot({ path });
  else await page.screenshot({ path, fullPage: !!opts.fullPage });
  console.log(`${manual}/images/${name}.png`);
}
