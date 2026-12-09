import type { XrmApi } from '../../shell/api/client';
import { XrmError } from '../../shell/api/errors';
import type { SolutionPlan } from '../solutions/PlanDialog';

/** The solution component types the lock query takes (the server's `ComponentType`). */
export const LOCK_TYPE = { table: 1, column: 2, view: 26, form: 60, siteMap: 62, appModule: 80 } as const;

/** One open session of `GET /authoring/git/sessions`: `active`, `finishing` or `cancelling`. */
export interface OpenSession {
  solution: string;
  owner?: string | null;
  ownerId: string;
  startedOn: string;
  state: string;
}

/** The answer of `GET /authoring/git/locks/{componentType}/{objectId}`. */
export interface LockInfo {
  locked: boolean;
  solution?: string | null;
  owner?: string | null;
  /** True when the caller owns the session and may change the component (false while it is `cancelling`). */
  mine: boolean;
  /** The state of the session answered (`active`, `finishing`, `cancelling`); null when not locked. */
  state?: string | null;
}

/** The status of one session (`GET /authoring/git/sessions/{solution}`); only what the session bar shows. */
export interface SessionStatus {
  state: string;
  pending?: number;
  held?: number;
  failed?: number;
  lastError?: string | null;
  conflicts?: string[] | null;
}

/** The cancel plan: the solution plan of uninstall and promote, with what the cancel changes back and the head of main it was made from. */
export interface CancelPlan extends SolutionPlan {
  mainCommit: string;
}

const root = (solution: string) => `git/sessions/${encodeURIComponent(solution)}`;

async function read<T>(response: Response): Promise<T> {
  const text = await response.text();
  if (!text) throw new XrmError(response.status, response.statusText);
  return JSON.parse(text) as T;
}

export async function listSessions(api: XrmApi): Promise<OpenSession[]> {
  return read<OpenSession[]>(await api.authoring('GET', 'git/sessions'));
}

export async function lockOf(api: XrmApi, componentType: number, objectId: string): Promise<LockInfo> {
  return read<LockInfo>(await api.authoring('GET', `git/locks/${componentType}/${encodeURIComponent(objectId)}`));
}

/** The periodic refresh leaves the host lookup out (`checks=false`). */
export async function sessionStatus(api: XrmApi, solution: string): Promise<SessionStatus> {
  return read<SessionStatus>(await api.authoring('GET', `${root(solution)}?checks=false`));
}

export async function finishSession(api: XrmApi, solution: string, withConflicts: boolean): Promise<void> {
  await api.authoring('POST', `${root(solution)}/finish${withConflicts ? '?withConflicts=true' : ''}`);
}

export async function breakSession(api: XrmApi, solution: string): Promise<void> {
  await api.authoring('POST', `${root(solution)}/break`);
}

export async function cancelPlan(api: XrmApi, solution: string): Promise<CancelPlan> {
  return read<CancelPlan>(await api.authoring('GET', `${root(solution)}/cancel-plan`));
}

/**
 * Cancels the session with the plan the user saw: `mainCommit` lets the server detect that main moved since. A 409 carries the
 * fresh plan (`{error, plan}`): returned as `{ plan }` to be shown again; `undefined` when the cancel was done. A 409 without a plan
 * throws an {@link XrmError} with the server's message.
 */
export async function cancelSession(api: XrmApi, solution: string, plan: CancelPlan): Promise<{ plan: CancelPlan; message: string } | undefined> {
  const response = await api.authoring('POST', `${root(solution)}/cancel`, {
    body: JSON.stringify({
      expectedDataLoss: plan.dataLoss.map((l) => ({ table: l.table, column: l.column ?? null, rows: l.rows })),
      mainCommit: plan.mainCommit,
    }),
    contentType: 'application/json',
    acceptStatus: [409],
  });
  if (response.status !== 409) return undefined;
  const body = await read<{ error?: { code?: string; message?: string }; plan?: CancelPlan }>(response);
  const message = body.error?.message ?? response.statusText;
  // Only a changed plan (GitCancelPlanChangedException) carries a plan; any other 409 (a session that is not active, a lock) is an error.
  if (!body.plan) throw new XrmError(409, message, body.error?.code);
  return { plan: body.plan, message };
}
