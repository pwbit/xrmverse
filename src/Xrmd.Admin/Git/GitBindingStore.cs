using System.Data;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;

namespace Xrmd.Admin.Git;

/// <summary>A row of <c>meta.git_binding</c>: the Git repository an unmanaged solution is bound to.</summary>
public sealed record GitBinding(Guid SolutionId, string Solution, Uri Remote, string Host, string Branch, string Folder, DateTime CreatedOn, Guid CreatedBy, string? AppFile = null)
{
    /// <summary>The longest <see cref="AppFile"/>.</summary>
    public const int MaxAppFileLength = 400;

    /// <summary>The folder a binding uses when none is given: <c>src/{SolutionUniqueName}</c>.</summary>
    public static string DefaultFolder(string solution)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(solution);
        return "src/" + solution;
    }
}

/// <summary>The column lengths of the Git tables (the same on SQL Server and PostgreSQL); a longer value is refused before any SQL.</summary>
internal static class GitColumnLimits
{
    public const int Solution = 128, Remote = 1024, Branch = 255, Folder = 512, CommitSha = 64, PullRequestUrl = 2000, AppFile = GitBinding.MaxAppFileLength, CredentialKind = 16, EventKind = 64, CorrelationId = 128;

    /// <summary>
    /// An app file is a repository path, as the folder of a binding: relative, forward slashes, no control character, no empty, blank, <c>.</c>,
    /// <c>..</c> or <c>.git</c> segment, at most 400 characters, ending with <c>.yaml</c>.
    /// </summary>
    public static void RequireAppFile(string value)
    {
        Require(value, "appfile", AppFile);
        var bad = value.Length == 0 || value.StartsWith('/') || value.Contains('\\') || (value.Length > 1 && value[1] == ':') || value.Any(char.IsControl)
            || !value.EndsWith(".yaml", StringComparison.Ordinal)
            || value.Split('/').Any(seg => seg is ".." or "." || seg.Trim().Length == 0 || seg.Equals(".git", StringComparison.OrdinalIgnoreCase));
        if (bad)
            throw new ArgumentException("The app file must be a relative repository path with forward slashes, no control character and no empty, '.', '..' or '.git' segment, ending with '.yaml'.", "appfile");
    }

    public static void Require(string? value, string column, int max)
    {
        ArgumentNullException.ThrowIfNull(value, column);
        if (value.Length > max)
            throw new ArgumentException($"The value of '{column}' is {value.Length} characters long; at most {max} are allowed.", column);
    }
}

/// <summary>A row of <c>meta.git_credential</c>: the kind (<c>githubApp|token</c>) and the value as the secret protector produced it.</summary>
public sealed record GitCredential(string Kind, string ProtectedValue);

/// <summary>The credential kinds of a binding.</summary>
public static class GitCredentialKinds
{
    public const string GitHubApp = "githubApp";
    public const string Token = "token";
}

/// <summary>A solution is bound already (one binding per solution).</summary>
public sealed class GitBindingExistsException(string solution) : Exception($"The solution '{solution}' is bound to a Git repository already.");

/// <summary>
/// The bindings of solutions to Git repositories (<c>meta.git_binding</c>, <c>meta.git_credential</c>, migrations 0023 and 0025), on the caller's
/// session so that a change and its event commit together. The store does not encrypt: <see cref="GitCredential.ProtectedValue"/> is
/// what the secret protector produced.
/// </summary>
public sealed class GitBindingStore
{
    private const string Columns = "solutionid, solution, remote, host, branch, folder, createdon, createdby, appfile";

    public async Task<GitBinding?> GetAsync(DataSession session, string solution, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_binding WHERE solution = @solution");
        cmd.AddParameter("@solution", DbType.String, solution, -1);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Read(rd) : null;
    }

