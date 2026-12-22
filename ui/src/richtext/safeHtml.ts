import createDOMPurify from 'dompurify';

/**
 * Display-side sanitizing of rich text (email bodies). Stored HTML is never trusted: everything shown goes through here,
 * with the allow-list of the server (src/Xrmd.Core/RichText/RichTextSanitizer.cs) plus the blocking of remote content.
 */
export interface SanitizeOptions {
  /** Lets `http(s)` images and CSS urls load. */
  allowRemote: boolean;
  /** The URL that shows the inline attachment with this content id. */
  resolveCid?: (cid: string) => string | undefined;
}

const ALLOWED_TAGS = [
  'p', 'br', 'b', 'strong', 'i', 'em', 'u', 's', 'span', 'div', 'ul', 'ol', 'li', 'blockquote', 'pre', 'code',
  'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'table', 'thead', 'tbody', 'tr', 'td', 'th', 'hr', 'a', 'img', 'font', 'center',
];

const ALLOWED_ATTR = [
  'href', 'src', 'alt', 'width', 'height', 'style',
  'colspan', 'rowspan', 'align', 'valign', 'bgcolor', 'cellpadding', 'cellspacing', 'border', 'color', 'face', 'size',
];

/** Elements removed with their content; any other element that is not allowed is replaced by its content. */
const DROPPED_WITH_CONTENT = [
  'script', 'style', 'meta', 'link', 'title', 'template', 'noscript', 'iframe', 'frame', 'frameset', 'noframes', 'object',
  'embed', 'noembed', 'applet', 'svg', 'math', 'xmp', 'plaintext',
];

/** DOMPurify applies it to every attribute value, so the second half lets through what has no scheme (`600`, `center`). */
const ALLOWED_URI = /^(?:(?:https?|mailto|tel|cid):|[^a-z]|[a-z+.-]+(?:[^a-z+.\-:]|$))/i;

