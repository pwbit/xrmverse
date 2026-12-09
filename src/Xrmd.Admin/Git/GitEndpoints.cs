using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.Security;

namespace Xrmd.Admin.Git;

/// <summary>
/// The Git binding API (plan X.17a, task 4), <c>/authoring/git</c>: binds an unmanaged solution to a Git remote.
/// <list type="bullet">
/// <item><c>GET /bindings</c>, <c>GET /bindings/{solution}</c>: the status (System Administrator, or a caller holding <c>prvXrmvGitSession</c>).</item>
/// <item><c>PUT /bindings/{solution}</c> <c>{remote, host?, branch?, folder?, credential}</c>: binds (201); 409 when the solution is managed or
/// unknown, bound already, the organization is a production organization, or the installation has no secrets key. <c>DELETE</c> unbinds (204).</item>
/// <item><c>PUT /bindings/{solution}/credential</c>: replaces the credential. <c>GET /events?solution=&amp;top=</c>: the event log.</item>
/// </list>
/// Everything but the status is for System Administrators. The credential is protected with the installation key before it is stored and is
/// never returned, logged or put in an event: the status carries its kind, <c>set: true</c> and the id of the key that protected it.
/// </summary>
public static class GitEndpoints
{
    /// <summary>The purpose bound into the encryption of a Git credential (see <see cref="SecretProtector"/>).</summary>
    public const string CredentialPurpose = "git-credential";

    public const string MissingKeyMessage = "XRMD_SECRETS_KEY is not set: run `xrmd server upgrade` to create it.";

