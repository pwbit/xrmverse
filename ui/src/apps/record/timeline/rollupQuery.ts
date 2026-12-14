import type { XrmApi } from '../../../shell/api/client';
import { XrmError } from '../../../shell/api/errors';
import {
  activityConditions,
  and,
  fetchFilter,
  notOverdue,
  overdue,
  queriesActivities,
  type Cond,
  type TimelineFilters,
  type TimelineRollup,
  type TimelineScope,
} from './filters';
import type { TimelineItem } from './timelineQuery';

/**
 * X.19b: the timeline's activities through the action `xrmverse_RetrieveActivityRollup` (X.19a), when the form's timeline has a
 * rollup profile and the user keeps related activities on ({@link TimelineScope.rollup}). The action's scope (the record and
 * the records the profile reaches, read as the user) replaces the regarding condition; every other condition of the timeline's
 * filters is sent as its `Filter`, the same tree as the direct queries. Notes and posts never come from here.
 */

export const ROLLUP_ACTION = 'xrmverse_RetrieveActivityRollup';

/** The most overdue activities the overdue group shows. */
export const OVERDUE_LIMIT = 50;

const FV = '@OData.Community.Display.V1.FormattedValue';
const ANNOTATIONS = { Prefer: 'odata.include-annotations="*"' };
/** The start of the action's T-Cursor text (expired, changed request or another user). */
const CURSOR_INVALID = 'The cursor is not valid for this request';

type Row = Record<string, unknown>;

interface RollupResponse {
  Activities?: Row[];
  NextCursor?: string | null;
  Coverage?: { LimitReached?: boolean | null; HasMore?: boolean | null };
  Counts?: Record<string, { Count?: number | null; Groups?: Row[] | null } | undefined>;
}

const str = (v: unknown) => (typeof v === 'string' ? v : undefined);
const num = (v: unknown) => (typeof v === 'number' ? v : undefined);

/** One activity of the action's answer as a timeline item, with the record it is regarding. */
function rollupItem(r: Row): TimelineItem {
  const regarding = (r.Regarding ?? undefined) as { LogicalName?: unknown; Id?: unknown } | undefined;
  const item: TimelineItem = {
    kind: 'activity',
    id: String(r.ActivityId),
    table: str(r.ActivityTypeCode) ?? '',
    title: str(r.Subject) ?? '',
    body: str(r.Description),
    modifiedOn: String(r.ModifiedOn),
    scheduledEnd: str(r.ScheduledEnd),
    stateCode: num(r.StateCode),
    statusCode: num(r.StatusCode),
    statusLabel: str(r[`StatusCode${FV}`]),
    ownerId: str(r.OwnerId),
    ownerName: str(r[`OwnerId${FV}`]),
    regardingId: str(regarding?.Id),
    regardingTable: str(regarding?.LogicalName),
    regardingName: str(r.RegardingName),
  };
  return Object.fromEntries(Object.entries(item).filter(([, v]) => v !== undefined)) as unknown as TimelineItem;
}

function rollupOf(scope: TimelineScope): TimelineRollup {
  if (!scope.rollup) throw new Error('The timeline scope has no activity rollup.');
  return scope.rollup;
}

/** The parameters every call has: the record, the profile and the mode. */
function base(scope: TimelineScope): Row {
  const r = rollupOf(scope);
  return { Target: { '@odata.type': `Microsoft.Dynamics.CRM.${r.table}`, [r.idAttribute]: scope.recordId }, Profile: r.profile, Mode: r.mode };
}

/** The activity conditions of `g` without the regarding one, as a FetchXML `<filter>`; undefined when there is none. */
function filterOf(g: TimelineFilters, scope: TimelineScope, now: Date, ...more: Cond[]): string | undefined {
  const c = and(activityConditions(g, scope, now, { regarding: false }), ...more);
  return c.kind === 'and' && c.items.length === 0 ? undefined : fetchFilter(c);
}

async function call(api: XrmApi, body: Row): Promise<RollupResponse> {
  const result = await api.post<RollupResponse>(ROLLUP_ACTION, body, ANNOTATIONS);
  return result.body ?? {};
}

/** Whether `e` is the action's refusal of a cursor (expired after an hour, another request or another user): start again without one. */
export function isExpiredRollupCursor(e: unknown): boolean {
  return e instanceof XrmError && e.status === 400 && e.serverMessage.startsWith(CURSOR_INVALID);
}

/**
 * One page of the rollup activities matching `f`, by `modifiedon` in the order of `f.sort`, `pageSize` rows. `cursor` is the
 * previous page's (the action binds it to the whole request, so the page size and the filters, `now` included, must not
 * change). No `cursor` in the result: nothing more. `limitReached`: the profile's limit of related records was reached.
 * `excludeOverdue` leaves out the overdue activities, as {@link loadRollupOverdue} reads them. An expired cursor throws the
 * action's 400 ({@link isExpiredRollupCursor}); any other refusal (unknown profile, mode not allowed) is thrown as it is.
 */
