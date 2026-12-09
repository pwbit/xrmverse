using System.Data;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;

namespace Xrmd.Admin.Git;

/// <summary>The kinds of organization (<c>meta.organization_profile.kind</c>); null means not set.</summary>
public static class OrganizationKinds
{
    public const string Development = "development";
    public const string Test = "test";
    public const string Production = "production";

    public static readonly IReadOnlyList<string> All = [Development, Test, Production];
}

/// <summary>The single-row profile of the organization (<c>meta.organization_profile</c>, migration 0023).</summary>
public sealed class OrganizationProfileStore
{
    /// <summary>The kind of the organization, or null when not set.</summary>
    public async Task<string?> GetKindAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command("SELECT kind FROM meta.organization_profile WHERE profileid = 1");
        return await cmd.ExecuteScalarAsync(ct) is string kind ? kind : null;
    }

    /// <summary>
    /// Takes the write lock of the profile row (creating the row when it is missing) until the end of the caller's transaction and returns
    /// the kind. Both "set the kind" and "bind a solution" call it before they read what the other one changes, so that they serialize
    /// on this row: a production organization never gets a binding, and a binding never meets a production organization.
    /// </summary>
    public async Task<string?> LockAndGetKindAsync(DataSession session, CancellationToken ct)
    {
        await TouchAsync(session, ct);
        return await GetKindAsync(session, ct);
    }

    /// <summary>Sets the kind (null clears it); any other value than <see cref="OrganizationKinds"/> is refused. Takes the row lock as <see cref="LockAndGetKindAsync"/>.</summary>
    public async Task SetKindAsync(DataSession session, string? kind, CancellationToken ct)
    {
        if (kind is not null && !OrganizationKinds.All.Contains(kind))
            throw XrmdFaultException.InvalidArgument($"The organization kind '{kind}' is not one of: {string.Join(", ", OrganizationKinds.All)}.");
        await TouchAsync(session, ct);
        await using var cmd = session.Command("UPDATE meta.organization_profile SET kind = @kind WHERE profileid = 1");
        cmd.AddParameter("@kind", DbType.String, kind, -1);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>An UPDATE that changes nothing but takes the row lock; the row is created first when it is missing.</summary>
    private static async Task TouchAsync(DataSession session, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using (var cmd = session.Command("UPDATE meta.organization_profile SET kind = kind WHERE profileid = 1"))
                if (await cmd.ExecuteNonQueryAsync(ct) > 0) return;
            await InsertRowIfAbsentAsync(session, ct);
        }
        throw new InvalidOperationException("The organization profile row could not be created.");
    }

    /// <summary>Creates the single row unless it exists; a concurrent first write is no error (and leaves the transaction usable).</summary>
    private static async Task InsertRowIfAbsentAsync(DataSession session, CancellationToken ct)
    {
        await using var insert = session.Command(session.Dialect.InsertIfAbsent("meta.organization_profile", ["profileid"], ["kind"],
            "SELECT 1 AS profileid, CAST(NULL AS varchar(16)) AS kind"));
        await insert.ExecuteNonQueryAsync(ct);
    }
}
