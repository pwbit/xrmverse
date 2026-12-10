// Static generator for the xrmverse website (GitHub Pages).
//
// Input:  site/site.config.json, site/assets/*, deploy/azure/azuredeploy.json, README.md (the "Documentation" index),
//         docs/*.md and the manuals, docs/manuals/**/*.md (each manual's README lists its pages in its "## Contents" section).
// Output: _site/ — index.html (home), docs/index.html (documentation index), docs/<page>.html per docs page and
//         docs/manuals/<manual>/<page>.html per manual page (a manual's README.md becomes its index.html). A manual page that
//         used to be a docs page (docs/<page>.md, before the manuals) also gets a redirect page at its old address.
//
// Internal material is never published and never linked: everything under docs/ that is not a docs page, a manual page or an
// image (internal folders), the pages listed in `unpublished` (site.config.json, by their path under docs/ without .md), the Markdown between the lines
// "<!-- private -->" and "<!-- /private -->", and, while `repositoryPublic` is false, every other repository file. A link
// to any of them is rendered as its plain text, and the build fails if a generated page still links to one. All site
// links are relative, so the site works under any base path (https://<org>.github.io/<repo>/ or a custom domain).
//
// Search engines: every published page carries a canonical URL and Open Graph / Twitter card metadata built from
// `siteUrl`, and the build writes sitemap.xml (every published page, nothing internal) and robots.txt (pointing to it).
// Internal pages are never generated, so they cannot be crawled; the 404 page is marked noindex.

import { readFile, writeFile, mkdir, readdir, cp, rm } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Marked } from 'marked';

const siteDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(siteDir, '..');
const docsDir = path.join(repoRoot, 'docs');
const outDir = path.resolve(process.argv[2] ?? path.join(repoRoot, '_site'));

/** Markdown without its private blocks (from a line "<!-- private -->" to a line "<!-- /private -->"). */
function withoutPrivate(markdown) {
  return markdown.replace(/^<!-- private -->\r?\n[\s\S]*?^<!-- \/private -->\r?\n?/gm, '');
}

const config = JSON.parse(await readFile(path.join(siteDir, 'site.config.json'), 'utf8'));
// Mermaid is self-hosted (copied from the npm package at build time): the site makes no third-party requests.
const MERMAID_SOURCE = path.join(siteDir, 'node_modules', 'mermaid', 'dist', 'mermaid.min.js');
const unpublished = new Set(config.unpublished ?? []);
/** rewriteHref's answer for a link to internal material: the link is rendered as its text only. */
const INTERNAL = Symbol('internal');
/** The public address of the site (no trailing slash), used for canonical URLs, Open Graph, sitemap.xml and robots.txt. */
const siteUrl = String(config.siteUrl ?? '').replace(/\/+$/, '');
if (!/^https:\/\/[^/]+$/.test(siteUrl)) throw new Error('site.config.json: siteUrl must be an https origin, e.g. https://xrmverse.com');
/** Site paths of the generated pages that go into sitemap.xml, in build order. */
const sitemapPaths = [];
/** The absolute URL of a site path ('' = home, 'docs/' = docs index, 'docs/install.html', 'privacy/'). */
const absoluteUrl = (sitePath) => `${siteUrl}/${sitePath}`;

const TRADEMARK_NOTICE =
  'xrmverse is an independent project and is not affiliated with, endorsed by or sponsored by Microsoft. ' +
  'Microsoft, Dataverse, Dynamics 365 and Power Apps are trademarks of the Microsoft group of companies.';

// ---------- helpers ----------

const escapeHtml = (s) =>
  String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

const stripTags = (html) =>
  html
    .replace(/<[^>]*>/g, '')
    .replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'")
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&');

/** GitHub-style heading anchor, so links written for github.com keep working on the site. */
function slugify(text) {
  return text
    .toLowerCase()
    .trim()
    .replace(/[^\p{L}\p{N}\s_-]/gu, '')
    .replace(/\s/g, '-');
}

/** A repository file on GitHub, or INTERNAL while the repository is private (the link would 404 for visitors). */
function blobUrl(repoPath, isDir) {
  if (!config.repositoryPublic) return INTERNAL;
  const kind = isDir ? 'tree' : 'blob';
  return `${config.repositoryUrl}/${kind}/${config.defaultBranch}/${repoPath.replace(/^\/+/, '')}`;
}

/**
 * The published pages, by id (their path under docs/ without .md): every docs/*.md file and every Markdown file under
 * docs/manuals/ (images folders aside) that is not listed in `unpublished`.
 */
async function listDocPages() {
  const ids = (await readdir(docsDir, { withFileTypes: true }))
    .filter((e) => e.isFile() && e.name.endsWith('.md'))
    .map((e) => e.name.replace(/\.md$/, ''));
  const manuals = path.join(docsDir, 'manuals');
  if (existsSync(manuals)) {
    for (const file of await readdir(manuals, { recursive: true })) {
      const rel = file.split(path.sep).join('/');
      if (rel.endsWith('.md') && !rel.split('/').includes('images')) ids.push(`manuals/${rel.replace(/\.md$/, '')}`);
    }
  }
  return ids.filter((id) => !unpublished.has(id)).sort();
}

