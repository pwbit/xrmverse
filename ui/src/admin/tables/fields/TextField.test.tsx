import { FluentProvider, webLightTheme } from '@fluentui/react-components';
import { render, screen, waitFor } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mockApps } from '../../../apps/testSupport';
import { Providers } from '../../../renderers/classic/form/formTestSupport';
import { server } from '../../../test/server';
import { onPath } from '../../security/testSupport';
import { attr } from '../testAttrs';
import { TextField } from './TextField';
import type { FieldContext } from './fieldProps';

const context: FieldContext = { table: 'xv_project', lookups: [], globalChoices: {} };

describe('TextField', () => {
  it('lets the user drag a multiline text field taller', () => {
    const column = attr('xv_notes', { kind: 'memo', typeName: 'Memo', displayName: 'Notes' });
    render(
      <FluentProvider theme={webLightTheme}>
        <TextField attr={column} value="a" disabled={false} context={context} onChange={() => {}} />
      </FluentProvider>,
    );
    expect(getComputedStyle(screen.getByRole('textbox', { name: 'Notes' })).resize).toBe('vertical');
  });

  const rich = attr('description', { kind: 'memo', typeName: 'Memo', displayName: 'Description', format: 'RichText' });
  const shadow = () => screen.getByTestId('richtext').shadowRoot!;

  function show(column: typeof rich, value: string, disabled: boolean, fieldContext: FieldContext = context) {
    render(
      <Providers>
        <TextField attr={column} value={value} disabled={disabled} context={fieldContext} onChange={() => {}} />
      </Providers>,
    );
  }

  beforeEach(() => void mockApps());

  it('shows a read-only rich text memo rendered, not as source', async () => {
    show(rich, '<p>Hi <b>you</b></p>', true);
    await waitFor(() => expect(screen.getByTestId('richtext').shadowRoot?.querySelector('b')?.textContent).toBe('you'));
    expect(shadow().textContent).not.toContain('<b>');
    expect(screen.queryByRole('textbox')).toBeNull();
    expect(screen.getByRole('group', { name: 'Description' })).toBeInTheDocument();
  });

  it('keeps the text area for another memo format', async () => {
    show(attr('xv_notes', { kind: 'memo', typeName: 'Memo', displayName: 'Notes', format: 'TextArea' }), '<b>x</b>', true);
    expect(await screen.findByRole('textbox', { name: 'Notes' })).toHaveValue('<b>x</b>');
  });

  it('edits a writable rich text memo in the rich text editor', async () => {
    show(rich, '<b>y</b>', false);
    const box = await screen.findByRole('textbox', { name: 'Description' });
    // The editor fills its content after it mounts: wait for it rather than reading it at once.
    await waitFor(() => expect(box.querySelector('b')).toHaveTextContent('y'));
    expect(screen.getByRole('toolbar')).toBeInTheDocument();
  });

  it('keeps the editor, not editable, while the form is busy', async () => {
    const view = (busy: boolean) => (
      <Providers>
        <TextField attr={rich} value="<b>y</b>" disabled={busy} readOnly={false} context={context} onChange={() => {}} />
      </Providers>
    );
    const { rerender } = render(view(false));
    const box = await screen.findByRole('textbox', { name: 'Description' });
    rerender(view(true));
    expect(screen.getByRole('textbox', { name: 'Description' })).toBe(box);
    expect(box).toHaveAttribute('contenteditable', 'false');
    expect(screen.queryByTestId('richtext')).toBeNull();
  });

  it('shows the inline images of an email from its attachments', async () => {
    URL.createObjectURL = vi.fn(() => 'blob:inline');
    URL.revokeObjectURL = vi.fn();
    const id = 'f0000000-0000-0000-0000-000000000001';
    server.use(
      http.get('*/api/data/v9.2/activitymimeattachments', () =>
        HttpResponse.json({ value: [{ activitymimeattachmentid: id, attachmentcontentid: 'img1@x', mimetype: 'image/png' }] }),
      ),
      onPath('get', `activitymimeattachments(${id})`, () => HttpResponse.json({ body: btoa('x'), mimetype: 'image/png' })),
    );
    show(rich, '<img src="cid:img1@x">', true, { ...context, table: 'email', record: { set: 'emails', id: 'eeeeeeee-0000-0000-0000-000000000001', data: {} } });
    await waitFor(() => expect(screen.getByTestId('richtext').shadowRoot?.querySelector('img')?.getAttribute('src')).toBe('blob:inline'));
  });
});
