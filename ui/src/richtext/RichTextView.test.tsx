import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { RichTextView } from './RichTextView';

function view(value: string, resolveCid?: (cid: string) => string | undefined) {
  const result = render(<RichTextView value={value} resolveCid={resolveCid} />);
  const shadow = () => result.container.querySelector('[data-testid="richtext"]')!.shadowRoot!;
  return { ...result, shadow };
}

/**
 * A body as Outlook writes it, at least `size` characters long: Office XML in a conditional comment and a style sheet in
 * the head, then blocks of MsoNormal paragraphs, a list with its `<![if !supportLists]>` bullets and a table.
 */
function outlookBody(size: number): string {
  const head =
    `<head><!--[if gte mso 9]><xml>${'<o:shapedefaults v:ext="edit" spidmax="1026"/>'.repeat(200)}</xml><![endif]-->` +
    `<style>${'p.MsoNormal, li.MsoNormal, div.MsoNormal { margin: 0cm; font-size: 11.0pt; }\n'.repeat(500)}</style></head>`;
  const font = 'font-size:10.0pt;font-family:&quot;Segoe UI&quot;,sans-serif;color:#1F497D';
  const text = (sentences: number) =>
    `<span style="${font}">${'Lorem ipsum dolor sit amet, consectetur adipiscing elit. '.repeat(sentences)}<o:p></o:p></span>`;
  const paragraph =
    '<p class="MsoNormal" style="margin:0cm;margin-bottom:.0001pt;mso-fareast-language:EN-US">' + `${text(8)}</p>`;
  const item =
    '<p class="MsoListParagraph" style="text-indent:-18.0pt;mso-list:l0 level1 lfo1">' +
    '<![if !supportLists]><span style="font-family:Symbol;mso-list:Ignore">·' +
    '<span style="font:7.0pt &quot;Times New Roman&quot;">&nbsp;&nbsp;&nbsp;&nbsp; </span></span><![endif]>' +
    `${text(2)}</p>`;
  const cell =
    '<td width="200" valign="top" style="width:150.0pt;border:solid windowtext 1.0pt;mso-border-alt:solid windowtext .5pt;padding:0cm 5.4pt 0cm 5.4pt">' +
    `<p class="MsoNormal">${text(1)}</p></td>`;
  const table =
    '<table class="MsoTableGrid" border="1" cellspacing="0" cellpadding="0" style="border-collapse:collapse;mso-yfti-tbllook:1184">' +
    `${`<tr style="mso-yfti-irow:0">${cell.repeat(3)}</tr>`.repeat(3)}</table>`;
  const block = paragraph.repeat(3) + item.repeat(4) + table;
  const body = block.repeat(Math.ceil((size - head.length) / block.length));
  return `<html xmlns:o="urn:schemas-microsoft-com:office:office">${head}<body lang="IT"><div class="WordSection1">${body}</div></body></html>`;
}

describe('RichTextView', () => {
  it('renders markup inside a shadow root', () => {
    const { shadow, container } = view('<p><b>bold</b></p>');
    expect(shadow().querySelector('b')).toHaveTextContent('bold');
    expect(container.querySelector('b')).toBeNull();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('shows plain text with its line breaks', () => {
    const { shadow } = view('a\nAda <ada@x.test> & b');
    const body = shadow().querySelector<HTMLElement>('div')!;
    expect(body.textContent).toBe('a\nAda <ada@x.test> & b');
    expect(body.style.whiteSpace).toBe('pre-wrap');
    expect(body.childElementCount).toBe(0);
  });

  it('does not let message CSS reach the application', () => {
    const { shadow } = view('<style>body{display:none}</style><div style="position:fixed; top:0">x</div>');
    expect(getComputedStyle(document.body).display).not.toBe('none');
    expect(document.body).toBeVisible();
    expect(shadow().innerHTML).not.toContain('display:none');
    expect(shadow().innerHTML).not.toContain('fixed');
  });

  it('keeps entities and non-ASCII text', () => {
    const { shadow } = view('<p>&#232;&nbsp;😀</p>');
    expect(shadow().querySelector('p')!.textContent).toBe('è\u00a0😀');
  });

  it('blocks remote images until "Show images" is clicked, for that value only', async () => {
    const html = '<img src="https://x.test/a.png">';
    const { shadow, rerender } = view(html);
    expect(shadow().querySelector('img')!.hasAttribute('src')).toBe(false);

    await userEvent.click(screen.getByRole('button', { name: 'Show images' }));
    expect(shadow().querySelector('img')!.getAttribute('src')).toBe('https://x.test/a.png');
    expect(screen.queryByRole('button', { name: 'Show images' })).toBeNull();

    rerender(<RichTextView value='<img src="https://x.test/b.png">' />);
    expect(shadow().querySelector('img')!.hasAttribute('src')).toBe(false);
  });

  it('resolves cid images', () => {
    const { shadow } = view('<img src="cid:a">', () => 'blob:a');
    expect(shadow().querySelector('img')!.getAttribute('src')).toBe('blob:a');
  });

  // The goal is that the form never freezes. The bound is wall clock under jsdom, which is several times slower than a
  // browser and shares the machine with the other test files: well above what is measured, well below a freeze that
  // grows with the square of the size.
  it('renders a 2 MB Outlook body without freezing', { timeout: 60_000 }, () => {
    const html = outlookBody(2 * 1024 * 1024);
    expect(html.length).toBeGreaterThanOrEqual(2 * 1024 * 1024);

    // jsdom's HTML parser, warmed up: its first large document measures the JavaScript engine compiling it.
    new DOMParser().parseFromString(html, 'text/html');

    const started = performance.now();
    const { shadow } = view(html);
    const elapsed = performance.now() - started;

    expect(shadow().querySelectorAll('table').length).toBeGreaterThan(100);
    expect(shadow().querySelectorAll('p').length).toBeGreaterThan(900);
    expect(elapsed).toBeLessThan(5000);
  });
});
