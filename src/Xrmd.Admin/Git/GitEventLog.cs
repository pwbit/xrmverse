using System.Data;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;

namespace Xrmd.Admin.Git;

/// <summary>A row of <c>meta.git_event</c>.</summary>
public sealed record GitEvent(long EventId, DateTime OccurredOn, Guid UserId, string Kind, string Solution, string Detail, string CorrelationId);

/// <summary>The kinds of Git event (<c>meta.git_event.kind</c>).</summary>
public static class GitEventKinds
{
    public const string Bind = "bind";
    public const string Unbind = "unbind";
    public const string Credential = "credential";
    public const string OrganizationKind = "organizationKind";
    public const string SessionStart = "sessionStart";
    public const string Commit = "commit";
    public const string PushFailed = "pushFailed";
    public const string SecretFound = "secretFound";
    public const string Finish = "finish";
    public const string LockBreak = "lockBreak";
    public const string LockRefused = "lockRefused";

    /// <summary>A cancel of an edit session (plan X.17c): its counts or its failure, never any content.</summary>
    public const string Cancel = "cancel";

    /// <summary>The proposal of the required checks file (plan X.17c): the pull request URL.</summary>
    public const string Checks = "checks";
}

/// <summary>
/// The always-on log of Git events (<c>meta.git_event</c>, migration 0023), written whether or not the organization audits, on the
/// caller's session so that an event commits with the change it records. A detail never carries a secret: the caller passes text only.
/// </summary>
public sealed class GitEventLog
{
    /// <summary>The longest detail kept; a longer one is cut to this length ending with an ellipsis.</summary>
    public const int MaxDetailLength = 2000;

    private const string Ellipsis = "...";

    public async Task WriteAsync(DataSession session, Guid userId, string kind, string solution, string detail, string correlationId, CancellationToken ct)
    {
        GitColumnLimits.Require(kind, "kind", GitColumnLimits.EventKind);
        GitColumnLimits.Require(solution, "solution", GitColumnLimits.Solution);
        GitColumnLimits.Require(correlationId ?? "", "correlationid", GitColumnLimits.CorrelationId);
        await using var cmd = session.Command(
            $"INSERT INTO meta.git_event (occurredon, userid, kind, solution, detail, correlationid) VALUES ({session.Dialect.UtcNow}, @user, @kind, @solution, @detail, @correlation)");
        cmd.AddParameter("@user", DbType.Guid, userId);
        cmd.AddParameter("@kind", DbType.String, kind, -1);
        cmd.AddParameter("@solution", DbType.String, solution, -1);
        cmd.AddParameter("@detail", DbType.String, Truncate(detail ?? ""), -1);
        cmd.AddParameter("@correlation", DbType.String, correlationId ?? "", -1);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The events newest first, of one solution when <paramref name="solution"/> is given, at most <paramref name="top"/>.</summary>
    public async Task<IReadOnlyList<GitEvent>> ListAsync(DataSession session, string? solution, int top, CancellationToken ct)
    {
        var where = solution is null ? "" : " WHERE solution = @solution";
        await using var cmd = session.Command(session.Dialect.Limit(
            "SELECT eventid, occurredon, userid, kind, solution, detail, correlationid FROM meta.git_event" + where +
            " ORDER BY occurredon DESC, eventid DESC", "(@top)"));
        cmd.AddParameter("@top", DbType.Int32, Math.Max(top, 0));
        if (solution is not null) cmd.AddParameter("@solution", DbType.String, solution, -1);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<GitEvent>();
        while (await rd.ReadAsync(ct))
            rows.Add(new GitEvent(rd.GetInt64(0), DateTime.SpecifyKind(rd.GetDateTime(1), DateTimeKind.Utc), rd.GetGuid(2), rd.GetString(3),
                rd.GetString(4), rd.GetString(5), rd.GetString(6)));
        return rows;
    }

    internal static string Truncate(string detail) =>
        detail.Length <= MaxDetailLength ? detail : string.Concat(detail.AsSpan(0, MaxDetailLength - Ellipsis.Length), Ellipsis);
}
