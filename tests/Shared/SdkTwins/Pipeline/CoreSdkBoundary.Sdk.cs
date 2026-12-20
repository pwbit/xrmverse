using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Security;

namespace Xrmd.Pipeline;

/// <summary>
/// The SDK form of <see cref="NestedRequest"/>: runs a message through the pipeline within the current execution (see
/// <see cref="SdkCoreSdkBoundary.ExecuteCoreAsync"/>). Moved from the product with the members that took it (S.2i2b, Decision 6).
/// </summary>
public delegate Task<OrganizationResponse> SdkNestedRequest(OrganizationRequest request, CancellationToken ct);

/// <summary>
/// The test copy of the SDK members of <see cref="CoreSdkBoundary"/> that only tests call (S.2i2b, Decision 6): each crosses its
/// arguments into the model with a mirror of the call, which it registers for the model request (<see cref="SdkMirror.Register"/>),
/// calls the product's internal member (<see cref="CoreSdkBoundary.CoreAsync"/>, <see cref="CoreSdkBoundary.ImageAsync"/>) and
/// crosses the answer back with the same mirror.
/// </summary>
internal static class SdkCoreSdkBoundary
{
    /// <summary>
    /// <see cref="IPipelineCore.ExecuteCoreAsync"/> on an SDK request. <paramref name="nested"/> runs a message through the pipeline as
    /// the same caller, at the same depth, in <paramref name="session"/>'s transaction (its steps fire and the security guard checks
    /// it): a core operation that writes a record the way a message would (e.g. the Update of a record by CommitFileBlocksUpload) uses
    /// it, and gets the SDK request the core built (its CLR type and the marks keyed on it, such as <see cref="CascadeHint"/>, are
    /// kept); without it a file message is refused (<see cref="InvalidOperationException"/>). <paramref name="serverSetValues"/> are the
    /// columns the server writes on a Create (plan 4.1c, <see cref="InvocationContext.ServerSetValues"/>), as SDK values: set after the
    /// Target is validated, so a column not valid for Create may be among them; the Target never holds them. Null for every other call.
    /// </summary>
    /// <inheritdoc cref="IPipelineCore.ExecuteCoreAsync" path="/exception"/>
    public static async Task<OrganizationResponse> ExecuteCoreAsync(IPipelineCore core, OrganizationRequest request, Caller caller,
        DataSession session, SdkNestedRequest? nested = null, IReadOnlyDictionary<string, object?>? serverSetValues = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        var (mirror, model) = Cross(request);
        var response = await CoreSdkBoundary.CoreAsync(core, model, mirror,
            new CoreCall(caller, session, Nested(mirror, nested), serverSetValues), ct);
        return mirror.Out(response)!;
    }

    /// <inheritdoc cref="IPipelineCore.WrittenEntities"/>
    /// <remarks>
    /// The answer depends only on the message name and the <c>Relationship</c> parameter, so the model request holds those two: the rest
    /// of the request (a bulk request's targets) is not converted.
    /// </remarks>
    public static IReadOnlyCollection<string> WrittenEntities(IPipelineCore core, OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(request);
        var model = new Request { Name = request.RequestName };
        if (request.Parameters.TryGetValue("Relationship", out var relationship))
            model.Parameters["Relationship"] = relationship is Relationship sdk ? sdk.ToModel() : relationship;
        return core.WrittenEntities(model);
    }

    /// <inheritdoc cref="IPipelineCore.LockExistsAsync"/>
    public static Task<bool> LockExistsAsync(IPipelineCore core, EntityReference target, DataSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(target);
        return core.LockExistsAsync(target.ToModel(), session, ct);
    }

    /// <inheritdoc cref="IPipelineCore.RetrieveImageAsync"/>
    /// <remarks>
    /// The image is converted once, into the call's mirror (<see cref="CoreSdkBoundary.ImageAsync"/>), so the caller gets the core's own
    /// <c>Entity</c>, the record's twin there, and nothing is converted back.
    /// </remarks>
    public static Task<Entity?> RetrieveImageAsync(IPipelineCore core, EntityReference target, string[]? attributes,
        DataSession session, CancellationToken ct = default) =>
        RetrieveImageAsync(core, target, attributes, session, new SdkMirror(), ct);

