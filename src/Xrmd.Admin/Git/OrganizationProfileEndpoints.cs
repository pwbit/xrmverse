using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;

namespace Xrmd.Admin.Git;

/// <summary>
/// <c>GET|PUT /admin/organization/profile</c> (plan X.17a, task 3): the kind of the organization (<c>development|test|production</c>,
/// null when not set). The group already requires the System Administrator role. Setting <c>production</c> while a solution is bound to
/// a Git repository is a 409 ("unbind first"); every successful change writes an <c>organizationKind</c> event in its transaction.
/// </summary>
public static class OrganizationProfileEndpoints
{
    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapOrganizationProfileEndpoints(this RouteGroupBuilder admin)
    {
        admin.MapGet("/organization/profile", (Func<HttpContext, Task<IResult>>)GetAsync);
        admin.MapPut("/organization/profile", (Func<HttpContext, Task<IResult>>)PutAsync);
        return admin;
    }

    private static async Task<IResult> GetAsync(HttpContext context)
    {
        var services = context.RequestServices;
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(context.RequestAborted);
        var kind = await services.GetRequiredService<OrganizationProfileStore>().GetKindAsync(new DataSession(conn, null), context.RequestAborted);
        return Results.Json(new { kind }, WebJson);
    }

    private static async Task<IResult> PutAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var kind = await ReadKindAsync(context);
        var services = context.RequestServices;
        var caller = await services.GetRequiredService<CallerResolver>().ResolveAsync(ct);
        var profile = services.GetRequiredService<OrganizationProfileStore>();
        await using var conn = await services.GetRequiredService<IDbConnectionFactory>().OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var session = new DataSession(conn, tx);
        try
        {
            // The row lock comes first (the UPDATE of the profile), then the check: a bind in flight holds the same lock until it commits,
            // so the list below sees its binding, and a bind that starts later sees the new kind.
            var before = await profile.LockAndGetKindAsync(session, ct);
            await profile.SetKindAsync(session, kind, ct);
            if (kind == OrganizationKinds.Production)
            {
                var bound = await services.GetRequiredService<GitBindingStore>().ListAsync(session, ct);
                if (bound.Count > 0)
                    throw new XrmdFaultException(ErrorCodes.InvalidArgument,
                        $"The organization cannot become a production organization while solutions are bound to a Git repository ({string.Join(", ", bound.Select(b => b.Solution))}): unbind first.",
                        StatusCodes.Status409Conflict);
            }
            // A PUT that changes nothing writes no event.
            if (before != kind)
                await services.GetRequiredService<GitEventLog>().WriteAsync(session, caller.UserId, GitEventKinds.OrganizationKind, "",
                    $"kind: {before ?? "not set"} -> {kind ?? "not set"}", context.TraceIdentifier, ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // The transaction is already gone: nothing is committed.
            }
            throw;
        }
        return Results.Json(new { kind }, WebJson);
    }

    /// <summary>The <c>kind</c> of the body: one of <see cref="OrganizationKinds"/> or null (clears it); anything else is a 400.</summary>
    private static async Task<string?> ReadKindAsync(HttpContext context)
    {
        JsonObject body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? [];
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            throw XrmdFaultException.InvalidArgument("The request body must be a JSON object, as application/json.");
        }
        var kind = body["kind"] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => throw XrmdFaultException.InvalidArgument("'kind' must be a string."),
        };
        if (kind is not null && !OrganizationKinds.All.Contains(kind))
            throw XrmdFaultException.InvalidArgument($"The organization kind '{kind}' is not one of: {string.Join(", ", OrganizationKinds.All)}.");
        return kind;
    }
}
