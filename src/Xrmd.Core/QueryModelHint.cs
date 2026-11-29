using System.Runtime.CompilerServices;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Query.Model;

namespace Xrmd.Core;

/// <summary>
/// The query a front end built as a <see cref="QueryModel"/> for a RetrieveMultiple, kept beside the model request (S.2e3c3b2a,
/// Decision 6): the request's <c>Query</c> is a placeholder naming the entity (what a plug-in sees), and the handler runs the model
/// while <c>Query</c> is still that placeholder instance.
/// </summary>
/// <remarks>
/// Only replacing <c>Query</c> is honoured: in-place edits of the placeholder (criteria, columns, orders...) are ignored, since the
/// placeholder does not carry the Web API's filters and falling back to it would drop them.
/// </remarks>
internal static class QueryModelHint
{
    private sealed record Hint(QueryModel Model, RecordQuery Placeholder);

    private static readonly ConditionalWeakTable<Request, Hint> Hints = new();

    /// <summary>Attaches <paramref name="model"/> to <paramref name="request"/>, valid while <c>Query</c> is <paramref name="placeholder"/>.</summary>
    public static void Attach(Request request, QueryModel model, RecordQuery placeholder)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(placeholder);
        Hints.AddOrUpdate(request, new Hint(model, placeholder));
    }

    /// <summary>The query attached to <paramref name="request"/> while its <c>Query</c> is still the placeholder, or null.</summary>
    public static QueryModel? Of(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Hints.TryGetValue(request, out var hint)
            && request.Parameters.TryGetValue("Query", out var query) && ReferenceEquals(query, hint.Placeholder)
            ? hint.Model
            : null;
    }
}
