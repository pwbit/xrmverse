using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;

namespace Xrmd.Core.Elastic;

/// <summary>
/// S.2e4d1 (Decision 2): the SDK half of <see cref="ElasticRecordKey"/>, for the SDK callers that stay (<c>ElasticUpsert</c>, the
/// organization service's rollup target). Each member reads its SDK sources and calls the model
/// member with no value conversion: the table's own model (<see cref="SdkMetadataView.ToModel(EntityMetadata)"/>), the key attributes
/// copied in order, a request holding only the <c>partitionId</c> parameters and a record holding only the target's <c>partitionid</c>.
/// Key and partition values are a <see cref="Guid"/>, a <see cref="string"/> or refused by type, so every fault and text is the model
/// member's. Transitional: removed with the SDK callers (S.2e4d2, S.2f).
/// </summary>
public readonly partial record struct ElasticRecordKey
{
    /// <summary>The SDK half of <see cref="From(Xrmd.Model.Metadata.TableDefinition, Guid, IDictionary{string, object?}?, Request?, Record?)"/>.</summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static ElasticRecordKey From(EntityMetadata m, Guid id, KeyAttributeCollection? keys, OrganizationRequest? request,
        Entity? target = null)
    {
        ArgumentNullException.ThrowIfNull(m);
        return From(m.ToModel(), id, KeysOf(keys), PartitionRequestOf(request), PartitionTargetOf(target));
    }

    /// <summary>The SDK half of <see cref="Of(Xrmd.Model.Metadata.TableDefinition, RecordReference, Request?)"/>.</summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static ElasticRecordKey? Of(EntityMetadata m, EntityReference target, OrganizationRequest? request)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(target);
        return Of(m.ToModel(), ReferenceOf(target), PartitionRequestOf(request));
    }

    /// <summary>
    /// The SDK half of <see cref="Normalize(Xrmd.Model.Metadata.TableDefinition, RecordReference)"/>: the filled id is copied back into
    /// <paramref name="reference"/>.
    /// </summary>
    /// <exception cref="XrmdFaultException">As the model member.</exception>
    public static void Normalize(EntityMetadata m, EntityReference reference)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.KeyAttributes is not { Count: > 0 }) return;
        var model = ReferenceOf(reference);
        Normalize(m.ToModel(), model);
        reference.Id = model.Id;
    }

    /// <summary>The key attributes copied in order, their values as they are; null when there are none.</summary>
    private static Dictionary<string, object?>? KeysOf(KeyAttributeCollection? keys)
    {
        if (keys is null) return null;
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in keys) copy[name] = value;
        return copy;
    }

    /// <summary>A reference holding the logical name, the id and the key attributes of <paramref name="target"/>.</summary>
    private static RecordReference ReferenceOf(EntityReference target) => new()
    {
        LogicalName = target.LogicalName ?? "",
        Id = target.Id,
        KeyAttributes = KeysOf(target.KeyAttributes) ?? new Dictionary<string, object?>(StringComparer.Ordinal),
    };

    /// <summary>
    /// A request of <paramref name="request"/>'s name holding only its parameters named <c>partitionId</c> in any case (in order,
    /// values as they are); null for no request.
    /// </summary>
    private static Request? PartitionRequestOf(OrganizationRequest? request)
    {
        if (request is null) return null;
        var model = new Request { Name = request.RequestName };
        foreach (var (name, value) in request.Parameters)
            if (string.Equals(name, PartitionIdParameter, StringComparison.OrdinalIgnoreCase))
                model.Parameters[name] = value;
        return model;
    }

    /// <summary>A record holding only the <c>partitionid</c> value of <paramref name="target"/> when it has one; null for no target.</summary>
    private static Record? PartitionTargetOf(Entity? target)
    {
        if (target is null) return null;
        var model = new Record(target.LogicalName ?? "", target.Id);
        if (target.Attributes.TryGetValue(ElasticTables.PartitionId, out var partition))
            model[ElasticTables.PartitionId] = partition;
        return model;
    }
}

