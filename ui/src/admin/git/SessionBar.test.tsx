import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { App } from '../../shell/App';
import { en } from '../../shell/i18n/en';
import { server } from '../../test/server';
import { ADMIN_USER, API, signInAsAdministrator } from '../security/testSupport';
import { saveDevCredentials } from '../../shell/auth/devToken';

const OWNER = 'bbbbbbbb-0000-0000-0000-000000000002';
const CUSTOMIZER = '119f245c-3cc8-4b62-b31c-d1a046ced15d';
const MAIN = '0123456789abcdef0123456789abcdef01234567';

const session = (over: Record<string, unknown> = {}) => ({
  solution: 'Orbit', owner: 'Grace Hopper', ownerId: ADMIN_USER, startedOn: '2026-12-08T09:30:00Z', state: 'active', ...over,
});

let sessions: ReturnType<typeof session>[];
let posts: { path: string; body?: unknown }[];
let whoAmIRead: boolean;

function install() {
  server.use(
    http.get('*/authoring/git/sessions', () => HttpResponse.json(sessions)),
    http.get('*/authoring/git/sessions/:solution', () => HttpResponse.json({ solution: 'Orbit', state: 'active', pending: 2, held: 0, failed: 0 })),
    http.post('*/authoring/git/sessions/:solution/finish', ({ request }) => {
      posts.push({ path: new URL(request.url).pathname + new URL(request.url).search });
      return HttpResponse.json({ state: 'finishing' }, { status: 202 });
    }),
    http.post('*/authoring/git/sessions/:solution/break', ({ request }) => {
      posts.push({ path: new URL(request.url).pathname });
      return HttpResponse.json({ state: 'broken' });
    }),
  );
}

/** Signs in as a customizer who is not an administrator, with the given system user id. */
function signInAsCustomizer(userId: string) {
  signInAsAdministrator();
  saveDevCredentials({ signingKey: 'k'.repeat(40), objectId: userId, name: 'Linus Torvalds' });
  server.use(
    http.get(`${API}/WhoAmI`, () => {
      whoAmIRead = true;
      return HttpResponse.json({ UserId: userId });
    }),
    http.get(`${API}/systemuserrolescollection`, () => HttpResponse.json({ value: [{ roleid: CUSTOMIZER }] })),
    http.get(`${API}/roles`, () => HttpResponse.json({ value: [{ roleid: CUSTOMIZER, name: 'Role', roletemplateid: CUSTOMIZER }] })),
  );
}

beforeEach(() => {
  sessions = [];
  posts = [];
  whoAmIRead = false;
});
afterEach(() => sessionStorage.clear());

const bar = () => screen.findByRole('region', { name: en['git.bar.label'] });

describe('SessionBar', { timeout: 15_000 }, () => {
  it('is not shown without an open session', async () => {
    signInAsAdministrator();
    install();
    render(<App initialEntries={['/manage/solutions']} />);
    await screen.findByRole('heading', { name: en['nav.solutions'] });
    await waitFor(() => expect(screen.queryByRole('region', { name: en['git.bar.label'] })).not.toBeInTheDocument());
  });

  it('shows the solution, owner, queue and Finish and Cancel to the owner, but no Break', async () => {
    signInAsCustomizer(OWNER);
    sessions = [session({ ownerId: OWNER })];
    install();
    render(<App initialEntries={['/manage/solutions']} />);
    const region = await bar();
    expect(within(region).getByText(/Solution Orbit, edit session of Grace Hopper/)).toBeInTheDocument();
    expect(await within(region).findByText('Changes waiting: 2, held: 0, failed: 0')).toBeInTheDocument();
    expect(await within(region).findByRole('button', { name: en['git.bar.finish'] })).toBeInTheDocument();
    expect(within(region).getByRole('button', { name: en['git.bar.cancel'] })).toBeInTheDocument();
    expect(within(region).queryByRole('button', { name: en['git.bar.break'] })).not.toBeInTheDocument();
  });

  it('offers a user who is not the owner no action, and an administrator Finish, Cancel and Break', async () => {
    signInAsCustomizer(OWNER);
    sessions = [session()];
    install();
    const other = render(<App initialEntries={['/manage/solutions']} />);
    const region = await bar();
    await waitFor(() => expect(within(region).getByText(/Solution Orbit/)).toBeInTheDocument());
    // WhoAmI is read once the bar has a session; the queue line comes after the first status read, so the render has settled.
    await within(region).findByText('Changes waiting: 2, held: 0, failed: 0');
    await waitFor(() => expect(whoAmIRead).toBe(true));
    await act(async () => {
      for (let i = 0; i < 5; i++) await Promise.resolve(); // let the answer reach the bar's state
    });
    expect(within(region).queryByRole('button')).not.toBeInTheDocument();
    other.unmount();

    signInAsAdministrator();
    sessions = [session({ ownerId: OWNER })];
    render(<App initialEntries={['/manage/solutions']} />);
    const adminRegion = await bar();
    expect(within(adminRegion).getByRole('button', { name: en['git.bar.break'] })).toBeInTheDocument();
    expect(within(adminRegion).getByRole('button', { name: en['git.bar.finish'] })).toBeInTheDocument();
    expect(within(adminRegion).getByRole('button', { name: en['git.bar.cancel'] })).toBeInTheDocument();
  });

  it('Finish posts to the finish endpoint, Break asks first', async () => {
    signInAsAdministrator();
    sessions = [session()];
    install();
    const user = userEvent.setup();
    render(<App initialEntries={['/manage/solutions']} />);
    const region = await bar();
    await user.click(await within(region).findByRole('button', { name: en['git.bar.finish'] }));
    await waitFor(() => expect(posts).toEqual([{ path: '/authoring/git/sessions/Orbit/finish' }]));
    await user.click(within(region).getByRole('button', { name: en['git.bar.break'] }));
    const dialog = await screen.findByRole('dialog');
    expect(posts).toHaveLength(1);
    await user.click(within(dialog).getByRole('button', { name: en['git.bar.break.confirm'] }));
    await waitFor(() => expect(posts.map((p) => p.path)).toEqual(['/authoring/git/sessions/Orbit/finish', '/authoring/git/sessions/Orbit/break']));
  });
});