    private const int DefaultEventTake = 100;
    private const int MaxEventTake = 1000;
    private const int MaxTokenLength = 4096;
    private const int MaxPrivateKeyLength = 16384;
    private const int MaxIdLength = 64;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapGitEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/authoring/git").RequireAuthorization();
        group.MapGet("/bindings", (Func<HttpContext, Task<IResult>>)ListAsync).AddEndpointFilter<GitStatusFilter>();
        group.MapGet("/bindings/{solution}", (Func<HttpContext, Task<IResult>>)GetAsync).AddEndpointFilter<GitStatusFilter>();
        group.MapPost("/sessions/{solution}", (Func<HttpContext, Task<IResult>>)StartSessionAsync).AddEndpointFilter<GitSessionFilter>();
        // The status and the finish check the caller themselves: the owner of a session reads and finishes it without the privilege.
        group.MapGet("/sessions/{solution}", (Func<HttpContext, Task<IResult>>)SessionStatusAsync);
        group.MapPost("/sessions/{solution}/finish", (Func<HttpContext, Task<IResult>>)FinishSessionAsync);
        group.MapPost("/sessions/{solution}/break", (Func<HttpContext, Task<IResult>>)BreakSessionAsync).AddEndpointFilter<AdminOnlyFilter>();
        // X.17c: the cancel and its plan check the caller themselves (the owner of the session or a System Administrator).
        group.MapGet("/sessions/{solution}/cancel-plan", (Func<HttpContext, Task<IResult>>)CancelPlanAsync);
        group.MapPost("/sessions/{solution}/cancel", (Func<HttpContext, Task<IResult>>)CancelSessionAsync);
        group.MapPut("/bindings/{solution}", (Func<HttpContext, Task<IResult>>)BindAsync).AddEndpointFilter<AdminOnlyFilter>();
        group.MapDelete("/bindings/{solution}", (Func<HttpContext, Task<IResult>>)UnbindAsync).AddEndpointFilter<AdminOnlyFilter>();
        // X.17c: the required checks file, proposed as a pull request from xrmverse/checks (never written to the bound branch).
        group.MapPost("/bindings/{solution}/checks", (Func<HttpContext, Task<IResult>>)ProposeChecksAsync).AddEndpointFilter<AdminOnlyFilter>();
        group.MapPut("/bindings/{solution}/credential", (Func<HttpContext, Task<IResult>>)ReplaceCredentialAsync).AddEndpointFilter<AdminOnlyFilter>();
        group.MapGet("/events", (Func<HttpContext, Task<IResult>>)EventsAsync).AddEndpointFilter<AdminOnlyFilter>();
        // X.17c: the lock queries, for any customizer.
        group.MapGitLockEndpoints();
        return group;
    }

    // ---- status --------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ListAsync(HttpContext context)
    {
        var (store, ct) = (context.RequestServices.GetRequiredService<GitBindingStore>(), context.RequestAborted);
        await using var conn = await context.RequestServices.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        var session = new DataSession(conn, null);
        var list = new List<object>();
        foreach (var binding in await store.ListAsync(session, ct))
            list.Add(await StatusAsync(context.RequestServices, store, session, binding, ct));
        return Results.Json(list, WebJson);
    }

    private static async Task<IResult> GetAsync(HttpContext context)
    {
        var (store, ct) = (context.RequestServices.GetRequiredService<GitBindingStore>(), context.RequestAborted);
        await using var conn = await context.RequestServices.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        var session = new DataSession(conn, null);
        var solution = Solution(context);
        var binding = await store.GetAsync(session, solution, ct) ?? throw NotBound(solution);
        return Results.Json(await StatusAsync(context.RequestServices, store, session, binding, ct), WebJson);
    }

    /// <summary>The status of a binding: never the credential, only its kind, that it is set, and the id of the key that protected it.</summary>
    private static async Task<object> StatusAsync(IServiceProvider services, GitBindingStore store, DataSession session, GitBinding binding, CancellationToken ct)
    {
        var credential = await store.GetCredentialAsync(session, binding.SolutionId, ct);
        return new
        {
            solution = binding.Solution,
            remote = binding.Remote.AbsoluteUri,
            host = binding.Host,
            branch = binding.Branch,
            folder = binding.Folder,
            appFile = binding.AppFile,
            credential = new { kind = credential?.Kind, set = credential is not null, keyId = credential is null ? null : KeyIdOf(credential.ProtectedValue) },
            session = await services.GetRequiredService<GitSessionService>().ActiveStatusAsync(session, binding, ct),
            createdOn = binding.CreatedOn,
            createdBy = binding.CreatedBy,
        };
    }

    /// <summary>The key id of a protected value (<c>v1:{keyId}:…</c>); not secret, it only names the key.</summary>
    private static string? KeyIdOf(string protectedValue)
    {
        var parts = protectedValue.Split(':', 3);
        return parts.Length == 3 && parts[0] == "v1" ? parts[1] : null;
    }

    // ---- bind ----------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> BindAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var solutionName = Solution(context);
        var body = await ReadBodyAsync(context);

        var (remote, host) = GitRemote.Parse(RequiredString(body, "remote"), OptionalString(body, "host"));
        var branch = OptionalString(body, "branch")?.Trim() ?? "main";
        var folder = NormalizeFolder(OptionalString(body, "folder"), solutionName);
        Limit(remote.AbsoluteUri, "remote", GitColumnLimits.Remote);
        Limit(branch, "branch", GitColumnLimits.Branch);
        Limit(folder, "folder", GitColumnLimits.Folder);
        RequireBranch(branch);
        var appFile = OptionalString(body, "appFile")?.Trim();
        if (appFile is not null)
        {
            try { GitColumnLimits.RequireAppFile(appFile); }
            catch (ArgumentException ex)
            {
                throw new XrmdFaultException(ErrorCodes.InvalidArgument, ex.Message.Split('\n')[0].Replace(" (Parameter 'appfile')", ""), StatusCodes.Status400BadRequest);
            }
        }
        var credential = ReadCredential(body["credential"], host);

        var protector = services.GetRequiredService<SecretProtectorHolder>().Protector ?? throw MissingKey();
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var store = services.GetRequiredService<GitBindingStore>();

        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var session = new DataSession(conn, tx);
        try
        {
            // The profile row lock comes first, then the kind is read: the kind change to production takes the same lock.
            var kind = await services.GetRequiredService<OrganizationProfileStore>().LockAndGetKindAsync(session, ct);
            if (kind == OrganizationKinds.Production)
                throw Conflict("A production organization cannot be bound to a Git repository.");

            var (solutionId, uniqueName) = await FindUnmanagedSolutionAsync(session, solutionName, ct);
            if (await store.GetAsync(session, uniqueName, ct) is not null)
                throw Conflict($"The solution '{uniqueName}' is bound to a Git repository already: unbind it first.");

            var organization = await OrganizationIdAsync(session, ct);
            var protectedValue = Protect(protector, organization, credential);
            var binding = new GitBinding(solutionId, uniqueName, remote, host, branch, folder, DateTime.UtcNow, caller.UserId, appFile);
            try
            {
                await store.InsertAsync(session, binding, new GitCredential(credential.Kind, protectedValue), ct);
            }
            catch (GitBindingExistsException ex)
            {
                throw Conflict(ex.Message);
            }
            await services.GetRequiredService<GitEventLog>().WriteAsync(session, caller.UserId, GitEventKinds.Bind, uniqueName,
                $"remote: {remote.AbsoluteUri}; host: {host}; branch: {branch}; folder: {folder}; credential: {credential.Kind}" + (appFile is null ? "" : $"; appFile: {appFile}"),
                context.TraceIdentifier, ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await RollbackAsync(tx);
            throw;
        }

        var created = await ReadStatusAsync(services, solutionName, ct);
        return Results.Json(created, WebJson, statusCode: StatusCodes.Status201Created);
    }

    // ---- unbind --------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> UnbindAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var solution = Solution(context);
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var store = services.GetRequiredService<GitBindingStore>();
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var session = new DataSession(conn, tx);
        try
        {
            // The profile row lock first, as bind and start do: a session that starts now either commits before this check sees it or
            // finds the binding gone; its row is never cascaded away unseen.
            await services.GetRequiredService<OrganizationProfileStore>().LockAndGetKindAsync(session, ct);
            var binding = await store.GetAsync(session, solution, ct) ?? throw NotBound(solution);
            if (await HasActiveSessionAsync(services, session, binding, ct))
                throw Conflict($"The solution '{binding.Solution}' has an active Git session: finish or discard it before unbinding.");
            await store.DeleteAsync(session, binding.Solution, ct);
            await services.GetRequiredService<GitEventLog>().WriteAsync(session, caller.UserId, GitEventKinds.Unbind, binding.Solution,
                $"remote: {binding.Remote.AbsoluteUri}", context.TraceIdentifier, ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await RollbackAsync(tx);
            throw;
        }
        return Results.NoContent();
    }

    /// <summary>Whether a Git session is open (<c>active</c> or <c>finishing</c>) on the binding.</summary>
    private static async Task<bool> HasActiveSessionAsync(IServiceProvider services, DataSession session, GitBinding binding, CancellationToken ct) =>
        await services.GetRequiredService<GitSessionStore>().GetActiveAsync(session, binding.SolutionId, ct) is not null;

    // ---- sessions ------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> StartSessionAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var started = await services.GetRequiredService<GitSessionService>().StartAsync(caller.UserId, Solution(context), context.TraceIdentifier, ct);
        return Results.Json(started, WebJson, statusCode: StatusCodes.Status201Created);
    }

    /// <summary>
    /// <c>GET /sessions/{solution}</c>: a System Administrator or a holder of <c>prvXrmvGitSession</c> reads any session (404 when there is none); the
    /// owner of the solution's open or last session reads it without the privilege; anyone else gets 403, also for a solution that is not bound or has
    /// no session.
    /// </summary>
    private static async Task<IResult> SessionStatusAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var (caller, isAdministrator, privileged) = await GitPrivilegeFilter.ResolveAsync(context.RequestServices, GitSessionStatusMessage, ct);
        var status = await context.RequestServices.GetRequiredService<GitSessionService>()
            .StatusAsync(Solution(context), caller.UserId, isAdministrator || privileged, GitSessionStatusMessage, ct,
                includeChecks: !string.Equals(context.Request.Query["checks"], "false", StringComparison.OrdinalIgnoreCase));
        return Results.Json(status, WebJson);
    }

    /// <summary>The 403 of the session status.</summary>
    public const string GitSessionStatusMessage =
        "Reading a Git edit session requires the System Administrator role, the prvXrmvGitSession privilege, or being the owner of the session.";

    /// <summary>
    /// <c>POST /sessions/{solution}/finish?withConflicts=</c>: the owner of the session or a System Administrator (checked by the service, 403 otherwise);
    /// 202 <c>{state: "finishing"}</c>. The result (pull request, conflicts or refusal) is read from the status.
    /// </summary>
    private static async Task<IResult> FinishSessionAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var (caller, isAdministrator, _) = await GitPrivilegeFilter.ResolveAsync(services, GitSessionService.FinishDenied, ct);
        var withConflicts = false;
        if (context.Request.Query.TryGetValue("withConflicts", out var raw) && raw.Count > 0 && !bool.TryParse(raw[0], out withConflicts))
            throw new XrmdFaultException(ErrorCodes.InvalidArgument, "withConflicts must be true or false.", StatusCodes.Status400BadRequest);
        var finishing = await services.GetRequiredService<GitSessionService>().FinishAsync(caller.UserId, isAdministrator, Solution(context), withConflicts, ct);
        return Results.Json(finishing, WebJson, statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> BreakSessionAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var broken = await services.GetRequiredService<GitSessionService>().BreakAsync(caller.UserId, Solution(context), context.TraceIdentifier, ct);
        return Results.Json(broken, WebJson);
    }

    /// <summary>
    /// <c>GET /sessions/{solution}/cancel-plan</c>: what a cancel would do (plan X.17c), <c>{restored, changed, deleted, kept, dataLoss, mainCommit}</c>;
    /// the owner of the session or a System Administrator (403 otherwise); 409 when the session is not <c>active</c>.
    /// </summary>
    private static async Task<IResult> CancelPlanAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var (caller, isAdministrator, _) = await GitPrivilegeFilter.ResolveAsync(services, GitSessionCanceller.CancelDenied, ct);
        var plan = await services.GetRequiredService<GitSessionCanceller>().PlanAsync(caller, isAdministrator, Solution(context), ct);
        return Results.Json(plan, WebJson);
    }

    /// <summary>
    /// <c>POST /sessions/{solution}/cancel</c> <c>{expectedDataLoss: [{table, column?, rows?}], mainCommit?}</c> (plan X.17c): restores the organization to
    /// the bound branch and ends the session as <c>cancelled</c>; answers the plan applied. <c>expectedDataLoss</c> is required (<c>[]</c> when the plan
    /// drops no data). A plan that is not the one confirmed (another data loss, or main moved from <c>mainCommit</c>) is a 409 whose body carries the
    /// fresh plan next to the error: <c>{error: {code, message}, plan}</c>.
    /// </summary>
    private static async Task<IResult> CancelSessionAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var (caller, isAdministrator, _) = await GitPrivilegeFilter.ResolveAsync(services, GitSessionCanceller.CancelDenied, ct);
        var body = await ReadBodyAsync(context);
        var expected = ExpectedDataLoss(body);
        var mainCommit = OptionalString(body, "mainCommit")?.Trim();
        try
        {
            var plan = await services.GetRequiredService<GitSessionCanceller>()
                .CancelAsync(caller, isAdministrator, Solution(context), expected, mainCommit, context.TraceIdentifier, ct);
            return Results.Json(new { solution = Solution(context), state = GitSessionStates.Cancelled, plan }, WebJson);
        }
        catch (GitCancelPlanChangedException ex)
        {
            var code = "0x" + unchecked((uint)ErrorCodes.InvalidArgument).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new { error = new { code, message = ex.Message }, plan = ex.Plan }, WebJson, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>The required <c>expectedDataLoss</c> of a cancel: <c>[{table, column?, rows?}]</c> (the rows are informational).</summary>
    private static List<Xrmd.Core.Solutions.DataLossKey> ExpectedDataLoss(JsonObject body)
    {
        const string Shape = "'expectedDataLoss' is required: an array of {\"table\": string, \"column\": string or null, \"rows\": number}, [] when the plan drops no data.";
        if (body["expectedDataLoss"] is not JsonArray items) throw XrmdFaultException.InvalidArgument(Shape);
        var keys = new List<Xrmd.Core.Solutions.DataLossKey>();
        foreach (var item in items)
        {
            if (item is not JsonObject o || o["table"] is not JsonValue t || !t.TryGetValue<string>(out var table) || string.IsNullOrWhiteSpace(table))
                throw XrmdFaultException.InvalidArgument(Shape);
            string? column = null;
            if (o["column"] is { } c)
            {
                if (c is not JsonValue cv || !cv.TryGetValue<string>(out var given)) throw XrmdFaultException.InvalidArgument(Shape);
                column = string.IsNullOrWhiteSpace(given) ? null : given;
            }
            if (o["rows"] is { } r && (r is not JsonValue rv || !rv.TryGetValue<long>(out var rows) || rows < 0)) throw XrmdFaultException.InvalidArgument(Shape);
            keys.Add(new Xrmd.Core.Solutions.DataLossKey(table, column));
        }
        return keys;
    }

    /// <summary>
    /// <c>POST /bindings/{solution}/checks</c> (System Administrator, plan X.17c): writes the CI file of the host on the branch <c>xrmverse/checks</c> and opens the
    /// pull request "xrmverse: solution checks". 201 <c>{solution, state: "opened", branch, path, pullRequest}</c>; 200 with <c>state: "alreadyOpen"</c> and that pull request
    /// when one is open (nothing is opened), or <c>state: "inPlace"</c> when the bound branch holds the file already. 404 when the solution is not bound; 409 when the
    /// branch exists without an open pull request or the host refuses; 503 when the host cannot be reached.
    /// </summary>
    private static async Task<IResult> ProposeChecksAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var result = await services.GetRequiredService<GitChecksService>().ProposeAsync(caller.UserId, Solution(context), context.TraceIdentifier, ct);
        return Results.Json(result, WebJson, statusCode: result.State == GitChecksResult.Opened ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    // ---- credential ----------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ReplaceCredentialAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var services = context.RequestServices;
        var solution = Solution(context);
        var body = await ReadBodyAsync(context);
        // The body is {credential: {...}} as in the bind request; the credential object itself is accepted too.
        var node = body.ContainsKey("credential") ? body["credential"] : body;
        var protector = services.GetRequiredService<SecretProtectorHolder>().Protector;
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var store = services.GetRequiredService<GitBindingStore>();

        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var session = new DataSession(conn, tx);
        try
        {
            var binding = await store.GetAsync(session, solution, ct) ?? throw NotBound(solution);
            var credential = ReadCredential(node, binding.Host);
            if (protector is null) throw MissingKey();
            var before = await store.GetCredentialAsync(session, binding.SolutionId, ct);
            var protectedValue = Protect(protector, await OrganizationIdAsync(session, ct), credential);
            if (!await store.ReplaceCredentialAsync(session, binding.SolutionId, new GitCredential(credential.Kind, protectedValue), ct))
                throw NotBound(solution);
            await services.GetRequiredService<GitEventLog>().WriteAsync(session, caller.UserId, GitEventKinds.Credential, binding.Solution,
                $"credential: {before?.Kind ?? "none"} -> {credential.Kind}", context.TraceIdentifier, ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await RollbackAsync(tx);
            throw;
        }
        try
        {
            await ResumeFailedCommitsAsync(services, conn, solution, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The credential is saved; the failed rows wait for the next credential change (or the worker's own recovery).
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GitEndpoints))
                .LogWarning(ex, "The failed commits of {Solution} could not be resumed after the credential change.", solution);
        }
        return Results.Json(await ReadStatusAsync(services, solution, ct), WebJson);
    }

    /// <summary>
    /// After a credential change: the failed commits of the binding's open session (a refused credential) go back to the queue
    /// (<see cref="GitCommitQueueStore.ResetFailedAsync"/>) and the worker is woken. Outside the transaction: on PostgreSQL the pending-slot race of
    /// the reset would abort it.
    /// </summary>
    private static async Task ResumeFailedCommitsAsync(IServiceProvider services, System.Data.Common.DbConnection conn, string solution, CancellationToken ct)
    {
        var session = new DataSession(conn, null);
        if (await services.GetRequiredService<GitBindingStore>().GetAsync(session, solution, ct) is not { } binding) return;
        if (await services.GetRequiredService<GitSessionStore>().GetActiveAsync(session, binding.SolutionId, ct) is not { } open) return;
        if (await services.GetRequiredService<GitCommitQueueStore>().ResetFailedAsync(session, open.SessionId, ct) > 0)
            services.GetRequiredService<IGitCommitSignal>().Notify();
    }

    // ---- events --------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> EventsAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var solution = context.Request.Query.TryGetValue("solution", out var s) && !string.IsNullOrWhiteSpace(s) ? s.ToString() : null;
        var top = DefaultEventTake;
        if (context.Request.Query.TryGetValue("top", out var t) && !string.IsNullOrWhiteSpace(t))
        {
            if (!int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out top) || top < 1)
                throw XrmdFaultException.InvalidArgument($"The query option 'top' must be a positive number; got '{t}'.");
            top = Math.Min(top, MaxEventTake);
        }
        await using var conn = await context.RequestServices.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        var events = await context.RequestServices.GetRequiredService<GitEventLog>().ListAsync(new DataSession(conn, null), solution, top, ct);
        return Results.Json(events.Select(e => new
        {
            eventId = e.EventId,
            occurredOn = e.OccurredOn,
            userId = e.UserId,
            kind = e.Kind,
            solution = e.Solution,
            detail = e.Detail,
            correlationId = e.CorrelationId,
        }), WebJson);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    private static string Solution(HttpContext context)
    {
        var name = context.Request.RouteValues["solution"] as string ?? "";
        if (name.Length == 0 || name.Length > GitColumnLimits.Solution)
            throw XrmdFaultException.InvalidArgument($"The solution name must be 1 to {GitColumnLimits.Solution} characters long.");
        return name;
    }

    private static async Task<object> ReadStatusAsync(IServiceProvider services, string solution, CancellationToken ct)
    {
        var store = services.GetRequiredService<GitBindingStore>();
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        var session = new DataSession(conn, null);
        return await StatusAsync(services, store, session, await store.GetAsync(session, solution, ct) ?? throw NotBound(solution), ct);
    }

    /// <summary>The solution, which must exist, be unmanaged and not be one of the system solutions; else 409.</summary>
    private static async Task<(Guid Id, string UniqueName)> FindUnmanagedSolutionAsync(DataSession s, string name, CancellationToken ct)
    {
        var d = s.Dialect;
        await using var cmd = s.Command(
            $"SELECT solutionid, uniquename, {d.IsNull("ismanaged", d.BooleanLiteral(false))} FROM {s.DataTable("solution")} WHERE {d.TextKey("uniquename")} = {d.TextKey("@name")}");
        cmd.AddParameter("@name", DbType.String, name, GitColumnLimits.Solution);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) throw Conflict($"The solution '{name}' does not exist: only an existing unmanaged solution can be bound.");
        var (id, unique, managed) = (rd.GetGuid(0), rd.GetString(1), rd.GetBoolean(2));
        if (managed) throw Conflict($"The solution '{unique}' is managed: only an unmanaged solution can be bound to a Git repository.");
        if (id == SystemSeed.DefaultSolutionId || id == SystemSeed.ActiveSolutionId)
            throw Conflict($"The solution '{unique}' is a system solution: it cannot be bound to a Git repository.");
        return (id, unique);
    }

    /// <summary>
    /// The organization part of a credential's associated data: the immutable id of the <c>data.organization</c> row in its canonical
    /// lowercase "D" form, so a rename never invalidates a stored credential. No row fails explicitly (409).
    /// </summary>
    internal static async Task<string> OrganizationIdAsync(DataSession s, CancellationToken ct)
    {
        await using var cmd = s.Command(s.Dialect.Limit("SELECT organizationid FROM data.organization", "1"));
        var value = await cmd.ExecuteScalarAsync(ct);
        if (value is Guid id && id != Guid.Empty) return id.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
        throw Conflict("The organization has no row (data.organization is empty): a credential cannot be protected.");
    }

    private static string Protect(SecretProtector protector, string organization, CredentialInput credential)
    {
        try
        {
            return protector.Protect(CredentialPurpose, organization, credential.Plaintext);
        }
        catch (SecretProtectionException)
        {
            throw Conflict("The credential cannot be protected with the installation's secrets key.");
        }
    }

    private static async Task RollbackAsync(DbTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The transaction is already gone: nothing is committed.
        }
    }

    internal static XrmdFaultException Conflict(string message) => new(ErrorCodes.InvalidArgument, message, StatusCodes.Status409Conflict);

    private static XrmdFaultException MissingKey() => Conflict(MissingKeyMessage);

    internal static XrmdFaultException NotBound(string solution) =>
        new(ErrorCodes.ObjectDoesNotExist, $"The solution '{solution}' is not bound to a Git repository.", StatusCodes.Status404NotFound);

    private static void Limit(string value, string name, int max)
    {
        if (value.Length > max) throw XrmdFaultException.InvalidArgument($"'{name}' is {value.Length} characters long; at most {max} are allowed.");
    }

    private static void RequireBranch(string branch)
    {
        if (branch.Length == 0 || branch.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            || branch.Contains("..", StringComparison.Ordinal) || branch.StartsWith('-') || branch.StartsWith('/') || branch.EndsWith('/')
            || branch.EndsWith(".lock", StringComparison.Ordinal) || branch.Contains("@{", StringComparison.Ordinal))
            throw XrmdFaultException.InvalidArgument("'branch' is not a valid Git branch name.");
    }

    /// <summary>The folder inside the repository: relative, forward slashes, no <c>..</c>; the default is <c>src/{solution}</c>.</summary>
    private static string NormalizeFolder(string? folder, string solution)
    {
        if (string.IsNullOrWhiteSpace(folder)) return GitBinding.DefaultFolder(solution);
        var value = folder.Trim().TrimEnd('/');
        var segments = value.Split('/');
        if (value.Length == 0 || value.StartsWith('/') || value.Contains('\\') || value.Any(char.IsControl)
            || segments.Any(x => x.Length == 0 || x is "." or ".." || x.Equals(".git", StringComparison.OrdinalIgnoreCase))
            || (value.Length >= 2 && value[1] == ':'))
            throw XrmdFaultException.InvalidArgument("'folder' must be a relative path inside the repository, with '/' separators and no '.' or '..' segments.");
        return value;
    }

    // ---- request body --------------------------------------------------------------------------------------------------------

    private static async Task<JsonObject> ReadBodyAsync(HttpContext context)
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? throw XrmdFaultException.InvalidArgument("The request body must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // The message of a JsonException can quote the input: it is not repeated, a credential may be in it.
            throw XrmdFaultException.InvalidArgument("The request body must be a JSON object, as application/json.");
        }
    }

    private static string? OptionalString(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => throw XrmdFaultException.InvalidArgument($"'{name}' must be a string."),
        };

    private static string RequiredString(JsonObject body, string name) =>
        OptionalString(body, name) is { Length: > 0 } s && !string.IsNullOrWhiteSpace(s) ? s : throw XrmdFaultException.InvalidArgument($"'{name}' is required.");

    /// <summary>A validated credential: its kind and the text the protector encrypts (the token, or the JSON of the app credential).</summary>
    private sealed class CredentialInput(string kind, string plaintext)
    {
        public string Kind { get; } = kind;
        public string Plaintext { get; } = plaintext;
    }

    /// <summary>Reads <c>{kind, appId?, installationId?, privateKey?, token?}</c>. A message never echoes a value.</summary>
    private static CredentialInput ReadCredential(JsonNode? node, string host)
    {
        if (node is not JsonObject credential) throw XrmdFaultException.InvalidArgument("'credential' is required: an object with a 'kind'.");
        var kind = OptionalString(credential, "kind");
        switch (kind)
        {
            case GitCredentialKinds.Token:
            {
                var token = OptionalString(credential, "token")?.Trim();
                if (string.IsNullOrEmpty(token)) throw XrmdFaultException.InvalidArgument("A 'token' credential needs a 'token'.");
                if (token.Length > MaxTokenLength || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                    throw XrmdFaultException.InvalidArgument($"The 'token' must be at most {MaxTokenLength} characters, without white space.");
                return new CredentialInput(GitCredentialKinds.Token, token);
            }
            case GitCredentialKinds.GitHubApp:
            {
                if (host != GitHosts.GitHub)
                    throw XrmdFaultException.InvalidArgument("A 'githubApp' credential is only for a github host; use a 'token' for this host.");
                var appId = IdOf(credential, "appId");
                var installationId = IdOf(credential, "installationId");
                var privateKey = OptionalString(credential, "privateKey")?.Trim();
                if (string.IsNullOrEmpty(privateKey)) throw XrmdFaultException.InvalidArgument("A 'githubApp' credential needs a 'privateKey' (PEM).");
                if (privateKey.Length > MaxPrivateKeyLength || !privateKey.StartsWith("-----BEGIN ", StringComparison.Ordinal)
                    || !privateKey.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                    throw XrmdFaultException.InvalidArgument("The 'privateKey' must be a PEM private key.");
                return new CredentialInput(GitCredentialKinds.GitHubApp,
                    JsonSerializer.Serialize(new { appId, installationId, privateKey }, WebJson));
            }
            default:
                throw XrmdFaultException.InvalidArgument($"The credential kind must be one of: {GitCredentialKinds.GitHubApp}, {GitCredentialKinds.Token}.");
        }
    }

    private static string IdOf(JsonObject credential, string name)
    {
        var text = credential[name] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
            JsonValue v when v.TryGetValue<long>(out var n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
        if (string.IsNullOrEmpty(text) || text.Length > MaxIdLength || text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw XrmdFaultException.InvalidArgument($"A 'githubApp' credential needs '{name}' (letters, digits, '-' and '_', at most {MaxIdLength}).");
        return text;
    }
}

/// <summary>Binding status endpoints: a System Administrator, or a caller holding <c>prvXrmvGitSession</c> (Global); else 403.</summary>
public sealed class GitStatusFilter : GitPrivilegeFilter
{
    public const string Message = "Reading the Git bindings requires the System Administrator role or the prvXrmvGitSession privilege.";

    protected override string Denial => Message;
}

/// <summary>Starting an edit session: a System Administrator, or a caller holding <c>prvXrmvGitSession</c> (Global); else 403.</summary>
public sealed class GitSessionFilter : GitPrivilegeFilter
{
    public const string Message = "Starting a Git edit session requires the System Administrator role or the prvXrmvGitSession privilege.";

    protected override string Denial => Message;
}

/// <summary>The check behind both: administrator or holder of <c>prvXrmvGitSession</c>.</summary>
public abstract class GitPrivilegeFilter : IEndpointFilter
{
    protected abstract string Denial { get; }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var (_, isAdministrator, privileged) = await ResolveAsync(http.RequestServices, Denial, http.RequestAborted);
        if (!isAdministrator && !privileged) throw Denied();
        return await next(context);
    }

    /// <summary>
    /// The caller, whether it is a System Administrator and whether it holds <c>prvXrmvGitSession</c> (not asked of an administrator); a caller the
    /// resolver refuses (403) gets 403 with <paramref name="denial"/>.
    /// </summary>
    internal static async Task<(Caller Caller, bool IsAdministrator, bool Privileged)> ResolveAsync(IServiceProvider services, string denial, CancellationToken ct)
    {
        Caller caller;
        try
        {
            caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        }
        catch (XrmdFaultException ex) when (ex.HttpStatus == StatusCodes.Status403Forbidden)
        {
            throw new XrmdFaultException(ErrorCodes.PrivilegeDenied, denial, StatusCodes.Status403Forbidden);
        }
        var guard = services.GetRequiredService<SecurityGuard>();
        if (await guard.IsAdministratorAsync(caller, ct)) return (caller, true, false);
        return (caller, false, await guard.HoldsPrivilegeAsync(caller, PrivilegeNames.GitSession, ct));
    }

    private XrmdFaultException Denied() => new(ErrorCodes.PrivilegeDenied, Denial, StatusCodes.Status403Forbidden);
}