/// <summary>
/// S.2e4d1 (Decision 4): the SDK half of <see cref="ElasticRecords"/>, for the SDK callers that stay (<c>ElasticUpsert</c>,
/// <c>ElasticBulkMessages</c>, the organization service, the file messages' Update). <see cref="FindAsync(DataSession, EntityMetadata, ElasticRecordKey, bool, CancellationToken)"/>,
/// <see cref="StoredPartitionAsync(DataSession, EntityMetadata, Guid, CancellationToken)"/> and <see cref="WithSessionTokenAsync"/>
/// call the model members on the table's own model (<see cref="SdkMetadataView.ToModel(EntityMetadata)"/>); the others are SDK-edge
/// members, moved as they were. Transitional: removed with the SDK callers (S.2e4d2, S.2f).
/// </summary>
public static partial class ElasticRecords
{
    /// <summary>The SDK half of <see cref="FindAsync(DataSession, Xrmd.Model.Metadata.TableDefinition, ElasticRecordKey, bool, CancellationToken)"/>.</summary>
    public static Task<(bool Found, string? Partition)> FindAsync(DataSession s, EntityMetadata m, ElasticRecordKey key, bool lockRow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(m);
        return FindAsync(s, m.ToModel(), key, lockRow, ct);
    }

    /// <summary>The SDK half of <see cref="StoredPartitionAsync(DataSession, Xrmd.Model.Metadata.TableDefinition, Guid, CancellationToken)"/>.</summary>
    public static Task<(bool Found, string? Partition)> StoredPartitionAsync(DataSession s, EntityMetadata m, Guid id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(m);
        return StoredPartitionAsync(s, m.ToModel(), id, ct);
    }

    /// <summary>
    /// The Update a file message (CommitFileBlocksUpload, DeleteFile) runs on the record of <paramref name="target"/>, which it
    /// names by id alone: on an elastic table it carries the partition the row is stored in as the <c>partitionId</c> parameter,
    /// so that a row stored with a partition is found (final review I2). A plain Update by id elsewhere.
    /// </summary>
    public static async Task<UpdateRequest> FileUpdateAsync(DataSession s, EntityMetadata m, Entity target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(target);
        var update = new UpdateRequest { Target = target };
        if (ElasticTables.IsElastic(m) && await StoredPartitionAsync(s, m, target.Id, ct) is (true, { } partition))
            update[ElasticRecordKey.PartitionIdParameter] = partition;
        return update;
    }

    /// <summary>
    /// Adds <see cref="SessionToken"/> to <paramref name="response"/> after a write of the row <paramref name="id"/> of an elastic
    /// table: the model <see cref="SessionTokenAsync"/>. Nothing for a standard table.
    /// </summary>
    public static async Task<T> WithSessionTokenAsync<T>(DataSession s, EntityMetadata m, Guid id, T response, CancellationToken ct)
        where T : OrganizationResponse
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(response);
        if (await SessionTokenAsync(s, m.ToModel(), id, ct) is { } token) response.Results[SessionToken] = token;
        return response;
    }

    /// <summary>
    /// <paramref name="to"/> with the parameters of <paramref name="from"/> that name the row's partition (<c>partitionId</c>), so
    /// the request the organization service rebuilds for the pipeline keeps them.
    /// </summary>
    public static T CarryParameters<T>(OrganizationRequest from, T to) where T : OrganizationRequest
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        foreach (var (name, value) in from.Parameters)
            if (string.Equals(name, ElasticRecordKey.PartitionIdParameter, StringComparison.OrdinalIgnoreCase))
                to[name] = value;
        return to;
    }

    /// <summary><paramref name="to"/> with the <see cref="SessionToken"/> of <paramref name="from"/>, if any.</summary>
    public static T CarrySessionToken<T>(OrganizationResponse from, T to) where T : OrganizationResponse
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.Results.TryGetValue(SessionToken, out var token)) to.Results[SessionToken] = token;
        return to;
    }

    /// <summary>
    /// True when the Retrieve or Delete of <paramref name="target"/> must reach the pipeline with the reference as given (its key
    /// attributes and partition): a reference by key, or any reference to an elastic table.
    /// </summary>
    public static bool NeedsKey(EntityMetadata m, EntityReference target)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(target);
        return target.KeyAttributes is { Count: > 0 } || ElasticTables.IsElastic(m);
    }
}
