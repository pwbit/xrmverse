using System.Text.Json.Nodes;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi;

// S.2f6b1: the SDK half of the record JSON. The writer and the reader work on the model records (ODataJson.cs,
// EntityCollectionJson.cs); these shims keep the SDK signatures for the callers not moved to the model yet (ActionController
// until S.2f6c5; MCP until S.2h): each converts with SdkRecords and calls its model twin. They go with their last caller
// (FunctionController stopped calling them in S.2f6c4b, Decision 7, and the SDK value writer ToJsonValue went with it).

public static partial class ODataJson
{
    /// <summary>The SDK twin of <c>ToJson(Record, …)</c>: <paramref name="e"/> as its model record, written by the model writer.</summary>
    public static JsonObject ToJson(Entity e, TableDefinition m, string baseUrl, IReadOnlyList<string>? select = null,
        bool includeFormattedValues = false, IReadOnlyDictionary<string, ODataExpand>? expands = null,
        IReadOnlyList<OneToManyRelationship>? relationships = null, IReadOnlyDictionary<string, IReadOnlySet<string>>? unreadable = null) =>
        ToJson((e ?? throw new ArgumentNullException(nameof(e))).ToModel(), m, baseUrl, select, includeFormattedValues, expands, relationships, unreadable);

    /// <summary>The SDK twin of <c>ToRecordJson(Record, …)</c>.</summary>
    internal static JsonObject ToRecordJson(Entity e, TableDefinition m, bool includeFormattedValues,
        IReadOnlyDictionary<string, ODataExpand>? expands = null, IReadOnlyList<OneToManyRelationship>? relationships = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? unreadable = null) =>
        ToRecordJson(e.ToModel(), m, includeFormattedValues, expands, relationships, unreadable);

    /// <summary>The SDK twin of <see cref="ReadRecord"/>: the record it reads, as an SDK <see cref="Entity"/>.</summary>
    public static Entity FromJson(JsonObject body, TableDefinition m, IMetadataStore store, bool replacePartyLists = false) =>
        ReadRecord(body, m, store, replacePartyLists).ToSdk();
}

public static partial class EntityCollectionJson
{
    /// <summary>The SDK twin of <c>ToJson(RecordCollection, …)</c>: <paramref name="c"/> as its model collection.</summary>
    public static JsonObject ToJson(EntityCollection c, TableDefinition m, string baseUrl, IReadOnlyList<string> select,
        bool includeFormattedValues, string? nextLink, IReadOnlyDictionary<string, ODataExpand>? expands = null,
        IReadOnlyList<OneToManyRelationship>? relationships = null, IReadOnlyDictionary<string, IReadOnlySet<string>>? unreadable = null,
        bool totalCountAnnotations = false) =>
        ToJson((c ?? throw new ArgumentNullException(nameof(c))).ToModel(), m, baseUrl, select, includeFormattedValues, nextLink, expands, relationships,
            unreadable, totalCountAnnotations);
}