    /// <summary>The binding of the solution with the id <paramref name="solutionId"/>, or null.</summary>
    public async Task<GitBinding?> GetByIdAsync(DataSession session, Guid solutionId, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_binding WHERE solutionid = @id");
        cmd.AddParameter("@id", DbType.Guid, solutionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Read(rd) : null;
    }

    public async Task<IReadOnlyList<GitBinding>> ListAsync(DataSession session, CancellationToken ct)
    {
        await using var cmd = session.Command($"SELECT {Columns} FROM meta.git_binding ORDER BY solution");
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<GitBinding>();
        while (await rd.ReadAsync(ct)) rows.Add(Read(rd));
        return rows;
    }

    /// <summary>The credential of a binding (its protected value), or null.</summary>
    public async Task<GitCredential?> GetCredentialAsync(DataSession session, Guid solutionId, CancellationToken ct)
    {
        await using var cmd = session.Command("SELECT kind, value FROM meta.git_credential WHERE solutionid = @id");
        cmd.AddParameter("@id", DbType.Guid, solutionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? new GitCredential(rd.GetString(0), rd.GetString(1)) : null;
    }

    /// <summary>Inserts the binding and its credential. Within the caller's transaction, both or neither.</summary>
    /// <exception cref="GitBindingExistsException">The solution has a binding already.</exception>
    public async Task InsertAsync(DataSession session, GitBinding binding, GitCredential credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(credential);
        if (binding.CreatedOn.Kind != DateTimeKind.Utc)
            throw new ArgumentException("CreatedOn must be a UTC time (DateTimeKind.Utc).", nameof(binding));
        GitColumnLimits.Require(binding.Solution, "solution", GitColumnLimits.Solution);
        GitColumnLimits.Require(binding.Remote.AbsoluteUri, "remote", GitColumnLimits.Remote);
        GitColumnLimits.Require(binding.Branch, "branch", GitColumnLimits.Branch);
        GitColumnLimits.Require(binding.Folder, "folder", GitColumnLimits.Folder);
        GitColumnLimits.Require(credential.Kind, "kind", GitColumnLimits.CredentialKind);
        if (binding.AppFile is not null) GitColumnLimits.RequireAppFile(binding.AppFile);
        try
        {
            await using (var cmd = session.Command($"INSERT INTO meta.git_binding ({Columns}) VALUES (@id, @solution, @remote, @host, @branch, @folder, @on, @by, @appfile)"))
            {
                cmd.AddParameter("@id", DbType.Guid, binding.SolutionId);
                cmd.AddParameter("@solution", DbType.String, binding.Solution, -1);
                cmd.AddParameter("@remote", DbType.String, binding.Remote.AbsoluteUri, -1);
                cmd.AddParameter("@host", DbType.String, binding.Host, -1);
                cmd.AddParameter("@branch", DbType.String, binding.Branch, -1);
                cmd.AddParameter("@folder", DbType.String, binding.Folder, -1);
                cmd.AddParameter("@on", DbType.DateTime2, binding.CreatedOn);
                cmd.AddParameter("@by", DbType.Guid, binding.CreatedBy);
                cmd.AddParameter("@appfile", DbType.String, binding.AppFile is null ? DBNull.Value : binding.AppFile, -1);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        catch (System.Data.Common.DbException ex) when (SqlDialects.Classify(ex) == DbErrorKind.UniqueViolation)
        {
            throw new GitBindingExistsException(binding.Solution);
        }
        await InsertCredentialAsync(session, binding.SolutionId, credential, ct);
    }

    /// <summary>Replaces the credential of an existing binding; false when the solution has no binding.</summary>
    public async Task<bool> ReplaceCredentialAsync(DataSession session, Guid solutionId, GitCredential credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credential);
        GitColumnLimits.Require(credential.Kind, "kind", GitColumnLimits.CredentialKind);
        await using var cmd = session.Command("UPDATE meta.git_credential SET kind = @kind, value = @value WHERE solutionid = @id");
        cmd.AddParameter("@id", DbType.Guid, solutionId);
        cmd.AddParameter("@kind", DbType.String, credential.Kind, -1);
        cmd.AddParameter("@value", DbType.String, credential.ProtectedValue, -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Removes the binding of the solution with its credential; false when there was none.</summary>
    public async Task<bool> DeleteAsync(DataSession session, string solution, CancellationToken ct)
    {
        // The credential goes with its binding (ON DELETE CASCADE).
        await using var cmd = session.Command("DELETE FROM meta.git_binding WHERE solution = @solution");
        cmd.AddParameter("@solution", DbType.String, solution, -1);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task InsertCredentialAsync(DataSession session, Guid solutionId, GitCredential credential, CancellationToken ct)
    {
        await using var cmd = session.Command("INSERT INTO meta.git_credential (solutionid, kind, value) VALUES (@id, @kind, @value)");
        cmd.AddParameter("@id", DbType.Guid, solutionId);
        cmd.AddParameter("@kind", DbType.String, credential.Kind, -1);
        cmd.AddParameter("@value", DbType.String, credential.ProtectedValue, -1);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static GitBinding Read(System.Data.Common.DbDataReader rd) =>
        new(rd.GetGuid(0), rd.GetString(1), new Uri(rd.GetString(2)), rd.GetString(3), rd.GetString(4), rd.GetString(5),
            DateTime.SpecifyKind(rd.GetDateTime(6), DateTimeKind.Utc), rd.GetGuid(7), rd.IsDBNull(8) ? null : rd.GetString(8));
}