export async function loadRollupPage(
  api: XrmApi,
  scope: TimelineScope,
  f: TimelineFilters,
  cursor: string | undefined,
  now: Date,
  pageSize: number,
  excludeOverdue: boolean,
): Promise<{ items: TimelineItem[]; cursor?: string; limitReached: boolean }> {
  const filter = filterOf(f, scope, now, ...(excludeOverdue ? [notOverdue(now)] : []));
  const body = await call(api, {
    ...base(scope),
    ...(filter ? { Filter: filter } : {}),
    Order: f.sort === 'asc' ? 'modifiedon asc' : 'modifiedon desc',
    PageSize: pageSize,
    ...(cursor ? { Cursor: cursor } : {}),
  });
  const items = (body.Activities ?? []).map(rollupItem);
  const limitReached = body.Coverage?.LimitReached === true;
  return body.NextCursor ? { items, cursor: body.NextCursor, limitReached } : { items, limitReached };
}

/**
 * The overdue rollup activities matching `f`, by `scheduledend` ascending: the server's default page (at most
 * {@link OVERDUE_LIMIT}), and whether more exist.
 */
export async function loadRollupOverdue(
  api: XrmApi,
  scope: TimelineScope,
  f: TimelineFilters,
  now: Date,
): Promise<{ items: TimelineItem[]; more: boolean; limitReached: boolean }> {
  // `overdue(now)` has `scheduledend lt now`, so the rows are those `scheduledend asc` reads (it adds `scheduledend not-null`).
  const body = await call(api, {
    ...base(scope),
    Filter: filterOf(f, scope, now, overdue(now)),
    Order: 'scheduledend asc',
    // No PageSize (R5): the server default is min(50, the profile's maxPageSize); a PageSize above that maxPageSize is a 400.
  });
  return {
    items: (body.Activities ?? []).slice(0, OVERDUE_LIMIT).map(rollupItem),
    more: body.Coverage?.HasMore === true || !!body.NextCursor,
    limitReached: body.Coverage?.LimitReached === true,
  };
}

/** The activity parts of the timeline's counts (see `loadCounts`), and whether the profile's limit was reached. */
export interface RollupCounts {
  activities: number;
  overdue: number;
  mine: number;
  byType: Record<string, number>;
  byReason: { type: string; value: number; label: string; count: number }[];
  limitReached: boolean;
}

/**
 * The activity counts of the timeline, faceted as the direct ones are (Activities ignores the record type, Overdue replaces the
 * status, Mine sets the owner, the types ignore the type, the reasons ignore the reason), in one call of the action: one keyed
 * count each, its facet in its own `Filter` (the action applies `ActivityTypes` and the dates to every count, so none is sent),
 * with no page (`PageSize` 0). A facet no activity can match is not asked and counts 0; with none left, no call.
 */
export async function loadRollupCounts(api: XrmApi, scope: TimelineScope, f: TimelineFilters, now: Date): Promise<RollupCounts> {
  const facets: { key: keyof Omit<RollupCounts, 'limitReached'>; g: TimelineFilters; groupBy?: 'type' | 'typeAndReason' }[] = [
    { key: 'activities', g: { ...f, recordTypes: [] } },
    { key: 'overdue', g: { ...f, statuses: ['overdue'] } },
    { key: 'mine', g: { ...f, mine: true } },
    { key: 'byType', g: { ...f, activityTypes: [] }, groupBy: 'type' },
    { key: 'byReason', g: { ...f, statusReasons: [] }, groupBy: 'typeAndReason' },
  ];
  const asked = facets.filter(({ g }) => queriesActivities(g, scope));
  const result: RollupCounts = { activities: 0, overdue: 0, mine: 0, byType: {}, byReason: [], limitReached: false };
  if (asked.length === 0) return result;
  const body = await call(api, {
    ...base(scope),
    PageSize: 0,
    Counts: asked.map(({ key, g, groupBy }) => {
      const filter = filterOf(g, scope, now);
      return { Key: key, ...(filter ? { Filter: filter } : {}), ...(groupBy ? { GroupBy: groupBy } : {}) };
    }),
  });
  const counts = body.Counts ?? {};
  const total = (key: string) => counts[key]?.Count ?? 0;
  const groups = (key: string) => counts[key]?.Groups ?? [];
  result.limitReached = body.Coverage?.LimitReached === true;
  result.activities = total('activities');
  result.overdue = total('overdue');
  result.mine = total('mine');
  result.byType = Object.fromEntries(groups('byType').map((g) => [String(g.ActivityTypeCode), Number(g.Count)]));
  result.byReason = groups('byReason').map((g) => ({
    type: String(g.ActivityTypeCode),
    value: Number(g.StatusCode),
    label: str(g.StatusCodeLabel) ?? String(g.StatusCode),
    count: Number(g.Count),
  }));
  return result;
}
