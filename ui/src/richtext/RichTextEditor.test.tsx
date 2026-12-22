import { FluentProvider, webLightTheme } from '@fluentui/react-components';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { RichTextEditor } from './RichTextEditor';

function Harness({ initial, onChange, disabled = false }: { initial: string; onChange: (html: string) => void; disabled?: boolean }) {
  const [value, setValue] = useState(initial);
  return (
    <FluentProvider theme={webLightTheme}>
      <RichTextEditor ariaLabel="Body" value={value} disabled={disabled} onChange={(v) => { setValue(v); onChange(v); }} />
      <button type="button">outside</button>
    </FluentProvider>
  );
}

function show(initial: string, disabled = false) {
  const onChange = vi.fn<(html: string) => void>();
  const view = render(<Harness initial={initial} onChange={onChange} disabled={disabled} />);
  const box = () => screen.getByRole('textbox', { name: 'Body' });
  const last = () => onChange.mock.calls.at(-1)?.[0];
  return { ...view, box, onChange, last };
}

const leave = () => userEvent.click(screen.getByRole('button', { name: 'outside' }));

function selectText(element: Element) {
  const range = document.createRange();
  range.selectNodeContents(element);
  const selection = window.getSelection()!;
  selection.removeAllRanges();
  selection.addRange(range);
  fireEvent(document, new Event('selectionchange'));
}

function paste(target: Element, type: string, data: string) {
  fireEvent.paste(target, {
    clipboardData: { items: [{ kind: 'string', type, getAsString: (done: (s: string) => void) => done(data) }], types: [type] },
  });
}

// jsdom has no layout: RoosterJS measures the caret to scroll it into view after a paste.
Range.prototype.getBoundingClientRect ??= () => new DOMRect();
Range.prototype.getClientRects ??= () => [] as unknown as DOMRectList;

const parse = (html: string) => new DOMParser().parseFromString(html, 'text/html').body;

