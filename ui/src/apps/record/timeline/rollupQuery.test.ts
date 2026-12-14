import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import { XrmApi } from '../../../shell/api/client';
import { XrmError } from '../../../shell/api/errors';
import { server } from '../../../test/server';
import { activityConditions, and, EMPTY_FILTERS, fetchFilter, notOverdue, overdue, type TimelineFilters, type TimelineScope } from './filters';
import { isExpiredRollupCursor, loadRollupCounts, loadRollupOverdue, loadRollupPage, ROLLUP_ACTION } from './rollupQuery';

const api = () => new XrmApi({ getToken: async () => 'tok', onUnauthorized: () => {} });
const FV = '@OData.Community.Display.V1.FormattedValue';
const RECORD = 'cccccccc-0000-0000-0000-000000000003';
const CONTACT = 'dddddddd-0000-0000-0000-000000000004';
const ME = 'aaaaaaaa-0000-0000-0000-000000000001';
const NOW = new Date('2026-11-16T10:00:00.000Z');
const scope: TimelineScope = {
  recordId: RECORD,
  userId: ME,
  shownTypes: ['task', 'email'],
  hasActivities: true,
  hasNotes: true,
  hasPosts: false,
  rollup: { profile: 'AccountTimeline', mode: 'Related', table: 'account', idAttribute: 'accountid' },
};
const f = (patch: Partial<TimelineFilters>): TimelineFilters => ({ ...EMPTY_FILTERS, ...patch });
const CURSOR_INVALID = 'The cursor is not valid for this request (expired, changed request or another user); start again without a cursor.';

interface Call {
  body: Record<string, unknown>;
  prefer: string | null;
}

/** Answers the action with `answer(body)`, recording each body. */
function action(answer: (body: Record<string, unknown>) => Record<string, unknown>): Call[] {
  const calls: Call[] = [];
  server.use(
    http.post(`*/api/data/v9.2/${ROLLUP_ACTION}`, async ({ request }) => {
      const body = (await request.json()) as Record<string, unknown>;
      calls.push({ body, prefer: request.headers.get('Prefer') });
      return HttpResponse.json(answer(body));
    }),
  );
  return calls;
}

const item = (id: string, patch: Record<string, unknown> = {}) => ({
  ActivityId: id,
  ActivityTypeCode: 'task',
  Subject: `Subject ${id}`,
  Description: `Body ${id}`,
  ModifiedOn: '2026-11-16T09:00:00Z',
  StateCode: 0,
  StatusCode: 2,
  [`StatusCode${FV}`]: 'Not Started',
  OwnerId: ME,
  [`OwnerId${FV}`]: 'Ada',
  Regarding: { LogicalName: 'contact', Id: CONTACT },
  RegardingName: 'Ada Lovelace',
  ScheduledEnd: null,
  ...patch,
});

const coverage = (patch: Record<string, unknown> = {}) => ({
  Mode: 'Related', Profile: 'AccountTimeline', ProfileHash: 'h', RelatedRecords: 3, LimitReached: false, HasMore: false, ...patch,
});