/** The site path of a page id: docs/<id>.html, a README being its folder's index.html. */
const pageSitePath = (id) => `docs/${id.replace(/(^|\/)README$/, '$1index')}.html`;

/** The relative URL from the site page at `fromSitePath` to the site path `to` (both relative to the site root). */
function relativeUrl(fromSitePath, to) {
  const fromDir = fromSitePath.endsWith('/') ? fromSitePath.replace(/\/$/, '') : path.posix.dirname(fromSitePath);
  const [target, hash] = splitHash(to);
  let rel = path.posix.relative(fromDir === '.' ? '' : fromDir, target) || path.posix.basename(target);
  if (target.endsWith('/') && !rel.endsWith('/')) rel += '/';
  return hash ? `${rel}#${hash}` : rel;
}

/** How a page at `sitePath` reaches the site root ('' for the home page, '../' for docs/x.html, ...). */
const rootOf = (sitePath) => '../'.repeat(sitePath.replace(/[^/]+$/, '').split('/').filter(Boolean).length);

/**
 * Rewrites a link found in a markdown file at `fromRepoPath` (relative to the repository root), for the site page at
 * `fromSitePath` (relative to the site root).
 * - docs/<page>.md, docs/manuals/.../<page>.md -> the page's .html (a README is its folder's index.html)
 * - docs/images/..., docs/manuals/<manual>/images/... -> the same path on the site (copied there)
 * - other paths under docs/ (internal folders), unpublished pages -> INTERNAL (rendered as plain text)
 * - anything else in the repo (README, src, ...) -> the file on GitHub, or INTERNAL while the repository is private
 * - external URLs and in-page anchors are left as they are.
 */
function rewriteHref(href, fromRepoPath, published, fromSitePath) {
  // Absolute links into the private repository (issues, pull requests, files) would 404 for visitors.
  if (!config.repositoryPublic && href && isRepositoryUrl(href)) return INTERNAL;
  if (!href || /^[a-z][a-z0-9+.-]*:/i.test(href) || href.startsWith('#') || href.startsWith('//')) return href;
  const [target, hash] = splitHash(href);
  if (!target) return href;
  const resolved = path.posix.normalize(path.posix.join(path.posix.dirname(fromRepoPath), decodeURI(target)));
  const anchor = hash ? `#${hash}` : '';
  const site = (to) => relativeUrl(fromSitePath, to);
  const pageMatch = /^docs\/(.+)\.md$/.exec(resolved);
  if (pageMatch && published.has(pageMatch[1])) return site(`${pageSitePath(pageMatch[1])}${anchor}`);
  if (pageMatch) return INTERNAL;
  if (resolved === 'docs' || resolved === 'docs/') return site(`docs/index.html${anchor}`);
  if (/^docs\/manuals\/(?:[^/]+\/)?$/.test(`${resolved}/`) && published.has(`${resolved.slice(5)}/README`))
    return site(`${pageSitePath(`${resolved.slice(5)}/README`)}${anchor}`);
  // The README's documentation index is the site's docs index page.
  if (resolved === 'README.md' && (!hash || hash === 'documentation')) return site('docs/index.html');
  if (isImagePath(resolved)) return site(`${resolved}${anchor}`);
  if (resolved.startsWith('docs/')) return INTERNAL;
  const isDir = target.endsWith('/') || !path.posix.extname(resolved);
  const url = blobUrl(resolved, isDir);
  return url === INTERNAL ? INTERNAL : url + anchor;
}

/** Images that may be published: docs/images/** and docs/manuals/<manual>/images/**. */
const isImagePath = (p) => /^docs\/(?:manuals\/[^/]+\/)?images\//.test(p);

function isRepositoryUrl(url) {
  const repo = config.repositoryUrl.toLowerCase().replace(/\/+$/, '');
  const u = url.toLowerCase();
  return u === repo || u.startsWith(`${repo}/`) || u.startsWith(`${repo}#`) || u.startsWith(`${repo}?`);
}

function splitHash(href) {
  const i = href.indexOf('#');
  return i < 0 ? [href, ''] : [href.slice(0, i), href.slice(i + 1)];
}

/**
 * A Marked instance for one page: rewrites links, gives headings GitHub ids, collects the h2 outline and the images the page
 * shows or links to (by repository path).
 */