describe('RichTextEditor', () => {
  it('labels every toolbar button', () => {
    show('');
    const toolbar = within(screen.getByRole('toolbar', { name: 'Formatting' }));
    for (const name of [
      'Bold', 'Italic', 'Underline', 'Font size', 'Text color', 'Bulleted list', 'Numbered list', 'Increase indent',
      'Decrease indent', 'Align left', 'Center', 'Align right', 'Link', 'Clear formatting', 'HTML source',
    ])
      expect(toolbar.getByRole('button', { name })).toBeInTheDocument();
  });

  it('loads HTML as rendered content, and plain text with its line breaks, without reporting a change', async () => {
    const first = show('<p>Hi <b>you</b></p><script>alert(1)</script>');
    expect(first.box().querySelector('b')).toHaveTextContent('you');
    expect(first.box().innerHTML).not.toContain('script');
    await userEvent.click(first.box());
    await leave();
    expect(first.onChange).not.toHaveBeenCalled();
    first.unmount();

    const second = show('a < b\n\nAda <ada@x.test>');
    const lines = [...second.box().children].map((e) => e.textContent);
    expect(lines).toEqual(['a < b', '', 'Ada <ada@x.test>']);
  });

  it('reports typed text, and bold from the toolbar, when focus leaves', async () => {
    const { box, last } = show('<p>Hello</p>');
    await userEvent.click(box());
    selectText(box().querySelector('p, div')!);
    await userEvent.click(screen.getByRole('button', { name: 'Bold' }));
    await leave();
    await waitFor(() => expect(last()).toMatch(/<b>|font-weight/));
    expect(parse(last()!).textContent).toBe('Hello');
  });

  it('reports typing while the editor still has focus, so that a save sends it', async () => {
    const { box, last } = show('');
    box().innerHTML = '<div>typed</div>';
    fireEvent.input(box());
    await waitFor(() => expect(parse(last() ?? '').textContent).toBe('typed'));
  });

  it('keeps the quoted original, its cid images and its blocked remote images', async () => {
    const quoted =
      '<p>x</p><blockquote><table border="1"><tbody><tr><td>cell</td></tr></tbody></table>' +
      '<img src="cid:logo@x"><img src="https://x.test/a.png"></blockquote>';
    const { box, last } = show(quoted);
    // Nothing remote loads in the editor.
    expect(box().innerHTML).not.toMatch(/ src="https:/);
    box().querySelector('p')!.textContent = 'edited';
    fireEvent.input(box());
    await userEvent.click(box());
    await leave();
    await waitFor(() => expect(last()).toBeDefined());
    const body = parse(last()!);
    expect(body.textContent).toContain('edited');
    expect(body.querySelector('table')?.textContent).toBe('cell');
    expect([...body.querySelectorAll('img')].map((i) => i.getAttribute('src'))).toEqual(['cid:logo@x', 'https://x.test/a.png']);
    expect(last()).not.toContain('data-blocked');
  });

  it('shows the HTML source and applies edits back', async () => {
    const { box, last } = show('<p>one</p>');
    await userEvent.click(screen.getByRole('button', { name: 'HTML source' }));
    const source = screen.getByRole('textbox', { name: 'Body' });
    expect(source.tagName).toBe('TEXTAREA');
    expect(source).toHaveValue('<p>one</p>');
    expect(screen.getByRole('button', { name: 'Bold' })).toBeDisabled();
    fireEvent.change(source, { target: { value: '<p><i>two</i></p><script>alert(1)</script>' } });
    expect(last()).toBe('<p><i>two</i></p>');
    await userEvent.click(screen.getByRole('button', { name: 'HTML source' }));
    expect(box().querySelector('i')).toHaveTextContent('two');
  });

  it('never lets a pasted script or event handler reach the value', async () => {
    const { box, last } = show('<p>start</p>');
    await userEvent.click(box());
    paste(box(), 'text/html', '<html><body><p onclick="steal()">pasted<script>alert(1)</script></p><img src="x" onerror="alert(2)"><img src="https://x.test/t.png"></body></html>');
    await waitFor(() => expect(box()).toHaveTextContent('pasted'));
    await leave();
    await waitFor(() => expect(last()).toContain('pasted'));
    expect(last()).not.toMatch(/script|alert|onclick|onerror|steal/);
    expect(box().innerHTML).not.toMatch(/script|onclick|onerror/);
    // Only the sanitizing of the paste keeps a remote image from loading while it is edited.
    expect(box().innerHTML).not.toMatch(/ src="https:/);
  });

  it('keeps the address of a remote image pasted from the editor itself', async () => {
    const { box, last } = show('');
    await userEvent.click(box());
    paste(box(), 'text/html', '<p>copied<img data-blocked-src="https://x/a.png"></p>');
    await waitFor(() => expect(box()).toHaveTextContent('copied'));
    expect(box().innerHTML).not.toMatch(/ src="https:/);
    await leave();
    await waitFor(() => expect(parse(last() ?? '').querySelector('img')?.getAttribute('src')).toBe('https://x/a.png'));
  });

  it('keeps a pasted data image', async () => {
    const { box, last } = show('');
    await userEvent.click(box());
    paste(box(), 'text/html', '<img src="data:image/png;base64,iVBORw0KGgo=">');
    await waitFor(() => expect(box().querySelector('img')).not.toBeNull());
    await leave();
    await waitFor(() => expect(last()).toContain('data:image/png;base64,iVBORw0KGgo='));
  });

  it('reports an emptied body as empty', async () => {
    const { box, last } = show('<p>gone</p>');
    box().innerHTML = '<div><br></div>';
    fireEvent.input(box());
    await waitFor(() => expect(last()).toBe(''));
  });

  it('replaces its content when the value changes from outside', () => {
    const view = (value: string) => (
      <FluentProvider theme={webLightTheme}>
        <RichTextEditor ariaLabel="Body" value={value} disabled={false} onChange={() => {}} />
      </FluentProvider>
    );
    const { rerender } = render(view('<p>a</p>'));
    rerender(view('<p>b</p>'));
    expect(screen.getByRole('textbox', { name: 'Body' })).toHaveTextContent('b');
  });

  it('makes a link from the link dialog, refusing a script address', async () => {
    const { box, last } = show('<p>site</p>');
    await userEvent.click(box());
    selectText(box().querySelector('p, div')!);
    await userEvent.click(screen.getByRole('button', { name: 'Link' }));
    const address = screen.getByRole('textbox', { name: 'Address' });
    await userEvent.type(address, 'javascript:alert(1)');
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled();
    await userEvent.clear(address);
    await userEvent.type(address, 'example.org');
    await userEvent.click(screen.getByRole('button', { name: 'Apply' }));
    await waitFor(() => expect(parse(last() ?? '').querySelector('a')?.getAttribute('href')).toBe('https://example.org'));
  });

  it('cannot be edited while disabled', () => {
    const { box } = show('<p>a</p>', true);
    expect(box()).toHaveAttribute('contenteditable', 'false');
    expect(screen.getByRole('button', { name: 'Bold' })).toBeDisabled();
  });
});

describe('RichTextEditor with a large body', () => {
  const large = `<p>${'x'.repeat(210 * 1024)}</p>`;

  function showLarge() {
    const onChange = vi.fn<(html: string) => void>();
    const onDirty = vi.fn<(flush: () => void) => void>();
    const view = render(
      <FluentProvider theme={webLightTheme}>
        <RichTextEditor ariaLabel="Body" value={large} disabled={false} onChange={onChange} onDirty={onDirty} />
      </FluentProvider>,
    );
    const box = () => screen.getByRole('textbox', { name: 'Body' });
    const type = (text: string) => {
      box().querySelector('p')!.textContent = text;
      fireEvent.input(box());
    };
    return { ...view, box, type, onChange, onDirty };
  }

  const later = () => new Promise((done) => setTimeout(done, 700));
  const large2 = 'y'.repeat(210 * 1024);

  it('says it is dirty on the first change and reports nothing while typed, until asked', async () => {
    const { type, onChange, onDirty } = showLarge();
    type(large2);
    type(`${large2}z`);
    await later();
    expect(onDirty).toHaveBeenCalledTimes(1);
    expect(onChange).not.toHaveBeenCalled();
    onDirty.mock.calls[0][0]();
    expect(onChange).toHaveBeenCalledTimes(1);
    expect(onChange.mock.calls[0][0]).toContain('yz');
  });

  it('reports what was not reported when it is removed without a blur', () => {
    const { type, unmount, onChange } = showLarge();
    type(large2);
    unmount();
    expect(onChange).toHaveBeenCalledTimes(1);
    expect(onChange.mock.calls[0][0]).toContain(large2);
  });

  it('reports the HTML source on toggle, not on each keystroke', () => {
    const { onChange, onDirty } = showLarge();
    fireEvent.click(screen.getByRole('button', { name: 'HTML source' }));
    const source = screen.getByRole('textbox', { name: 'Body' });
    fireEvent.change(source, { target: { value: `<p>${large2}</p>` } });
    fireEvent.change(source, { target: { value: `<p>${large2}!</p>` } });
    expect(onDirty).toHaveBeenCalledTimes(1);
    expect(onChange).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'HTML source' }));
    expect(onChange).toHaveBeenCalledTimes(1);
    expect(onChange.mock.calls[0][0]).toBe(`<p>${large2}!</p>`);
  });
});
