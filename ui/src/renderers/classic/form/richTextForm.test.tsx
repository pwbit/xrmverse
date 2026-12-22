import { fireEvent, screen, waitFor } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { attr } from '../../../admin/tables/testAttrs';
import { contextOf, field, RECORD_ID, renderForm, simpleForm } from './formTestSupport';

const body = attr('xv_body', { kind: 'memo', format: 'RichText', displayName: 'Body', maxLength: 1073741823 });
const large = `<p>${'x'.repeat(210 * 1024)}</p>`;

describe('a large rich text body on a form', () => {
  it('is sent by a save that comes while the editor still has focus', async () => {
    const { sent } = renderForm(simpleForm([field('xv_body')]), contextOf([body], { xv_projectid: RECORD_ID, xv_body: large }));
    const box = await screen.findByRole('textbox', { name: /xv_body label/ });
    box.querySelector('p')!.textContent = `${'y'.repeat(210 * 1024)}`;
    fireEvent.input(box);
    // fireEvent moves no focus: nothing blurs the editor.
    fireEvent.click(screen.getByRole('button', { name: 'Save now' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(JSON.stringify(sent[0].body)).toContain('yyyy');
  });
});