function createRenderer(fromRepoPath, published, fromSitePath) {
  const state = { headings: [], hasMermaid: false, title: null, slugs: new Map(), images: new Set() };
  const marked = new Marked({ gfm: true });
  marked.use({
    walkTokens(token) {
      if (token.type !== 'link' && token.type !== 'image') return;
      const original = token.href;
      token.href = rewriteHref(token.href, fromRepoPath, published, fromSitePath);
      if (typeof token.href === 'string' && original && !/^[a-z][a-z0-9+.-]*:/i.test(original) && !original.startsWith('#')) {
        const resolved = path.posix.normalize(path.posix.join(path.posix.dirname(fromRepoPath), decodeURI(splitHash(original)[0])));
        if (isImagePath(resolved)) state.images.add(resolved);
      }
    },
    renderer: {
      link({ href, tokens }) {
        // A link to internal material keeps its text and loses the link.
        return href === INTERNAL ? this.parser.parseInline(tokens) : false;
      },
      image({ href, text }) {
        return href === INTERNAL ? escapeHtml(text) : false;
      },
      heading({ tokens, depth }) {
        const inner = this.parser.parseInline(tokens);
        const text = stripTags(inner);
        let slug = slugify(text);
        const seen = state.slugs.get(slug) ?? 0;
        state.slugs.set(slug, seen + 1);
        if (seen) slug = `${slug}-${seen}`;
        if (depth === 1 && !state.title) state.title = text;
        if (depth === 2) state.headings.push({ slug, text });
        const link = depth > 1 ? `<a class="anchor" href="#${slug}" aria-hidden="true" tabindex="-1">#</a>` : '';
        return `<h${depth} id="${escapeHtml(slug)}">${inner}${link}</h${depth}>\n`;
      },
      code({ text, lang }) {
        if ((lang ?? '').trim() === 'mermaid') {
          state.hasMermaid = true;
          return `<pre class="mermaid">${escapeHtml(text)}</pre>\n`;
        }
        return false;
      },
    },
  });
  // Wrap tables so wide ones scroll horizontally instead of widening the page.
  marked.use({
    hooks: {
      postprocess(html) {
        return html.replace(/<table>/g, '<div class="table-wrap"><table>').replace(/<\/table>/g, '</table></div>');
      },
    },
  });
  return { marked, state };
}

// ---------- the documentation index, read from README.md "## Documentation" and the manuals' "## Contents" ----------

/**
 * The rows of a section of a Markdown file: each **bold** line starts a group, each table row "| [Title](page.md) | What it
 * covers |" is a page, its link resolved from `fromRepoPath`. Returns [{ name, pages: [{ id, title, summary }] }].
 */
