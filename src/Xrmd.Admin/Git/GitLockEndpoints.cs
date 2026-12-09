using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Security;

namespace Xrmd.Admin.Git;

/// <summary>
/// The lock queries of the Git edit sessions (plan X.17c), under <c>/authoring/git</c>, for any customizer (System Administrator, or a caller
/// holding <c>prvReadSolution</c>); else 403:
/// <list type="bullet">
/// <item><c>GET /sessions</c>: the open sessions (<c>active</c>, <c>finishing</c>, <c>cancelling</c>) of the organization, oldest first:
/// <c>[{ solution, owner, ownerId, startedOn, state }]</c>.</item>
/// <item><c>GET /locks/{componentType}/{objectId}</c>: whether an open session locks the component (directly, or through its table, as the
/// change hook decides): <c>{ locked, solution, owner, mine, state }</c>; <c>mine</c> is true when the caller owns that session and may change the
/// component (false while the session is <c>cancelling</c>: only the cancel changes it then); <c>state</c> is the session's state. When several
/// sessions lock it, one that refuses the caller is the one answered.</item>
/// </list>
/// </summary>
public static class GitLockEndpoints
{
    /// <summary>The privilege of the lock queries: reading solutions, which every customizer holds.</summary>
    public const string ReadSolution = "prvReadSolution";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapGitLockEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/sessions", (Func<HttpContext, Task<IResult>>)SessionsAsync).AddEndpointFilter<GitLockQueryFilter>();
        group.MapGet("/locks/{componentType}/{objectId}", (Func<HttpContext, Task<IResult>>)LockAsync).AddEndpointFilter<GitLockQueryFilter>();
        return group;
    }

    private static async Task<IResult> SessionsAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        await using var conn = await context.RequestServices.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        var session = new DataSession(conn, null);
        var bindings = context.RequestServices.GetRequiredService<GitBindingStore>();
        var names = (await bindings.ListAsync(session, ct)).ToDictionary(b => b.SolutionId, b => b.Solution);
        var list = new List<object>();
        foreach (var open in await context.RequestServices.GetRequiredService<GitSessionStore>().ListLockingAsync(session, ct))
        {
            if (!names.TryGetValue(open.SolutionId, out var solution)) continue;
            var owner = await GitSessionService.UserAsync(session, open.UserId, ct);
            list.Add(new { solution, owner = owner?.Name, ownerId = open.UserId, startedOn = open.StartedOn, state = open.State });
        }
        return Results.Json(list, WebJson);
    }

    private static async Task<IResult> LockAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var typeText = context.Request.RouteValues["componentType"] as string;
        var idText = context.Request.RouteValues["objectId"] as string;
        if (!int.TryParse(typeText, NumberStyles.None, CultureInfo.InvariantCulture, out var componentType))
            throw XrmdFaultException.InvalidArgument($"The component type must be a number; got '{typeText}'.");
        if (!Guid.TryParse(idText, out var objectId))
            throw XrmdFaultException.InvalidArgument($"The object id must be a GUID; got '{idText}'.");
        var caller = await context.RequestServices.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        await using var conn = await context.RequestServices.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        var session = new DataSession(conn, null);
        var locks = await GitChangeSink.LocksOfAsync(session, componentType, objectId, ct);
        if (locks.Count == 0)
            return Results.Json(new { locked = false, solution = (string?)null, owner = (string?)null, mine = false, state = (string?)null }, WebJson);
        // A lock that refuses the caller wins over the caller's own: the component can be changed only when every lock on it is the caller's
        // and none is being cancelled (a cancelling session refuses its owner too, as the change hook does).
        var held = locks.FirstOrDefault(l => l.UserId != caller.UserId || l.State == GitSessionStates.Cancelling);
        var mine = held.Solution is null;
        if (mine) held = locks[0];
        var owner = await GitSessionService.UserAsync(session, held.UserId, ct);
        return Results.Json(new { locked = true, solution = held.Solution, owner = owner?.Name ?? held.UserId.ToString("D"), mine, state = held.State },
            WebJson);
    }
}

/// <summary>The lock queries: a System Administrator, or a caller holding <c>prvReadSolution</c>; else 403.</summary>
public sealed class GitLockQueryFilter : IEndpointFilter
{
    public const string Message = "Reading the Git edit session locks requires the prvReadSolution privilege.";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var ct = http.RequestAborted;
        Caller caller;
        try
        {
            caller = await http.RequestServices.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        }
        catch (XrmdFaultException ex) when (ex.HttpStatus == StatusCodes.Status403Forbidden)
        {
            throw Denied();
        }
        var guard = http.RequestServices.GetRequiredService<SecurityGuard>();
        if (!await guard.IsAdministratorAsync(caller, ct) && !await guard.HoldsPrivilegeAsync(caller, GitLockEndpoints.ReadSolution, ct)) throw Denied();
        return await next(context);
    }

    private static XrmdFaultException Denied() => new(ErrorCodes.PrivilegeDenied, Message, StatusCodes.Status403Forbidden);
}
