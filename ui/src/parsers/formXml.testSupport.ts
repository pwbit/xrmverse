// Helpers shared by formXml.test.ts and the tests on the forms of the reference solution export (kept out of the public
// copy of the repository, see eng/public-export/manifest.txt).
import type { Cell, FormModel } from '../model/form';
import { parseFormXml } from './formXml';

/** A systemform row with the form XML <paramref formxml>: a project main form of the demo_ sample unless overridden. */
export function parseForm(name: string, formxml: string, over: Record<string, unknown> = {}): FormModel {
  return parseFormXml({
    systemformid: '{00000000-0000-0000-0000-000000000001}',
    name: name,
    objecttypecode: 'demo_project',
    type: 2,
    isdefault: false,
    formxml,
    ...over,
  });
}

export const allCells = (f: FormModel): Cell[] =>
  f.tabs.flatMap((t) =>
    t.columns.flatMap((c) => c.sections.flatMap((s) => s.rows.flatMap((r) => r))),
  );

export const wrap = (cell: string, extra = '') =>
  `<form><tabs><tab name="t"><labels/><columns><column width="100%"><sections><section name="s" columns="1"><labels/><rows><row>${cell}</row></rows></section></sections></column></columns></tab></tabs>${extra}</form>`;

export const rowOf = (formxml: string) =>
  parseFormXml({
    systemformid: 'x',
    name: 'x',
    objecttypecode: 'account',
    type: 2,
    isdefault: undefined,
    formxml,
  });