function readIndexSection(markdown, heading, fromRepoPath) {
  const start = markdown.indexOf(`\n## ${heading}`);
  const end = start < 0 ? -1 : markdown.indexOf('\n## ', start + 5);
  const section = start < 0 ? '' : markdown.slice(start, end < 0 ? undefined : end);
  const groups = [];
  let current = null;
  for (const line of section.split('\n')) {
    const group = /^\*\*(.+)\*\*\s*$/.exec(line.trim());
    if (group) {
      current = { name: group[1], pages: [] };
      groups.push(current);
      continue;
    }
    const row = /^\|\s*\[([^\]]+)\]\(([^)#\s]+\.md)(?:#[^)]*)?\)\s*\|\s*(.*?)\s*\|\s*$/.exec(line.trim());
    if (!row || !current) continue;
    const resolved = path.posix.normalize(path.posix.join(path.posix.dirname(fromRepoPath), row[2]));
    const id = /^docs\/(.+)\.md$/.exec(resolved)?.[1];
    if (id) current.pages.push({ id, title: row[1], summary: row[3] });
  }
  return groups;
}

/**
 * Groups and order of the docs pages. The README's Documentation section gives the groups; a row that points to a manual
 * (docs/manuals/<manual>/README.md) is replaced by the groups of that manual's "## Contents" section, each named
 * "<manual title>: <group>", the manual's README first. Pages not listed anywhere go into a "More" group.
 */
async function readDocIndex(readme, published) {
  const groups = [];
  const listed = new Set();
  const add = (group, page) => {
    if (!published.has(page.id) || listed.has(page.id)) return;
    group.pages.push(page);
    listed.add(page.id);
  };
  for (const group of readIndexSection(readme, 'Documentation', 'README.md')) {
    let current = { name: group.name, pages: [] };
    groups.push(current);
    for (const page of group.pages) {
      const manual = /^manuals\/[^/]+\/README$/.test(page.id) ? page.id : null;
      if (!manual || !published.has(manual)) {
        add(current, page);
        continue;
      }
      const source = `docs/${manual}.md`;
      const markdown = withoutPrivate(await readFile(path.join(repoRoot, source), 'utf8'));
      const title = page.title;
      const own = { name: title, pages: [] };
      groups.push(own);
      add(own, { id: manual, title: 'Overview', summary: page.summary });
      for (const sub of readIndexSection(markdown, 'Contents', source)) {
        const g = { name: `${title}: ${sub.name}`, pages: [] };
        groups.push(g);
        for (const p of sub.pages) add(g, p);
      }
      current = { name: group.name, pages: [] };
      groups.push(current);
    }
  }
  const rest = [...published].filter((p) => !listed.has(p));
  if (rest.length) groups.push({ name: 'More', pages: rest.map((id) => ({ id, title: null, summary: '' })) });
  return groups.filter((g) => g.pages.length);
}

// ---------- page layout ----------

/**
 * The <head> of a page. `sitePath` is the page's path on the site (see absoluteUrl): it gives the canonical URL and
 * Open Graph URL, and puts the page in sitemap.xml. `noindex` pages (the 404 page) get no canonical URL and stay out
 * of the sitemap.
 */
function head({ title, description, root, sitePath = null, noindex = false, type = 'website' }) {
  if (sitePath !== null && !noindex && !sitemapPaths.includes(sitePath)) sitemapPaths.push(sitePath);
  const url = sitePath !== null && !noindex ? absoluteUrl(sitePath) : null;
  const image = absoluteUrl('assets/og-image.png');
  const seo = noindex
    ? '<meta name="robots" content="noindex">'
    : `${url ? `<link rel="canonical" href="${escapeHtml(url)}">\n` : ''}<meta property="og:site_name" content="${escapeHtml(config.siteTitle)}">
<meta property="og:type" content="${type}">
<meta property="og:title" content="${escapeHtml(title)}">
<meta property="og:description" content="${escapeHtml(description)}">
${url ? `<meta property="og:url" content="${escapeHtml(url)}">\n` : ''}<meta property="og:image" content="${escapeHtml(image)}">
<meta property="og:image:width" content="1200">
<meta property="og:image:height" content="630">
<meta property="og:image:alt" content="xrmverse logo">
<meta name="twitter:card" content="summary_large_image">`;
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${escapeHtml(title)}</title>
<meta name="description" content="${escapeHtml(description)}">
${seo}
<meta name="color-scheme" content="light dark">
<link rel="icon" type="image/png" sizes="32x32" href="${root}assets/favicon-32.png">
<link rel="apple-touch-icon" href="${root}assets/apple-touch-icon.png">
<link rel="stylesheet" href="${root}assets/style.css">
</head>`;
}

/** sitemap.xml: every published page (internal pages are never generated, the 404 page is left out). */
function sitemapXml() {
  const urls = [...sitemapPaths].sort().map((p) => `  <url><loc>${escapeHtml(absoluteUrl(p))}</loc></url>`).join('\n');
  return `<?xml version="1.0" encoding="UTF-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
${urls}
</urlset>
`;
}

function robotsTxt() {
  return `User-agent: *
Allow: /

Sitemap: ${absoluteUrl('sitemap.xml')}
`;
}

function topNav({ root, active }) {
  return `<header class="topnav">
  <a class="brand" href="${root}index.html" aria-label="xrmverse home">
    <picture>
      <source srcset="${root}assets/logo-dark.png" media="(prefers-color-scheme: dark)">
      <img src="${root}assets/logo-light.png" alt="xrmverse" width="150" height="38">
    </picture>
  </a>
  <nav aria-label="Main">
    <a href="${root}docs/index.html"${active === 'docs' ? ' aria-current="page"' : ''}>Docs</a>
  </nav>
</header>`;
}

/** Standalone pages linked from the footer, in this order, when site/pages/<name>.md exists. */
const FOOTER_PAGES = [
  ['privacy', 'Privacy'],
  ['terms', 'Terms'],
];
let footerPages = [];

function footer(root = '') {
  const links = footerPages.length
    ? `<p class="footer-links">${footerPages.map(([name, label]) => `<a href="${root}${name}/index.html">${label}</a>`).join(' · ')}</p>`
    : '';
  return `<footer class="footer">${links}<p>${escapeHtml(TRADEMARK_NOTICE)}</p></footer>`;
}

function primaryButton() {
  if (config.appSourceUrl) {
    return `<a class="button" href="${escapeHtml(config.appSourceUrl)}" rel="noopener">Get it on Microsoft AppSource</a>`;
  }
  // No AppSource offer yet (parked). With the registration service configured, the call to action is the registration
  // page; otherwise the "Deploy to Azure" docs page, when it is published.
  if (config.registrationEndpoint) {
    return `<a class="button" href="get-started/index.html">Get xrmverse</a>`;
  }
  // A text button, not Microsoft's "Deploy to Azure" badge image (legal guardrails §7).
  // Next to it, "Deploy on your metal" opens the install guide for your own physical or virtual servers.
  if (!unpublished.has('manuals/administrator/deploy-to-azure')) {
    const metal = unpublished.has('manuals/administrator/install') ? '' : `\n    <a class="button" href="docs/manuals/administrator/install.html">Deploy on your metal</a>`;
    return `<a class="button" href="docs/manuals/administrator/deploy-to-azure.html">Deploy to Azure</a>${metal}`;
  }
  return `<a class="button is-pending" href="#" aria-disabled="true" data-placeholder="appsource">Coming soon on Microsoft AppSource</a>`;
}

// The GitHub mark (Octicons "mark-github", MIT), used as GitHub's logo guidelines allow: to link to the repository.
const GITHUB_MARK =
  '<svg class="button-icon" viewBox="0 0 16 16" width="18" height="18" aria-hidden="true" focusable="false"><path fill="currentColor" d="M8 0c4.42 0 8 3.58 8 8a8.013 8.013 0 0 1-5.45 7.59c-.4.08-.55-.17-.55-.38 0-.27.01-1.13.01-2.2 0-.75-.25-1.23-.54-1.48 1.78-.2 3.65-.88 3.65-3.95 0-.88-.31-1.59-.82-2.15.08-.2.36-1.02-.08-2.12 0 0-.67-.22-2.2.82-.64-.18-1.32-.27-2-.27-.68 0-1.36.09-2 .27-1.53-1.03-2.2-.82-2.2-.82-.44 1.1-.16 1.92-.08 2.12-.51.56-.82 1.28-.82 2.15 0 3.06 1.86 3.75 3.64 3.95-.23.2-.44.55-.51 1.07-.46.21-1.61.55-2.33-.66-.15-.24-.6-.83-1.23-.82-.67.01-.27.38.01.53.34.19.73.9.82 1.13.16.45.68 1.31 2.69.94 0 .67.01 1.3.01 1.49 0 .21-.15.45-.55.38A7.995 7.995 0 0 1 0 8c0-4.42 3.58-8 8-8Z"></path></svg>';

/** The home page button to the public GitHub repository; left out while the repository is private. */
function githubButton(label = 'GitHub') {
  if (!config.repositoryPublic || !config.repositoryUrl) return '';
  return `\n    <a class="button button-with-icon" href="${escapeHtml(config.repositoryUrl)}" rel="noopener">${GITHUB_MARK}<span>${escapeHtml(label)}</span></a>`;
}

const AZURE_PORTAL_DEPLOY_URL =
  'https://portal.azure.com/#create/Microsoft.Template/uri/' + encodeURIComponent('https://xrmverse.com/deploy/azure/azuredeploy.json');
const RELEASES_URL = 'https://github.com/pwbit/xrmverse/releases';

/** The "Effective date: <date>." line of a standalone page (site/pages/<name>.md): the version the visitor accepts. */
async function effectiveDate(name) {
  const markdown = await readFile(path.join(siteDir, 'pages', `${name}.md`), 'utf8');
  const match = /^Effective date: (.+?)\.?\s*$/m.exec(markdown);
  if (!match) throw new Error(`site/pages/${name}.md has no "Effective date:" line`);
  return match[1];
}

/**
 * The registration page: the form posts to the registration service, which creates a
 * lead; the links are shown after a successful submit. Built only when `registrationEndpoint` is set.
 */
async function getStartedPage() {
  const privacyVersion = await effectiveDate('privacy');
  const termsVersion = await effectiveDate('terms');
  const field = (name, label, { type = 'text', required = true, autocomplete = '', max = 100 } = {}) =>
    `<label class="field"><span>${label}${required ? '' : ' <em>(optional)</em>'}</span>` +
    `<input name="${name}" type="${type}" maxlength="${max}"${required ? ' required' : ''}${autocomplete ? ` autocomplete="${autocomplete}"` : ''}></label>`;
  return `${head({ title: 'Get xrmverse — xrmverse', description: config.description, root: '../', sitePath: 'get-started/' })}
<body class="page">
${topNav({ root: '../', active: 'get-started' })}
<main class="page-content"><article class="markdown get-started">
<h1>Get xrmverse</h1>
<p class="lead">Tell us who you are, accept the terms of use and you get the links to deploy xrmverse server on Azure or install it on your own servers.</p>
<form id="registration" class="registration" data-endpoint="${escapeHtml(config.registrationEndpoint)}"
      data-privacy-version="${escapeHtml(privacyVersion)}" data-terms-version="${escapeHtml(termsVersion)}" novalidate>
  <div class="field-row">
    ${field('firstName', 'First name', { autocomplete: 'given-name', max: 50 })}
    ${field('lastName', 'Last name', { autocomplete: 'family-name', max: 50 })}
  </div>
  ${field('email', 'Work e-mail', { type: 'email', autocomplete: 'email' })}
  <div class="field-row">
    ${field('company', 'Company', { autocomplete: 'organization' })}
    ${field('country', 'Country', { autocomplete: 'country-name', max: 80 })}
  </div>
  ${field('jobTitle', 'Role', { required: false, autocomplete: 'organization-title' })}
  <label class="field"><span>How will you use xrmverse? <em>(optional)</em></span><textarea name="usage" rows="3" maxlength="1000"></textarea></label>
  <label class="field honeypot" aria-hidden="true"><span>Website</span><input name="website" type="text" tabindex="-1" autocomplete="off"></label>
  <label class="check"><input name="acceptPrivacy" type="checkbox" required> <span>I have read the <a href="../privacy/index.html" target="_blank" rel="noopener">Privacy Policy</a> (effective ${escapeHtml(privacyVersion)}).</span></label>
  <label class="check"><input name="acceptTerms" type="checkbox" required> <span>I accept the <a href="../terms/index.html" target="_blank" rel="noopener">Terms of Use</a> (effective ${escapeHtml(termsVersion)}) on behalf of my organisation. The software itself is licensed under the Apache License 2.0.</span></label>
  <p class="form-error" role="alert" hidden></p>
  <div class="actions"><button class="button" type="submit">Get the links</button></div>
</form>
<section id="links" class="links" hidden>
<h2>Thank you. Here are your links</h2>
<ul class="card-list">
<li><a href="${AZURE_PORTAL_DEPLOY_URL}" rel="noopener"><strong>Deploy to Azure</strong><span>Opens the Azure portal with the xrmverse server template. Read the guide below first.</span></a></li>
<li><a href="../docs/manuals/administrator/deploy-to-azure.html"><strong>Deploy to Azure guide</strong><span>Prerequisites, parameters, first start and upgrades.</span></a></li>
<li><a href="../docs/manuals/administrator/install.html"><strong>Install on your own servers</strong><span>Physical or virtual machines with Docker: the xrmd command-line tool does the rest.</span></a></li>
<li><a href="${RELEASES_URL}" rel="noopener"><strong>Releases</strong><span>The xrmd command-line tool for Linux, macOS and Windows, with SHA-256 checksums.</span></a></li>
</ul>
</section>
</article></main>
${footer('../')}
<script src="../assets/register.js" defer></script>
</body>
</html>
`;
}

function homePage() {
  // The calls to action of the positioning (manifesto of 2026-12-08): "Explore the vision" and "View xrmverse Core on
  // GitHub"; the ways to install the Core follow as secondary links.
  const vision = unpublished.has('philosophy') ? '' : `<a class="button" href="docs/philosophy.html#the-promise">Explore the vision</a>`;
  return `${head({ title: `${config.siteTitle} — ${config.tagline}`, description: config.description, root: '', sitePath: '' })}
<body class="home">
${topNav({ root: '', active: 'home' })}
<main class="hero">
  <picture>
    <source srcset="assets/symbol-dark.png" media="(prefers-color-scheme: dark)">
    <img class="hero-symbol" src="assets/symbol-light.png" alt="" width="160" height="160">
  </picture>
  <h1>${escapeHtml(config.tagline)}</h1>
  <p class="lead">${escapeHtml(config.description)}</p>
  <div class="actions">
    ${vision}${githubButton('View xrmverse Core on GitHub')}
  </div>
  <div class="actions secondary-actions">
    ${primaryButton()}
  </div>
  <p class="secondary"><a href="docs/index.html">Read the docs →</a></p>
</main>
${footer()}
</body>
</html>
`;
}

function sidebar(groups, activePage, titles, sitePath) {
  const items = groups
    .map(
      (g) => `<div class="side-group">
  <p class="side-title">${escapeHtml(g.name)}</p>
  <ul>${g.pages
    .map((p) => {
      const current = p.id === activePage ? ' aria-current="page"' : '';
      const href = relativeUrl(sitePath, pageSitePath(p.id));
      return `<li><a href="${href}"${current}>${escapeHtml(p.title ?? titles.get(p.id) ?? p.id)}</a></li>`;
    })
    .join('')}</ul>
</div>`,
    )
    .join('\n');
  return `<details class="side-toggle"><summary>Documentation menu</summary></details>
<aside class="sidebar" aria-label="Documentation">
  <a class="side-home${activePage === null ? ' is-current' : ''}" href="${relativeUrl(sitePath, 'docs/index.html')}">Overview</a>
  ${items}
</aside>`;
}

function docsShell({ title, description, body, groups, activePage, titles, outline, hasMermaid, sourcePath, sitePath }) {
  const toc = outline.length
    ? `<nav class="toc" aria-label="On this page"><p class="side-title">On this page</p><ul>${outline
        .map((h) => `<li><a href="#${escapeHtml(h.slug)}">${escapeHtml(h.text)}</a></li>`)
        .join('')}</ul></nav>`
    : '';
  const root = rootOf(sitePath);
  const mermaid = hasMermaid
    ? `<script src="${root}assets/vendor/mermaid.min.js"></script>
<script>
const dark = window.matchMedia('(prefers-color-scheme: dark)').matches;
mermaid.initialize({ startOnLoad: true, theme: dark ? 'dark' : 'neutral', securityLevel: 'strict' });
</script>`
    : '';
  const source = sourcePath && config.repositoryPublic
    ? `<p class="edit"><a href="${blobUrl(sourcePath)}" rel="noopener">View this page on GitHub</a></p>`
    : '';
  return `${head({ title, description, root, sitePath, type: activePage ? 'article' : 'website' })}
<body class="docs">
${topNav({ root, active: 'docs' })}
<div class="docs-layout">
${sidebar(groups, activePage, titles, sitePath)}
<main class="content">
<article class="markdown">
${body}
</article>
${source}
</main>
${toc}
</div>
${footer(root)}
<script>
// Narrow windows: the "Documentation menu" toggle shows or hides the sidebar.
const t = document.querySelector('.side-toggle');
t?.addEventListener('toggle', () => document.body.classList.toggle('side-open', t.open));
</script>
${mermaid}
</body>
</html>
`;
}

// ---------- build ----------

async function build() {
  await rm(outDir, { recursive: true, force: true });
  await mkdir(path.join(outDir, 'docs'), { recursive: true });

  await cp(path.join(siteDir, 'assets'), path.join(outDir, 'assets'), { recursive: true });
  await writeFile(path.join(outDir, '.nojekyll'), '');
  await mkdir(path.join(outDir, 'assets', 'vendor'), { recursive: true });
  await cp(MERMAID_SOURCE, path.join(outDir, 'assets', 'vendor', 'mermaid.min.js'));

  // The "Deploy to Azure" ARM template, served next to its docs page and only once that page is published
  // (docs/manuals/administrator/deploy-to-azure.md). GitHub Pages sends Access-Control-Allow-Origin: *, which the Azure portal needs.
  if (!unpublished.has('manuals/administrator/deploy-to-azure')) {
    await mkdir(path.join(outDir, 'deploy', 'azure'), { recursive: true });
    await cp(path.join(repoRoot, 'deploy', 'azure', 'azuredeploy.json'), path.join(outDir, 'deploy', 'azure', 'azuredeploy.json'));
  }

  // Standalone pages (site/pages/<name>.md -> <name>/index.html), linked from the footer, not from the menu.
  const pagesDir = path.join(siteDir, 'pages');
  const standalone = existsSync(pagesDir)
    ? (await readdir(pagesDir)).filter((f) => f.endsWith('.md')).map((f) => f.replace(/\.md$/, ''))
    : [];
  footerPages = FOOTER_PAGES.filter(([name]) => standalone.includes(name));

  const pages = await listDocPages();
  const published = new Set(pages);
  const readme = withoutPrivate(await readFile(path.join(repoRoot, 'README.md'), 'utf8'));
  const groups = await readDocIndex(readme, published);

  // First pass: render every page (titles are needed by the sidebar of every other page).
  const rendered = new Map();
  const titles = new Map();
  for (const id of pages) {
    const sourcePath = `docs/${id}.md`;
    const sitePath = pageSitePath(id);
    const markdown = withoutPrivate(await readFile(path.join(repoRoot, sourcePath), 'utf8'));
    const { marked, state } = createRenderer(sourcePath, published, sitePath);
    const body = marked.parse(markdown);
    titles.set(id, state.title ?? id);
    rendered.set(id, { body, state, sourcePath, sitePath });
  }

  // Only the images that published pages show or link to (an image used only by internal pages stays internal).
  const images = new Set([...rendered.values()].flatMap(({ state }) => [...state.images]));
  for (const image of images) {
    const from = path.join(repoRoot, image);
    if (!existsSync(from)) continue;
    await mkdir(path.dirname(path.join(outDir, image)), { recursive: true });
    await cp(from, path.join(outDir, image));
  }

  for (const [id, { body, state, sourcePath, sitePath }] of rendered) {
    const entry = groups.flatMap((g) => g.pages).find((p) => p.id === id);
    const html = docsShell({
      title: `${titles.get(id)} — xrmverse docs`,
      description: entry?.summary ? stripTags(new Marked().parseInline(entry.summary)) : config.description,
      body,
      groups,
      activePage: id,
      titles,
      outline: state.headings,
      hasMermaid: state.hasMermaid,
      sourcePath,
      sitePath,
    });
    await mkdir(path.dirname(path.join(outDir, sitePath)), { recursive: true });
    await writeFile(path.join(outDir, sitePath), html);
  }

  // Redirects from the addresses the pages had before the manuals (docs/<page>.html, `movedToManuals` in site.config.json),
  // for links in CLI messages, server logs and older documents. The redirect keeps the #anchor.
  let redirects = 0;
  for (const id of config.movedToManuals ?? []) {
    if (!published.has(id)) throw new Error(`site.config.json: movedToManuals names ${id}, which is not a published page`);
    const from = `docs/${path.posix.basename(id)}.html`;
    if (existsSync(path.join(outDir, from))) throw new Error(`site.config.json: the old address ${from} of ${id} is taken by a page`);
    await writeFile(path.join(outDir, from), redirectPage(from, pageSitePath(id), titles.get(id)));
    redirects++;
  }

  // Documentation index: the README's groups with each page's summary.
  const inline = new Marked({ gfm: true });
  inline.use({
    walkTokens(token) {
      // The summaries' links are removed anyway (stripLinks), internal ones included.
      if (token.type === 'link') {
        const href = rewriteHref(token.href, 'README.md', published, 'docs/index.html');
        token.href = href === INTERNAL ? '' : href;
      }
    },
  });
  const indexBody = `<h1 id="documentation">Documentation</h1>
<p class="lead">How to use, run and build on xrmverse, in three manuals: one for the people who use the apps, one for the administrators who install and run the platform, one for the developers who build on it, plus step-by-step guides that follow one scenario from start to finish. Each page describes the exact behaviour of xrmverse Core, including its known deviations from Dataverse.</p>
${groups
  .map(
    (g) => `<h2 id="${slugify(g.name)}">${escapeHtml(g.name)}</h2>
<ul class="card-list">${g.pages
      .map(
        (p) => `<li><a href="${relativeUrl('docs/index.html', pageSitePath(p.id))}"><strong>${escapeHtml(p.title === 'Overview' ? titles.get(p.id) : p.title ?? titles.get(p.id))}</strong>${
          p.summary ? `<span>${stripLinks(inline.parseInline(p.summary))}</span>` : ''
        }</a></li>`,
      )
      .join('')}</ul>`,
  )
  .join('\n')}`;
  await writeFile(
    path.join(outDir, 'docs', 'index.html'),
    docsShell({
      title: 'Documentation — xrmverse',
      description: config.description,
      body: indexBody,
      groups,
      activePage: null,
      titles,
      outline: groups.map((g) => ({ slug: slugify(g.name), text: g.name })),
      hasMermaid: false,
      sourcePath: null,
      sitePath: 'docs/',
    }),
  );

  for (const name of standalone) {
    const sourcePath = `site/pages/${name}.md`;
    const { marked, state } = createRenderer(sourcePath, published, `${name}/index.html`);
    const body = marked.parse(withoutPrivate(await readFile(path.join(repoRoot, sourcePath), 'utf8')));
    await mkdir(path.join(outDir, name), { recursive: true });
    await writeFile(
      path.join(outDir, name, 'index.html'),
      `${head({ title: `${state.title ?? name} — xrmverse`, description: config.description, root: '../', sitePath: `${name}/` })}
<body class="page">
${topNav({ root: '../', active: name })}
<main class="page-content"><article class="markdown">
${body}
</article></main>
${footer('../')}
</body>
</html>
`,
    );
  }

  if (config.registrationEndpoint) {
    await mkdir(path.join(outDir, 'get-started'), { recursive: true });
    await writeFile(path.join(outDir, 'get-started', 'index.html'), await getStartedPage());
  }

  await writeFile(path.join(outDir, 'index.html'), homePage());
  await writeFile(
    path.join(outDir, '404.html'),
    `${head({ title: 'Page not found — xrmverse', description: config.description, root: './', noindex: true })}
<body class="home">
${topNav({ root: './', active: 'home' })}
<main class="hero"><h1>Page not found</h1><p class="lead">The page you are looking for does not exist.</p>
<div class="actions"><a class="button" href="./index.html">Back to home</a></div></main>
${footer()}
</body></html>
`,
  );

  await writeFile(path.join(outDir, 'sitemap.xml'), sitemapXml());
  await writeFile(path.join(outDir, 'robots.txt'), robotsTxt());

  await assertNoInternalLinks();
  console.log(`Built ${pages.length} docs pages and ${redirects} redirects into ${path.relative(repoRoot, outDir) || outDir}`);
}

/**
 * Safety net: fails the build if a generated file links to internal material (an unpublished page, an internal docs folder or,
 * while the repository is private, the repository on GitHub) or if an unpublished page was generated anyway.
 */
async function assertNoInternalLinks() {
  const problems = [];
  const unpublishedPaths = new Set([...unpublished].map((id) => pageSitePath(id)));
  for (const entry of await readdir(outDir, { recursive: true })) {
    const file = entry.split(path.sep).join('/');
    if (!file.endsWith('.html')) continue;
    if (unpublishedPaths.has(file)) problems.push(`${file}: unpublished page was generated`);
    const html = await readFile(path.join(outDir, file), 'utf8');
    for (const [, url] of html.matchAll(/\b(?:href|src|srcset)="([^"]*)"/gi)) {
      const u = url.toLowerCase();
      if (/^[a-z][a-z0-9+.-]*:/.test(u) || u.startsWith('#')) {
        if (!config.repositoryPublic && isRepositoryUrl(u)) problems.push(`${file}: links to the private repository (${url})`);
        continue;
      }
      // The target relative to the site root.
      const target = path.posix.normalize(path.posix.join(path.posix.dirname(file), splitHash(u)[0]));
      // Allowed under docs/: the docs pages, the manuals' pages (docs/manuals/<manual>/<page>) and the published images.
      if (target.startsWith('docs/') && !/^docs\/(?:manuals\/(?:[^/]+\/)?)?[^/]+$/.test(target) && !isImagePath(target))
        problems.push(`${file}: links to an internal docs folder (${url})`);
      else if (unpublishedPaths.has(target)) problems.push(`${file}: links to unpublished page ${target} (${url})`);
      else if (/\.md(#|$)/.test(u)) problems.push(`${file}: unresolved markdown link (${url})`);
    }
  }
  for (const p of sitemapPaths) {
    if (unpublishedPaths.has(p)) problems.push(`sitemap.xml: lists unpublished page ${p}`);
  }
  if (problems.length) {
    console.error(`Internal links found in the generated site:\n  ${problems.join('\n  ')}`);
    process.exit(1);
  }
}

/**
 * A redirect page at a page's old address (`from`, before the manuals) to its new one (`to`), both site paths: a script keeps
 * the #anchor, the meta refresh covers browsers without scripts. Marked noindex, with the new address as canonical URL; never
 * in sitemap.xml.
 */
function redirectPage(from, to, title) {
  const rel = relativeUrl(from, to);
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>${escapeHtml(title)} — xrmverse docs</title>
<meta name="robots" content="noindex">
<link rel="canonical" href="${escapeHtml(absoluteUrl(to))}">
<meta http-equiv="refresh" content="0; url=${escapeHtml(rel)}">
<script>location.replace(${JSON.stringify(rel)} + location.hash);</script>
</head>
<body><p>This page has moved to <a href="${escapeHtml(rel)}">${escapeHtml(title)}</a>.</p></body>
</html>
`;
}

/** The index cards are links themselves, so nested links in a summary become plain text. */
function stripLinks(html) {
  return html.replace(/<a\b[^>]*>/g, '').replace(/<\/a>/g, '');
}

await build();