    /// <summary><see cref="RetrieveImageAsync(IPipelineCore, EntityReference, string[], DataSession, CancellationToken)"/> with the
    /// call's mirror named by the caller (tests count what crosses it).</summary>
    internal static async Task<Entity?> RetrieveImageAsync(IPipelineCore core, EntityReference target, string[]? attributes,
        DataSession session, SdkMirror mirror, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(target);
        var model = (RecordReference)mirror.In(target)!;
        var record = await CoreSdkBoundary.ImageAsync(core, model, attributes, session, mirror, ct);
        if (record is null) return null;
        return mirror.TryGetSdk(record, out var sdk) ? (Entity)sdk! : (Entity?)mirror.Out(record);
    }

    /// <summary>
    /// The SDK twin of <see cref="AccessTeamRules.MarkChecked(Request, AccessTeamRules.RecordTeamTarget)"/>: the mark stays on
    /// <paramref name="request"/> until its crossing into the model copies it onto the model request (<see cref="CopyMark"/>).
    /// </summary>
    public static void MarkChecked(OrganizationRequest request, AccessTeamRules.RecordTeamTarget target)
    {
        ArgumentNullException.ThrowIfNull(request);
        SdkChecked.AddOrUpdate(request, target);
    }

    /// <summary>
    /// The record team marks a direct SDK caller of the core leaves on its SDK request, until it crosses (<see cref="CopyMark"/>).
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OrganizationRequest, AccessTeamRules.RecordTeamTarget> SdkChecked = new();

    /// <summary>
    /// The model response of an SDK response that crosses back to a model caller (the nested delegates use it):
    /// an unread shell (<see cref="SdkMirror.Shell"/>) when it has no model twin yet or its twin is still an unread shell; otherwise its
    /// twin, read in first (in before out), so an SDK change made since it last crossed is kept.
    /// </summary>
    private static Response ModelResponse(SdkMirror mirror, OrganizationResponse sdk)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        ArgumentNullException.ThrowIfNull(sdk);
        return mirror.TryGetModel(sdk, out var model) && model is Response twin && !mirror.IsUnread(twin)
            ? mirror.In(sdk)!
            : mirror.Shell(sdk);
    }

    /// <summary>
    /// The model twin of an SDK request in a mirror of its own, registered for it. An SDK request has no chain mirror of its own (only a
    /// model request is registered), so every call gets a fresh one; both directions of the call use it. A record team mark the caller
    /// left on the SDK request goes onto the model request (<see cref="CopyMark"/>), as the pipeline copies the audit action at its
    /// crossing.
    /// </summary>
    private static (SdkMirror Mirror, Request Model) Cross(OrganizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mirror = new SdkMirror();
        var model = mirror.In(request)!;
        SdkMirror.Register(model, mirror);
        CopyMark(request, model);
        return (mirror, model);
    }

    /// <summary>
    /// The record team mark of the SDK request <paramref name="from"/> (<see cref="MarkChecked"/>), copied onto its model request
    /// <paramref name="to"/> when the request crosses into the model (<see cref="Cross"/>), as the pipeline copies the audit action.
    /// Nothing when it has none.
    /// </summary>
    private static void CopyMark(OrganizationRequest from, Request to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (SdkChecked.TryGetValue(from, out var target)) AccessTeamRules.MarkChecked(to, target);
    }

    /// <summary>
    /// An SDK nested delegate as a model one, through the call's mirror: the model request the core hands over is written out into its
    /// SDK twin (the core's own request), and the SDK response comes back as an unread shell (or, when it already crossed, read in).
    /// </summary>
    private static NestedRequest? Nested(SdkMirror mirror, SdkNestedRequest? nested) =>
        nested is null
            ? null
            : async (request, ct) => ModelResponse(mirror, await nested(mirror.Out(request)!, ct));
}
