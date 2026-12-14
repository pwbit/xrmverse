using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.ActivityRollup;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Query;
using Xrmd.Model.Records;

namespace Xrmd.Core;

/// <summary>
/// X.19a: <c>xrmverse_RetrieveActivityRollup</c>, a read-only message answered outside the pipeline. For a root record it returns the
/// activities regarding it (Direct) and those regarding the records a profile reaches (Related: paths of one edge; Extended: every path of
/// the profile), each record and each activity read with the caller's security, in keyset pages ordered by <c>modifiedon</c> then
/// <c>activityid</c>, both descending, with the coverage of the answer. X.19b task 1: a FetchXML <c>Filter</c> over <c>activitypointer</c>
/// ANDed into the page (<see cref="RollupFilter"/>), two more orders (<c>Order</c>), and the regarding record's name on each row. X.19b task 2:
/// keyed <c>Counts</c> over the same walk, and <c>PageSize</c> 0 (no page) with them. The name is reserved (one of <see cref="NonPipelineMessages"/>,
/// so no custom API or custom action takes it); only the model door serves it: a plug-in or a custom workflow activity is refused
/// (<see cref="RollupRefusedInPlugin"/>), and so is the SDK edge (<see cref="RollupRefusedOnSdk"/>).
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>The message name (our own).</summary>
    public const string RetrieveActivityRollup = "xrmverse_RetrieveActivityRollup";

    /// <summary>The request parameters.</summary>
    public const string RollupTargetParameter = "Target", RollupProfileParameter = "Profile", RollupModeParameter = "Mode",
        RollupActivityTypesParameter = "ActivityTypes", RollupModifiedFromParameter = "ModifiedFrom", RollupModifiedToParameter = "ModifiedTo",
        RollupPageSizeParameter = "PageSize", RollupCursorParameter = "Cursor", RollupFilterParameter = "Filter", RollupOrderParameter = "Order",
        RollupCountsParameter = "Counts";

    /// <summary>X.19b task 2: the properties of one entry of <c>Counts</c> (a <see cref="ParameterBag"/>), and the two groupings.</summary>
    public const string RollupCountKey = "Key", RollupCountFilter = "Filter", RollupCountGroupBy = "GroupBy",
        RollupGroupByType = "type", RollupGroupByTypeAndReason = "typeAndReason";

    /// <summary>X.19b task 2: the most entries of <c>Counts</c>.</summary>
    public const int MaxRollupCounts = 20;

    /// <summary>The response properties: a <see cref="RecordCollection"/> of <c>activitypointer</c> records, the next cursor (null on the
    /// last page) and the coverage (<see cref="ParameterBag"/> with <c>Mode</c>, <c>Profile</c>, <c>ProfileHash</c>, <c>RelatedRecords</c>,
    /// <c>LimitReached</c> and <c>HasMore</c>).</summary>
    public const string RollupActivitiesProperty = "Activities", RollupNextCursorProperty = "NextCursor", RollupCoverageProperty = "Coverage";

    /// <summary>
    /// X.19b task 2: the response property of the counts, present only when the request has <c>Counts</c>: a <see cref="ParameterBag"/>
    /// by key, in the request's order, each a <see cref="ParameterBag"/> with <c>Count</c> (<see cref="int"/>) without <c>GroupBy</c>, or
    /// <c>Groups</c> (a list of <see cref="ParameterBag"/> with <c>ActivityTypeCode</c>, then by type and reason <c>StatusCode</c> and
    /// <c>StatusCodeLabel</c>, then <c>Count</c>).
    /// </summary>
    public const string RollupCountsProperty = "Counts";

    /// <summary>The page size when the request names none (the profile's <c>maxPageSize</c> when it is smaller).</summary>
    internal const int DefaultRollupPageSize = 50;

    /// <summary>The largest page without a profile (a profile sets its own, <c>maxPageSize</c>).</summary>
    internal const int MaxRollupPageSizeWithoutProfile = 100;

    /// <summary>X.19a final review I1: the refusal of the message to a plug-in or a custom workflow activity.</summary>
    internal const string RollupRefusedInPlugin =
        RetrieveActivityRollup + " is a Web API action: plug-ins and workflows cannot call it.";

    /// <summary>X.19a final review I1 (ruling R8): the refusal of the message at the SDK edge of the organization service, in both SDK
    /// modes; the model door (the Web API action) serves it.</summary>
    public const string RollupRefusedOnSdk =
        RetrieveActivityRollup + " is a Web API action: call POST /api/data/v9.2/" + RetrieveActivityRollup + ".";

    /// <summary>X.19b task 1 (ruling R2): the orders, as the request names them (compared exactly); the first is the default.</summary>
    internal static readonly IReadOnlyList<(string Name, RollupOrder Order)> RollupOrders =
    [
        ("modifiedon desc", RollupOrder.ModifiedOnDescending), ("modifiedon asc", RollupOrder.ModifiedOnAscending),
        ("scheduledend asc", RollupOrder.ScheduledEndAscending),
    ];

    /// <summary>T-Cursor.</summary>
    internal const string RollupCursorInvalid =
        "The cursor is not valid for this request (expired, changed request or another user); start again without a cursor.";

    /// <summary>The clock of the rollup cursors (issue and expiry); a test seam.</summary>
    internal TimeProvider RollupClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// <c>xrmverse_RetrieveActivityRollup</c> as <paramref name="caller"/> in <paramref name="session"/>. Its checks, in this order: the
    /// target (400); the mode (400, one of Direct, Related, Extended, case-sensitive); a profile for Related and Extended (T-ProfileRequired);
    /// the profile (T-NoProfile, T-BadResource, T-RootTable, T-BadProfile); the mode in its <c>allowedModes</c> (T-Mode); the page size
    /// (T-PageSize: 1 to the profile's <c>maxPageSize</c>, 100 without a profile; 0 too with <c>Counts</c>, X.19b); the activity types
    /// (T-ActivityType); the order (400 naming the three, X.19b); the filter (T-Filter, X.19b: its form, then its columns on
    /// <c>activitypointer</c>); the counts (X.19b task 2, <see cref="RollupCounts"/>); the cursor (T-Cursor); then the root, read as
    /// Retrieve reads it (its faults: 404 when missing, 403 when the caller cannot read it). Then the walk (<see cref="RollupTraversal"/>),
    /// the page (<see cref="RollupActivityQuery"/>; none with <c>PageSize</c> 0) and the counts (<see cref="RollupActivityQuery.CountAsync"/>,
    /// one aggregate query each over the same walk), every read as the caller.
    /// </summary>
    /// <remarks>
    /// An absent or empty <c>Filter</c> is no filter; an absent <c>Order</c> is <c>modifiedon desc</c>. The counts take the scope (the
    /// walk, <c>ActivityTypes</c>, <c>ModifiedFrom</c>, <c>ModifiedTo</c>) and their own filters; the request's <c>Filter</c>,
    /// <c>Order</c> and <c>Cursor</c> do not apply to them, and they are not part of the cursor binding.
    /// Direct without a profile answers <c>Profile</c> and <c>ProfileHash</c> null. Direct with a profile is allowed when the profile allows
    /// Direct; the profile's paths are not walked. Tables without activities (<c>HasActivities</c> false) are not queried.
    /// </remarks>
    /// <exception cref="XrmdFaultException">As above.</exception>
    public async Task<Response> RetrieveActivityRollupAsync(Request request, Caller caller, DataSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(session);
        var p = request.Parameters;

        // The target.
        var target = p.TryGetValue(RollupTargetParameter, out var givenTarget) && givenTarget is RecordReference reference
            ? reference
            : throw XrmdFaultException.InvalidArgument(
                $"Required parameter '{RollupTargetParameter}' of request '{request.Name}' is missing or is not a record reference.");
        if (target.Id == Guid.Empty)
            throw XrmdFaultException.InvalidArgument($"Parameter '{RollupTargetParameter}' of request '{request.Name}' has no id.");
        var rootTable = TableOf(target.LogicalName).LogicalName!;

        // The mode, then the profile it needs.
        var mode = ParseRollupMode(Optional<string>(p, RollupModeParameter));
        var profileName = Optional<string>(p, RollupProfileParameter) is { Length: > 0 } named ? named : null;
        if (profileName is null && mode != RollupMode.Direct)
            throw XrmdFaultException.InvalidArgument($"Mode '{mode}' needs a profile.");
        ActivityRollupProfile? profile = null;
        IReadOnlyList<IReadOnlyList<ResolvedEdge>> paths = [];
        if (profileName is not null)
        {
            (profile, paths) = await ActivityRollupProfiles.ResolveAsync(session, store, profileName, rootTable, ct);
            if (!profile.AllowedModes.Contains(mode))
                throw XrmdFaultException.InvalidArgument($"Activity rollup profile '{profile.Name}' does not allow mode '{mode}'.");
        }

        // The page size, the activity types, the dates.
        var maxPageSize = profile?.MaxPageSize ?? MaxRollupPageSizeWithoutProfile;
        // X.19a final review I2: without PageSize, 50 or the profile's maxPageSize when it is smaller.
        var pageSize = Optional<int?>(p, RollupPageSizeParameter) ?? Math.Min(DefaultRollupPageSize, maxPageSize);
        var countsGiven = p.TryGetValue(RollupCountsParameter, out var givenCounts) && givenCounts is not null;
        if ((pageSize < 1 && !(pageSize == 0 && countsGiven)) || pageSize > maxPageSize)
            throw XrmdFaultException.InvalidArgument($"PageSize must be between 1 and {maxPageSize}.");
        var activityTypes = RollupActivityTypes(p);
        var from = RollupTime(p, RollupModifiedFromParameter);
        var to = RollupTime(p, RollupModifiedToParameter);

        // X.19b: the order and the filter.
        var orderName = Optional<string>(p, RollupOrderParameter) ?? RollupOrders[0].Name;
        var order = RollupOrders.FirstOrDefault(o => o.Name == orderName) is { Name: not null } namedOrder
            ? namedOrder.Order
            : throw XrmdFaultException.InvalidArgument(
                $"Order must be one of: {string.Join(", ", RollupOrders.Select(o => o.Name))}.");
        var filterText = Optional<string>(p, RollupFilterParameter) is { Length: > 0 } text ? text : null;
        var filter = filterText is null ? null : RollupFilter.Parse(filterText);
        if (filter is not null) RollupFilter.DemandColumns(filter, TableOf(ActivitySchema.Pointer));
        var counts = countsGiven ? RollupCounts(givenCounts!) : null;

        // The cursor, bound to the caller and to the whole request.
        var binding = new RollupCursorBinding(caller.UserId, rootTable, target.Id, profile?.Name, profile?.Hash, mode, activityTypes, from, to,
            pageSize, orderName, RollupFilter.Hash(filterText));
        RollupPosition? after = null;
        if (Optional<string>(p, RollupCursorParameter) is { } cursor)
            after = RollupCursor.TryDecode(cursor, binding, RollupClock, out var position)
                ? position
                : throw XrmdFaultException.InvalidArgument(RollupCursorInvalid);

        // The root, as Retrieve reads it (same faults), then the walk and the page.
        // X.19a final review m7: only the key is read; the checks and faults are Retrieve's whatever the columns.
        await RetrieveRecordAsync(session, caller, rootTable, target.Id, Columns(SystemAttributes.PrimaryIdName(TableOf(rootTable))), ct);
        var walk = mode == RollupMode.Direct || profile is null
            ? new TraversalResult(new Dictionary<string, IReadOnlyCollection<Guid>>(), 0, false)
            : await RollupTraversal.WalkAsync(this, session, caller, rootTable, target.Id,
                mode == RollupMode.Related ? [.. paths.Where(path => path.Count == 1)] : paths, profile.MaxRelatedRecords, ct);

        var regardingTables = store.RegardingTables;
        var regarding = new Dictionary<string, IReadOnlyCollection<Guid>>(StringComparer.Ordinal);
        if (regardingTables.Contains(rootTable)) regarding[rootTable] = [target.Id];
        foreach (var (table, ids) in walk.RecordsByTable)
        {
            if (!regardingTables.Contains(table)) continue;
            regarding[table] = regarding.TryGetValue(table, out var known) ? [.. known, .. ids] : ids;
        }

        var page = new RollupActivityQuery.Page(regarding, activityTypes, from, to, after, pageSize, order, filter);
        var (rows, hasMore) = pageSize == 0 ? ([], false) : await RollupActivityQuery.ReadAsync(this, session, caller, page, ct);
        var next = hasMore ? RollupCursor.Encode(RollupActivityQuery.PositionOf(rows[^1], order), binding, RollupClock) : null;
        var response = new Response
        {
            Name = RetrieveActivityRollup,
            Results =
            {
                [RollupActivitiesProperty] = new RecordCollection
                {
                    EntityName = ActivitySchema.Pointer, Records = [.. rows], MoreRecords = hasMore,
                },
                [RollupNextCursorProperty] = next,
                [RollupCoverageProperty] = new ParameterBag
                {
                    ["Mode"] = mode.ToString(),
                    ["Profile"] = profile?.Name,
                    ["ProfileHash"] = profile?.Hash,
                    ["RelatedRecords"] = walk.RelatedRecords,
                    ["LimitReached"] = walk.LimitReached,
                    ["HasMore"] = hasMore,
                },
            },
        };
        if (counts is not null)
        {
            // X.19b task 2: after the one walk; the page's filter, order and keyset do not apply (Page.Filter is not in the scope).
            var results = new ParameterBag();
            var languageCode = counts.All(c => c.GroupBy != RollupGroupBy.TypeAndReason) ? FormattedValues.English : await UserLanguage.ForAsync(caller, session, ct, store);
            foreach (var count in counts)
            {
                var (total, groups) = await RollupActivityQuery.CountAsync(this, session, caller, page, count, store.GetTable, languageCode, ct);
                results[count.Key] = groups is null
                    ? new ParameterBag { ["Count"] = total }
                    : new ParameterBag
                    {
                        ["Groups"] = groups.Select(g =>
                        {
                            var group = new ParameterBag { ["ActivityTypeCode"] = g.ActivityTypeCode };
                            if (count.GroupBy == RollupGroupBy.TypeAndReason)
                            {
                                group["StatusCode"] = g.StatusCode;
                                group["StatusCodeLabel"] = g.StatusCodeLabel;
                            }
                            group["Count"] = g.Count;
                            return group;
                        }).ToList(),
                    };
            }
            response.Results[RollupCountsProperty] = results;
        }
        return response;
    }

    /// <summary>
    /// X.19b task 2: the <c>Counts</c> parameter, an array of <see cref="ParameterBag"/>s each with <c>Key</c> (a non-empty string, unique,
    /// ordinal), <c>Filter</c> (optional: a filter as <see cref="RollupFilter"/> reads it; empty is none) and <c>GroupBy</c> (optional:
    /// <c>type</c> or <c>typeAndReason</c>, exact), at most <see cref="MaxRollupCounts"/>. Each refusal is a 400 naming the entry.
    /// </summary>
    private List<RollupCount> RollupCounts(object value)
    {
        if (value is not IEnumerable<ParameterBag> entries)
            throw XrmdFaultException.InvalidArgument($"Parameter '{RollupCountsParameter}' must be an array of counts.");
        var list = entries.ToList();
        if (list.Count > MaxRollupCounts)
            throw XrmdFaultException.InvalidArgument($"{RollupCountsParameter} must have at most {MaxRollupCounts} entries.");
        var counts = new List<RollupCount>(list.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        TableDefinition? pointer = null;
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i] ?? throw XrmdFaultException.InvalidArgument($"The count at index {i} must have a non-empty Key.");
            if (!entry.TryGetValue(RollupCountKey, out var k) || k is not string { Length: > 0 } key)
                throw XrmdFaultException.InvalidArgument($"The count at index {i} must have a non-empty Key.");
            if (entry.Keys.FirstOrDefault(n => n is not (RollupCountKey or RollupCountFilter or RollupCountGroupBy)) is { } unknown)
                throw XrmdFaultException.InvalidArgument($"The count '{key}' has the property '{unknown}', which is not Key, Filter or GroupBy.");
            if (!keys.Add(key)) throw XrmdFaultException.InvalidArgument($"The count key '{key}' appears more than once.");
            string? Text(string property) => entry.TryGetValue(property, out var v) ? v switch
            {
                null => null,
                string text => text,
                _ => throw XrmdFaultException.InvalidArgument($"The property '{property}' of the count '{key}' must be a string."),
            } : null;
            var groupBy = Text(RollupCountGroupBy) switch
            {
                null => RollupGroupBy.None,
                RollupGroupByType => RollupGroupBy.Type,
                RollupGroupByTypeAndReason => RollupGroupBy.TypeAndReason,
                var other => throw XrmdFaultException.InvalidArgument(
                    $"The count '{key}' has GroupBy '{other}'; it must be '{RollupGroupByType}' or '{RollupGroupByTypeAndReason}'."),
            };
            QueryFilter? filter = null;
            if (Text(RollupCountFilter) is { Length: > 0 } filterText)
            {
                var subject = $"The Filter of the count '{key}'";
                filter = RollupFilter.Parse(filterText, subject);
                RollupFilter.DemandColumns(filter, pointer ??= TableOf(ActivitySchema.Pointer), subject);
            }
            counts.Add(new RollupCount(key, filter, groupBy));
        }
        return counts;
    }

    /// <summary>Direct when absent; else exactly one of the three names.</summary>
    private static RollupMode ParseRollupMode(string? text) => text switch
    {
        null => RollupMode.Direct,
        nameof(RollupMode.Direct) => RollupMode.Direct,
        nameof(RollupMode.Related) => RollupMode.Related,
        nameof(RollupMode.Extended) => RollupMode.Extended,
        _ => throw XrmdFaultException.InvalidArgument(
            $"Parameter '{RollupModeParameter}' must be 'Direct', 'Related' or 'Extended', not '{text}'."),
    };

    /// <summary>The activity types, each an activity table (T-ActivityType), as logical names, distinct, sorted ordinal.</summary>
    private List<string> RollupActivityTypes(ParameterBag p)
    {
        if (!p.TryGetValue(RollupActivityTypesParameter, out var value) || value is null) return [];
        if (value is not IEnumerable<string> names)
            throw XrmdFaultException.InvalidArgument($"Parameter '{RollupActivityTypesParameter}' must be an array of activity table names.");
        var tables = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (name is null || store.GetTable(name) is not { } table || !ActivitySchema.IsActivityTable(table))
                throw XrmdFaultException.InvalidArgument($"'{name}' is not an activity table.");
            tables.Add(table.LogicalName!);
        }
        return [.. tables];
    }

    /// <summary>An optional time parameter: a <see cref="DateTimeOffset"/>, or a <see cref="DateTime"/> taken as UTC unless it is local.</summary>
    private static DateTimeOffset? RollupTime(ParameterBag p, string name) =>
        p.TryGetValue(name, out var value) ? value switch
        {
            null => null,
            DateTimeOffset offset => offset,
            DateTime { Kind: DateTimeKind.Local } local => new DateTimeOffset(local),
            DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
            _ => throw XrmdFaultException.InvalidArgument($"Parameter '{name}' must be a date and time."),
        } : null;

    /// <summary>An optional parameter of type <typeparamref name="T"/>; null when absent or null; 400 for another type.</summary>
    private static T? Optional<T>(ParameterBag p, string name)
    {
        if (!p.TryGetValue(name, out var value) || value is null) return default;
        return value is T typed ? typed : throw XrmdFaultException.InvalidArgument($"Parameter '{name}' has the wrong type.");
    }
}