// The server's rule: addresses set aside, a comment, a declaration or the start of a tag makes the value HTML.
const ADDRESSES = /<[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+>/g;
const MARKUP = /<!|<\/?[a-zA-Z]/;

export function isHtml(value: string): boolean {
  return MARKUP.test(value.replace(ADDRESSES, ''));
}

type UrlKind = 'cid' | 'data-image' | 'remote' | 'other';

/** Classifies a URL the way a browser reads it: tabs and newlines ignored, `\` taken as `/`. */
function urlKind(url: string): UrlKind {
  const u = url.replace(/[\t\n\r]/g, '').replace(/^[\u0000- ]+/, '').replace(/\\/g, '/').toLowerCase();
  if (u.startsWith('cid:')) return 'cid';
  if (u.startsWith('data:image/')) return 'data-image';
  if (u.startsWith('http:') || u.startsWith('https:') || u.startsWith('//')) return 'remote';
  return 'other';
}

function isAllowedCss(property: string): boolean {
  return (
    [
      'color', 'background-color', 'width', 'height', 'font',
      // The layout of received email; nothing that places content outside its box (position, z-index, float).
      'display', 'background', 'line-height', 'vertical-align', 'max-width', 'min-width', 'max-height',
      'white-space', 'list-style-type', 'table-layout', 'overflow', 'visibility',
    ].includes(property) ||
    ['font-', 'text-', 'margin', 'padding', 'border'].some((prefix) => property.startsWith(prefix))
  );
}

/**
 * The declarations of a style attribute, comments removed; `undefined` when a string or parenthesis is left open, since
 * where such a style ends is not certain.
 */
function declarations(style: string): string[] | undefined {
  const result: string[] = [];
  let current = '';
  let quote = '';
  let depth = 0;
  for (let i = 0; i < style.length; i++) {
    const c = style[i];
    if (c === '\\') {
      current += c + (style[++i] ?? '');
      continue;
    }
    if (quote) {
      if (c === quote || c === '\n') quote = '';
    } else if (c === '"' || c === "'") quote = c;
    else if (c === '(') depth++;
    else if (c === ')') depth = Math.max(0, depth - 1);
    else if (depth === 0 && c === '/' && style[i + 1] === '*') {
      const end = style.indexOf('*/', i + 2);
      i = end < 0 ? style.length : end + 1;
      current += ' ';
      continue;
    } else if (depth === 0 && c === ';') {
      result.push(current);
      current = '';
      continue;
    }
    current += c;
  }
  if (quote || depth > 0) return undefined;
  result.push(current);
  return result.map((d) => d.trim()).filter(Boolean);
}

function unescapeCss(text: string): string {
  return text.replace(/\\(?:([0-9a-fA-F]{1,6})[ \t\n]?|\n|(.))/g, (_, hex: string | undefined, char: string | undefined) => {
    if (!hex) return char ?? '';
    const code = parseInt(hex, 16);
    return code <= 0x10ffff ? String.fromCodePoint(code) : '\ufffd';
  });
}

const CSS_REQUEST = /(?:url|image-set|image|cross-fade|element|src)\(/gi;
const CSS_URL = /url\(\s*(?:"([^"]*)"|'([^']*)'|([^"'()\s]*))\s*\)/gi;

/** Whether a CSS value may stay: it asks for nothing but `cid:` and `data:image` urls, or remote ones once allowed. */
function cssRequestsAllowed(declaration: string, allowRemote: boolean): boolean {
  const text = unescapeCss(declaration);
  const requests = text.match(CSS_REQUEST);
  if (!requests) return true;
  const urls = [...text.matchAll(CSS_URL)].map((m) => urlKind(m[1] ?? m[2] ?? m[3]));
  // Every request must be a url() that was read whole.
  if (urls.length !== requests.length) return false;
  return urls.every((kind) => kind === 'cid' || kind === 'data-image' || (kind === 'remote' && allowRemote));
}

/** Whether a CSS value asks for something from another host: what `blockedRemote` counts. */
function asksRemote(css: string): boolean {
  const text = unescapeCss(css);
  if (!text.match(CSS_REQUEST)) return false;
  if ([...text.matchAll(CSS_URL)].some((m) => urlKind(m[1] ?? m[2] ?? m[3]) === 'remote')) return true;
  // A request that could not be read whole (`image-set("…")`, an open `url(`): remote if it names a host.
  const rest = text.replace(CSS_URL, '');
  return rest.match(CSS_REQUEST) !== null && /https?:|[/\\]{2}/i.test(rest);
}

const purify = createDOMPurify(window);
let options: SanitizeOptions = { allowRemote: false };
let blocked = 0;

/** Outlook repeats the same styles thousands of times: each one is read once per call. */
let styles = new Map<string, { kept: string; blocked: number }>();

function readStyle(source: string): { kept: string; blocked: number } {
  // As CSS reads it: carriage returns and form feeds are newlines.
  const style = source.replace(/\r\n?|\f/g, '\n');
  const parsed = declarations(style);
  // A style that cannot be split is dropped; it counts as blocked when it could have asked another host for something.
  let count = !parsed && !options.allowRemote && asksRemote(style) ? 1 : 0;
  const kept = (parsed ?? []).filter((declaration) => {
    const colon = declaration.indexOf(':');
    if (colon < 0 || !isAllowedCss(declaration.slice(0, colon).trim().toLowerCase())) return false;
    if (cssRequestsAllowed(declaration, options.allowRemote)) return true;
    if (!options.allowRemote && asksRemote(declaration)) count++;
    return false;
  });
  return { kept: kept.join('; '), blocked: count };
}

function filterStyle(element: Element): void {
  const style = element.getAttribute('style');
  if (style === null) return;
  let result = styles.get(style);
  if (!result) styles.set(style, (result = readStyle(style)));
  blocked += result.blocked;
  if (!result.kept) element.removeAttribute('style');
  else if (result.kept !== style) element.setAttribute('style', result.kept);
}

function filterImage(img: Element): void {
  const src = img.getAttribute('src');
  if (src === null) return;
  switch (urlKind(src)) {
    case 'cid': {
      const resolved = options.resolveCid?.(src.trim().slice('cid:'.length));
      if (resolved !== undefined) img.setAttribute('src', resolved);
      break;
    }
    case 'data-image':
      break;
    case 'remote':
      if (options.allowRemote) break;
      img.removeAttribute('src');
      img.setAttribute('data-blocked-src', src);
      blocked++;
      break;
    default:
      // Relative and data URLs of other kinds: in the application they would call the application itself.
      img.removeAttribute('src');
  }
}

purify.addHook('afterSanitizeAttributes', (node) => {
  filterStyle(node);
  if (node.localName === 'img') filterImage(node);
  if (node.localName === 'a') {
    node.setAttribute('target', '_blank');
    node.setAttribute('rel', 'noopener noreferrer');
  }
});

const CONFIG = {
  ALLOWED_TAGS,
  ALLOWED_ATTR,
  ALLOW_ARIA_ATTR: false,
  ALLOW_DATA_ATTR: false,
  ALLOWED_URI_REGEXP: ALLOWED_URI,
  FORBID_CONTENTS: DROPPED_WITH_CONTENT,
  FORCE_BODY: true,
};

function start(opts: SanitizeOptions): void {
  options = opts;
  blocked = 0;
  styles = new Map();
}

/** `html` without what is not allowed; `blockedRemote` counts the images and CSS urls left out for being remote. */
export function sanitizeHtml(html: string, opts: SanitizeOptions): { html: string; blockedRemote: number } {
  start(opts);
  const clean = purify.sanitize(html, CONFIG);
  return { html: clean, blockedRemote: blocked };
}

/** As {@link sanitizeHtml}, but as nodes ready to insert, which spares a large message a second parse. */
export function sanitizeToFragment(html: string, opts: SanitizeOptions): { fragment: DocumentFragment; blockedRemote: number } {
  start(opts);
  const fragment = purify.sanitize(html, { ...CONFIG, RETURN_DOM_FRAGMENT: true })!;
  return { fragment, blockedRemote: blocked };
}

const BLOCKS = 'address,article,blockquote,br,caption,center,dd,div,dl,dt,figure,footer,h1,h2,h3,h4,h5,h6,header,hr,li,ol,p,pre,section,table,td,th,tr,ul';

/** The text of a rich or plain value on one line, at most `maxChars` long; for previews. */
export function toPlainText(html: string, maxChars: number): string {
  let text = html;
  if (isHtml(html)) {
    // An inert document: nothing runs, nothing loads.
    const body = new DOMParser().parseFromString(html, 'text/html').body;
    body.querySelectorAll(DROPPED_WITH_CONTENT.join(',')).forEach((e) => e.remove());
    body.querySelectorAll(BLOCKS).forEach((e) => {
      e.before(' ');
      e.after(' ');
    });
    text = body.textContent ?? '';
  }
  const line = text.replace(/\s+/g, ' ').trim();
  // Never half of a surrogate pair.
  return line.slice(0, maxChars).replace(/[\ud800-\udbff]$/, '');
}