describe('rollup query', () => {
  it('page_uses_action_with_filter_and_order', async () => {
    const filters = f({ search: 'review', mine: true });
    const calls = action(() => ({ Activities: [item('a1')], NextCursor: 'next-1', Coverage: coverage({ HasMore: true, LimitReached: true }) }));
    const page = await loadRollupPage(api(), scope, filters, undefined, NOW, 10, false);

    expect(calls).toHaveLength(1);
    const [{ body, prefer }] = calls as [Call];
    expect(body).toEqual({
      Target: { '@odata.type': 'Microsoft.Dynamics.CRM.account', accountid: RECORD },
      Profile: 'AccountTimeline',
      Mode: 'Related',
      Filter: fetchFilter(activityConditions(filters, scope, NOW, { regarding: false })),
      Order: 'modifiedon desc',
      PageSize: 10,
    });
    // The rollup scope replaces the regarding condition; the other conditions stay.
    expect(body.Filter).not.toContain('regardingobjectid');
    expect(body.Filter).toContain('<condition attribute="activitytypecode" operator="eq" value="task"/>');
    expect(body.Filter).toContain(`<condition attribute="ownerid" operator="eq" value="${ME}"/>`);
    expect(body.Filter).toContain('<condition attribute="subject" operator="like" value="%review%"/>');
    expect(prefer).toContain('odata.include-annotations="*"');

    expect(page).toEqual({
      items: [
        {
          kind: 'activity', id: 'a1', table: 'task', title: 'Subject a1', body: 'Body a1', modifiedOn: '2026-11-16T09:00:00Z',
          stateCode: 0, statusCode: 2, statusLabel: 'Not Started', ownerId: ME, ownerName: 'Ada',
          regardingId: CONTACT, regardingTable: 'contact', regardingName: 'Ada Lovelace',
        },
      ],
      cursor: 'next-1',
      limitReached: true,
    });

    // The next page sends the cursor back with the same request.
    const more = action(() => ({ Activities: [], NextCursor: null, Coverage: coverage() }));
    expect(await loadRollupPage(api(), scope, filters, 'next-1', NOW, 10, false)).toEqual({ items: [], limitReached: false });
    expect(more[0]!.body).toEqual({ ...body, Cursor: 'next-1' });
  });

  it('asc_sort_maps_to_modifiedon_asc', async () => {
    const calls = action(() => ({ Activities: [], NextCursor: null, Coverage: coverage() }));
    await loadRollupPage(api(), scope, f({ sort: 'asc' }), undefined, NOW, 10, false);
    expect(calls[0]!.body.Order).toBe('modifiedon asc');
  });

  it('page_excludes_overdue_when_grouped', async () => {
    const calls = action(() => ({ Activities: [], NextCursor: null, Coverage: coverage() }));
    await loadRollupPage(api(), scope, EMPTY_FILTERS, undefined, NOW, 10, true);
    expect(calls[0]!.body.Filter).toBe(fetchFilter(and(activityConditions(EMPTY_FILTERS, scope, NOW, { regarding: false }), notOverdue(NOW))));
  });

  it('extended_mode_is_sent', async () => {
    const calls = action(() => ({ Activities: [], NextCursor: null, Coverage: coverage() }));
    await loadRollupPage(api(), { ...scope, rollup: { ...scope.rollup!, mode: 'Extended' } }, EMPTY_FILTERS, undefined, NOW, 10, false);
    expect(calls[0]!.body.Mode).toBe('Extended');
  });

  it('overdue_uses_scheduledend_order', async () => {
    const overdueItems = Array.from({ length: 50 }, (_, i) => item(`o${i}`, { ScheduledEnd: '2026-11-01T00:00:00Z' }));
    const calls = action(() => ({ Activities: overdueItems, NextCursor: 'c', Coverage: coverage({ HasMore: true }) }));
    const result = await loadRollupOverdue(api(), scope, f({ mine: true }), NOW);
    expect(calls).toHaveLength(1);
    expect(calls[0]!.body).toMatchObject({
      Order: 'scheduledend asc',
      Filter: fetchFilter(and(activityConditions(f({ mine: true }), scope, NOW, { regarding: false }), overdue(NOW))),
    });
    expect(calls[0]!.body).not.toHaveProperty('Cursor');
    // R5: no PageSize, the server default (min(50, the profile's maxPageSize)) applies.
    expect(calls[0]!.body).not.toHaveProperty('PageSize');
    expect(result.items).toHaveLength(50);
    expect(result.items[0]).toMatchObject({ id: 'o0', scheduledEnd: '2026-11-01T00:00:00Z', regardingName: 'Ada Lovelace' });
    expect(result.more).toBe(true);
    expect(result.limitReached).toBe(false);
  });

  it('counts_in_one_action_call', async () => {
    const filters = f({ activityTypes: ['task'], statusReasons: [{ type: 'task', value: 5 }], modified: ['last7d'] });
    const calls = action(() => ({
      Activities: [],
      NextCursor: null,
      Coverage: coverage({ LimitReached: true }),
      Counts: {
        activities: { Count: 15 },
        overdue: { Count: 2 },
        mine: { Count: 6 },
        byType: { Groups: [{ ActivityTypeCode: 'task', Count: 10 }, { ActivityTypeCode: 'email', Count: 5 }] },
        byReason: {
          Groups: [
            { ActivityTypeCode: 'task', StatusCode: 5, StatusCodeLabel: 'Completed', Count: 3 },
            { ActivityTypeCode: 'email', StatusCode: 3, StatusCodeLabel: null, Count: 1 },
          ],
        },
      },
    }));
    const counts = await loadRollupCounts(api(), scope, filters, NOW);
    expect(calls).toHaveLength(1);
    const { body } = calls[0]!;
    const cond = (g: TimelineFilters) => fetchFilter(activityConditions(g, scope, NOW, { regarding: false }));
    expect(body).toEqual({
      Target: { '@odata.type': 'Microsoft.Dynamics.CRM.account', accountid: RECORD },
      Profile: 'AccountTimeline',
      Mode: 'Related',
      PageSize: 0,
      Counts: [
        { Key: 'activities', Filter: cond({ ...filters, recordTypes: [] }) },
        { Key: 'overdue', Filter: cond({ ...filters, statuses: ['overdue'] }) },
        { Key: 'mine', Filter: cond({ ...filters, mine: true }) },
        { Key: 'byType', Filter: cond({ ...filters, activityTypes: [] }), GroupBy: 'type' },
        { Key: 'byReason', Filter: cond({ ...filters, statusReasons: [] }), GroupBy: 'typeAndReason' },
      ],
    });
    // The type facets travel in each count's own filter, never in ActivityTypes (which would narrow every count).
    expect(body).not.toHaveProperty('ActivityTypes');
    const entries = body.Counts as { Key: string; Filter: string }[];
    // The type counts ignore the chosen type (task) and count every shown type (task, email).
    expect(entries.find((c) => c.Key === 'byType')!.Filter).toContain('value="email"');
    expect(entries.find((c) => c.Key === 'activities')!.Filter).not.toContain('value="email"');
    expect(entries.find((c) => c.Key === 'byType')!.Filter).not.toContain('regardingobjectid');
    // The overdue count carries its own scheduledend condition, so it equals the overdue rows.
    expect(entries.find((c) => c.Key === 'overdue')!.Filter).toContain(`<condition attribute="scheduledend" operator="lt" value="${NOW.toISOString()}"/>`);

    expect(counts).toEqual({
      activities: 15, overdue: 2, mine: 6,
      byType: { task: 10, email: 5 },
      byReason: [
        { type: 'task', value: 5, label: 'Completed', count: 3 },
        { type: 'email', value: 3, label: '3', count: 1 },
      ],
      limitReached: true,
    });
  });

  it('counts_leave_out_facets_no_activity_can_match', async () => {
    // Notes chosen: the Activities count ignores the record type; the others cannot match an activity.
    const calls = action(() => ({ Activities: [], NextCursor: null, Coverage: coverage(), Counts: { activities: { Count: 4 } } }));
    const counts = await loadRollupCounts(api(), scope, f({ recordTypes: ['note'] }), NOW);
    expect((calls[0]!.body.Counts as { Key: string }[]).map((c) => c.Key)).toEqual(['activities']);
    expect(counts).toEqual({ activities: 4, overdue: 0, mine: 0, byType: {}, byReason: [], limitReached: false });

    // Nothing can match an activity: no call.
    const none = action(() => ({}));
    expect(await loadRollupCounts(api(), { ...scope, hasActivities: false }, EMPTY_FILTERS, NOW)).toEqual({
      activities: 0, overdue: 0, mine: 0, byType: {}, byReason: [], limitReached: false,
    });
    expect(none).toHaveLength(0);
  });

  it('expired_cursor_is_recognised', async () => {
    server.use(
      http.post(`*/api/data/v9.2/${ROLLUP_ACTION}`, () =>
        HttpResponse.json({ error: { code: '0x80040203', message: CURSOR_INVALID } }, { status: 400 })),
    );
    const error = await loadRollupPage(api(), scope, EMPTY_FILTERS, 'old', NOW, 10, false).catch((e: unknown) => e);
    expect(isExpiredRollupCursor(error)).toBe(true);
    expect(isExpiredRollupCursor(new XrmError(400, "Activity rollup profile 'X' does not allow mode 'Extended'."))).toBe(false);
    expect(isExpiredRollupCursor(new XrmError(500, CURSOR_INVALID))).toBe(false);
    expect(isExpiredRollupCursor(new Error(CURSOR_INVALID))).toBe(false);
  });
});