describe('Cancel of a session (plan dialog)', { timeout: 20_000 }, () => {
  const plan = (over: Record<string, unknown> = {}) => ({
    restored: ['Account Tier'],
    changed: [{ type: 60, name: 'Information' }],
    deleted: [{ type: 2, name: 'orb_notes' }],
    kept: [],
    dataLoss: [{ table: 'orb_ship', column: 'orb_notes', rows: 3 }],
    mainCommit: MAIN,
    ...over,
  });
  let bodies: { expectedDataLoss: unknown; mainCommit: string }[];
  let answer: () => Response;

  beforeEach(() => {
    bodies = [];
    signInAsAdministrator();
    sessions = [session()];
    install();
    answer = () => HttpResponse.json({ solution: 'Orbit', state: 'cancelled', plan: plan() });
    server.use(
      http.get('*/authoring/git/sessions/:solution/cancel-plan', () => HttpResponse.json(plan())),
      http.post('*/authoring/git/sessions/:solution/cancel', async ({ request }) => {
        bodies.push((await request.json()) as (typeof bodies)[number]);
        return answer();
      }),
    );
  });

  it('lists what changed, blocks the confirm until the data loss is acknowledged, and posts the mainCommit of the plan shown', async () => {
    const user = userEvent.setup();
    render(<App initialEntries={['/manage/solutions']} />);
    await user.click(await within(await bar()).findByRole('button', { name: en['git.bar.cancel'] }));
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText('Changed back to the bound branch (1)')).toBeInTheDocument();
    expect(within(dialog).getByText('Information (Form)')).toBeInTheDocument();
    expect(within(dialog).getByText('Added back from the bound branch (1)')).toBeInTheDocument();
    expect(within(dialog).getByText('Account Tier')).toBeInTheDocument();
    const confirm = within(dialog).getByRole('button', { name: en['git.cancel.confirm'] });
    expect(confirm).toBeDisabled();
    await user.click(within(dialog).getByRole('checkbox'));
    expect(confirm).toBeEnabled();
    await user.click(confirm);
    await waitFor(() => expect(bodies).toEqual([{ expectedDataLoss: [{ table: 'orb_ship', column: 'orb_notes', rows: 3 }], mainCommit: MAIN }]));
  });

  it('on a 409 shows the fresh plan again, to be acknowledged again', async () => {
    const MOVED = 'f'.repeat(40);
    answer = () =>
      HttpResponse.json(
        { error: { code: '0x80040203', message: 'The bound branch moved.' }, plan: plan({ mainCommit: MOVED, restored: ['Account Tier', 'Ship Class'] }) },
        { status: 409 },
      );
    const user = userEvent.setup();
    render(<App initialEntries={['/manage/solutions']} />);
    await user.click(await within(await bar()).findByRole('button', { name: en['git.bar.cancel'] }));
    const dialog = await screen.findByRole('dialog');
    await user.click(await within(dialog).findByRole('checkbox'));
    await user.click(within(dialog).getByRole('button', { name: en['git.cancel.confirm'] }));
    expect(await within(dialog).findByText('Added back from the bound branch (2)')).toBeInTheDocument();
    expect(within(dialog).getByRole('checkbox')).not.toBeChecked();
    expect(within(dialog).getByRole('button', { name: en['git.cancel.confirm'] })).toBeDisabled();
    answer = () => HttpResponse.json({ solution: 'Orbit', state: 'cancelled', plan: plan() });
    await user.click(within(dialog).getByRole('checkbox'));
    await user.click(within(dialog).getByRole('button', { name: en['git.cancel.confirm'] }));
    await waitFor(() => expect(bodies.map((b) => b.mainCommit)).toEqual([MAIN, MOVED]));
  });

  it('on a 409 without a plan shows the server message and reads the plan again, with no stuck spinner', async () => {
    answer = () => HttpResponse.json({ error: { code: '0x80040203', message: 'The edit session is not active.' } }, { status: 409 });
    const user = userEvent.setup();
    render(<App initialEntries={['/manage/solutions']} />);
    await user.click(await within(await bar()).findByRole('button', { name: en['git.bar.cancel'] }));
    const dialog = await screen.findByRole('dialog');
    await user.click(await within(dialog).findByRole('checkbox'));
    await user.click(within(dialog).getByRole('button', { name: en['git.cancel.confirm'] }));
    expect(await screen.findByText('The edit session is not active.')).toBeInTheDocument();
    // The plan is read again (the dialog is not left on a spinner) and has to be acknowledged again.
    expect(await within(dialog).findByText('Added back from the bound branch (1)')).toBeInTheDocument();
    expect(within(dialog).queryByRole('progressbar')).not.toBeInTheDocument();
    expect(within(dialog).getByRole('checkbox')).not.toBeChecked();
  });
});
