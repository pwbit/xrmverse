import { describe, expect, it } from 'vitest';
import { isHtml, sanitizeHtml, toPlainText } from './safeHtml';

const parse = (html: string) => new DOMParser().parseFromString(html, 'text/html').body;
const clean = (html: string, allowRemote = false) => sanitizeHtml(html, { allowRemote });

describe('sanitizeHtml', () => {
  it.each([
    ['<script>alert(1)</script>', '<script', 'alert'],
    ['<img src="cid:a@b" onerror="alert(1)">', 'onerror', 'alert'],
    ['<a href="javascript:alert(1)">link</a>', 'javascript', 'alert'],
    ['<a href="  JaVaScRiPt:alert(1)">link</a>', 'script:', 'alert'],
    ['<iframe src="https://x.test">inner</iframe>', '<iframe', 'inner'],
    ['<object data="x.swf">inner</object>', '<object', 'inner'],
    ['<embed src="x.swf">', '<embed', 'x.swf'],
    ['<meta http-equiv="refresh" content="0;url=https://x.test">', '<meta', 'x.test'],
    ['<link rel="stylesheet" href="https://x.test/a.css">', '<link', 'x.test'],
    ['<style>body{display:none}</style>', '<style', 'display'],
    ['<svg><style>.a{}</style><script>alert(1)</script></svg>', '<svg', 'alert'],
  ])('removes %s', (bad, tag, content) => {
    for (const html of [`<p>before</p>${bad}<p>after</p>`, `${bad}<p>before</p><p>after</p>`]) {
      const result = clean(html, true).html;
      expect(result.toLowerCase()).not.toContain(tag);
      expect(result).not.toContain(content);
      expect(result).toContain('<p>before</p>');
      expect(result).toContain('<p>after</p>');
    }
  });

  it('unwraps other elements and drops data, aria, id and class attributes', () => {
    const { html } = clean('<form action="https://x.test"><article id="a" class="b" data-x="1" aria-label="c"><p id="q" data-y="2">kept</p></article></form>');
    expect(html).toBe('<p>kept</p>');
  });

  it('keeps the email table layout and fonts', () => {
    const source =
      '<center><table width="600" height="10" border="0" cellpadding="4" cellspacing="0" bgcolor="#ffffff" align="center"><tbody><tr>' +
      '<td colspan="2" rowspan="1" valign="top"><font color="red" face="Arial" size="2">x</font></td></tr></tbody></table></center>';
    const before = parse(source).querySelectorAll('*');
    const after = parse(clean(source).html).querySelectorAll('*');
    const shape = (all: NodeListOf<Element>) => [...all].map((e) => [e.localName, ...[...e.attributes].map((a) => `${a.name}=${a.value}`).sort()]);
    expect(shape(after)).toEqual(shape(before));
  });

  it('keeps entities and non-ASCII text', () => {
    const { html } = clean('<p>&#232; è &nbsp;x 😀 &lt;b&gt; &amp;amp;</p>');
    expect(parse(html).textContent).toBe('è è \u00a0x 😀 <b> &amp;');
    expect(clean(html).html).toBe(html);
  });

  it.each(['https://x.test/a.png', 'HTTP://x.test/a.png', '//x.test/a.png', ' \\\\x.test/a.png', '/\\x.test/a.png', 'ht\ntps://x.test/a.png'])(
    'blocks the remote image %j',
    (url) => {
      const result = clean(`<img src="${url}" alt="A">`);
      const img = parse(result.html).querySelector('img')!;
      expect(img.hasAttribute('src')).toBe(false);
      expect(img.hasAttribute('data-blocked-src')).toBe(true);
      expect(result.blockedRemote).toBe(1);

      const shown = clean(`<img src="${url}" alt="A">`, true);
      expect(parse(shown.html).querySelector('img')!.hasAttribute('src')).toBe(true);
      expect(shown.blockedRemote).toBe(0);
    },
  );

  it.each(['/api/data/v9.2/accounts', 'a.png', 'data:text/html,x', 'javascript:alert(1)', 'file:///etc/passwd'])(
    'never loads the image %j',
    (url) => {
      expect(parse(clean(`<img src="${url}">`, true).html).querySelector('img')!.hasAttribute('src')).toBe(false);
    },
  );

  it('keeps data images and maps cid images through resolveCid', () => {
    const data = 'data:image/png;base64,iVBORw0KGgo=';
    const result = sanitizeHtml(`<img src="${data}"><img src="cid:x@y"><img src="CID:other">`, {
      allowRemote: false,
      resolveCid: (cid) => (cid === 'x@y' ? 'blob:resolved' : undefined),
    });
    expect([...parse(result.html).querySelectorAll('img')].map((i) => i.getAttribute('src'))).toEqual([data, 'blob:resolved', 'CID:other']);
    expect(result.blockedRemote).toBe(0);
  });

  it('adds target and rel to links', () => {
    const a = parse(clean('<a href="https://x.test/" target="_self" rel="opener">w</a>').html).querySelector('a')!;
    expect(a.getAttribute('target')).toBe('_blank');
    expect(a.getAttribute('rel')).toBe('noopener noreferrer');
    expect(a.getAttribute('href')).toBe('https://x.test/');
  });

  it('removes data URLs from links', () => {
    expect(clean('<a href="data:image/png;base64,AA==">x</a><a href="data:text/html,x">y</a>').html).not.toContain('data:');
  });

  it('keeps the layout CSS of received email', () => {
    const preheader = sanitizeHtml('<div style="display:none;max-height:0;overflow:hidden">preview</div>', { allowRemote: false });
    expect(preheader.html).toContain('display:none; max-height:0; overflow:hidden');
    expect(sanitizeHtml('<p style="background:#ff0000">x</p>', { allowRemote: false }).html).toContain('background:#ff0000');
  });

  it('blocks and counts a remote background image', () => {
    const result = sanitizeHtml('<p style="background:url(https://x/a.png)">x</p>', { allowRemote: false });
    expect(result.html).not.toContain('https://x/a.png');
    expect(result.blockedRemote).toBe(1);
  });

  it('keeps only the allowed style properties', () => {
    const { html } = clean('<p style="color: red; position: fixed; float: left; z-index: 9; font-family: \'a;b\'; margin-left: 2px">x</p>');
    expect(parse(html).querySelector('p')!.getAttribute('style')).toBe("color: red; font-family: 'a;b'; margin-left: 2px");
  });

  it.each([
    'border-image: url(https://x.test/a.png) 30',
    'border-image: URL( "//x.test/a.png" ) 30',
    'border-image: u\\72l(https://x.test/a.png) 30',
    'border-image: \\75\\72\\6c (https://x.test/a.png) 30',
    'border-image: image-set("https://x.test/a.png" 1x) 30',
    'border-image: url(cid:ok), url(https://x.test/a.png) 30',
    'border-image: url(https://x.test/a.png',
  ])('removes and counts the CSS request in %s', (style) => {
    const result = clean(`<p style='${style}'>x</p>`);
    expect(result.html).not.toContain('x.test');
    expect(result.blockedRemote).toBe(1);
  });

  it.each([
    'border-image: url(/relative.png) 30',
    'border-image: url(file:///c:/a.png) 30',
    'border-image: image-set("relative.png" 1x) 30',
    'border-image: url(/relative.png',
  ])('removes without counting the local CSS request in %s', (style) => {
    const result = clean(`<p style='${style}'>x</p>`);
    expect(result.html).not.toContain('url(');
    expect(result.html).not.toContain('relative');
    expect(result.blockedRemote).toBe(0);
  });

  it('keeps cid and data image CSS urls, and remote ones once allowed', () => {
    const local = 'border-image: url(data:image/png;base64,AA==) 30; border-image-source: url("cid:a")';
    expect(clean(`<p style='${local}'>x</p>`).blockedRemote).toBe(0);
    expect(parse(clean(`<p style='${local}'>x</p>`).html).querySelector('p')!.getAttribute('style')).toBe(local);
    expect(clean('<p style="border-image: url(https://x.test/a.png) 30">x</p>', true).html).toContain('x.test');
  });
});

describe('isHtml', () => {
  it.each([
    ['Ada <ada@x.test>', false],
    ['a < b', false],
    ['line1\nline2 > a', false],
    ['<img//src=x onerror=alert(1)>', true],
    ['<p>x</p>', true],
    ['<!-- c -->', true],
    ['Ada <ada@x.test> wrote <b>this</b>', true],
  ])('%j is %s', (value, expected) => {
    expect(isHtml(value)).toBe(expected);
    expect(isHtml(value)).toBe(expected);
  });
});

describe('toPlainText', () => {
  it('returns the text of the markup', () => {
    expect(toPlainText('<p>Hi&nbsp;<b>you</b></p>', 50)).toBe('Hi you');
    expect(toPlainText('<style>p{}</style><p>one</p><p>two<br>three</p><script>x()</script>', 50)).toBe('one two three');
  });

  it('keeps plain text, on one line', () => {
    expect(toPlainText('a < b\nAda <ada@x.test>', 50)).toBe('a < b Ada <ada@x.test>');
  });

  it('cuts at maxChars without splitting a character', () => {
    expect(toPlainText('<p>abcdef</p>', 3)).toBe('abc');
    expect(toPlainText('ab😀', 3)).toBe('ab');
  });
});
