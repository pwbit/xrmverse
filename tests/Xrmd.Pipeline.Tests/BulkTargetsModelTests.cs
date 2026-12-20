using System.Collections;
using System.Globalization;
using System.Reflection;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Bulk;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// S.2e3c3a Task 2: the model half of <see cref="BulkTargets"/> reads, checks and names the targets of a model bulk request exactly as
/// the SDK half does for the twin request (same faults, texts and ids).
/// </summary>
public class BulkTargetsModelTests
{
    private static readonly string[] Messages =
        [BulkTargets.CreateMultiple, BulkTargets.UpdateMultiple, BulkTargets.UpsertMultiple, BulkTargets.DeleteMultiple];

    private static readonly TableDefinition Account = new() { LogicalName = "account", PrimaryIdAttribute = "accountid" };

    private static Request Bulk(string message, object? targets, bool withTargets = true)
    {
        var request = new Request { Name = message };
        if (withTargets) request.Parameters[BulkTargets.TargetsParameter] = targets;
        return request;
    }

    private static object Targets(string message, params object?[] items) => message == BulkTargets.DeleteMultiple
        ? AsReferences(items)
        : new RecordCollection { EntityName = "account", Records = [.. items.Cast<Record>()] };

    private static RecordReferenceCollection AsReferences(object?[] items)
    {
        var references = new RecordReferenceCollection();
        references.AddRange(items.Cast<RecordReference>());
        return references;
    }

    private static Exception Caught(Action action)
    {
        var caught = Xunit.Record.Exception(action);
        caught.Should().NotBeNull();
        return caught!;
    }

    private static void ShouldMatch(Exception model, Exception sdk)
    {
        model.GetType().Should().Be(sdk.GetType());
        model.Message.Should().Be(sdk.Message);
        if (sdk is XrmdFaultException fault)
        {
            var modelFault = (XrmdFaultException)model;
            modelFault.ErrorCode.Should().Be(fault.ErrorCode);
            modelFault.HttpStatus.Should().Be(fault.HttpStatus);
        }
    }

    [Fact]
    public void Read_faults_match_the_sdk_read()
    {
        foreach (var message in Messages)
        {
            object wrongType = message == BulkTargets.DeleteMultiple
                ? new RecordCollection { EntityName = "account", Records = [new Record("account", Guid.NewGuid())] }
                : AsReferences([new RecordReference { LogicalName = "account", Id = Guid.NewGuid() }]);
            var cases = new[]
            {
                Bulk(message, null, withTargets: false),
                Bulk(message, null),
                Bulk(message, wrongType),
                Bulk(message, message == BulkTargets.DeleteMultiple ? new RecordReferenceCollection() : new RecordCollection()),
            };
            foreach (var request in cases)
            {
                var sdk = new SdkMirror().Out(request)!;
                var model = Caught(() => BulkTargets.Read(request));
                model.Should().BeOfType<XrmdFaultException>();
                ShouldMatch(model, Caught(() => BulkTargetsSdk.Read(sdk)));
            }
        }

        var notBulk = new Request { Name = "Create", Parameters = { ["Target"] = new Record("account") } };
        var notBulkSdk = new SdkMirror().Out(notBulk)!;
        var refused = Caught(() => BulkTargets.Read(notBulk));
        refused.Should().BeOfType<ArgumentException>().Which.Message.Should().Be("'Create' is not a bulk message. (Parameter 'request')");
        ShouldMatch(refused, Caught(() => BulkTargetsSdk.Read(notBulkSdk)));
    }

    [Fact]
    public void Read_builds_model_single_requests()
    {
        var singles = new Dictionary<string, string>
        {
            [BulkTargets.CreateMultiple] = "Create",
            [BulkTargets.UpdateMultiple] = "Update",
            [BulkTargets.UpsertMultiple] = "Upsert",
            [BulkTargets.DeleteMultiple] = "Delete",
        };
        foreach (var (message, single) in singles)
        {
            object?[] items = message == BulkTargets.DeleteMultiple
                ? [new RecordReference { LogicalName = "account", Id = Guid.NewGuid() }, new RecordReference { LogicalName = "account", Id = Guid.NewGuid() }]
                : [new Record("account", Guid.NewGuid()), new Record("account", Guid.NewGuid())];
            var targets = BulkTargets.Read(Bulk(message, Targets(message, items)));

            targets.Message.Should().Be(message);
            targets.Count.Should().Be(2);
            targets.Names.Should().Equal("account", "account");
            targets.CollectionName.Should().Be(message == BulkTargets.DeleteMultiple ? null : "account");
            for (var i = 0; i < targets.Count; i++)
            {
                targets.Items[i].Should().BeSameAs(items[i]);
                var request = targets.Single(i);
                request.Should().BeOfType<Request>();
                request.Name.Should().Be(single);
                request.Parameters.Keys.Should().Equal("Target");
                request.Parameters["Target"].Should().BeSameAs(targets.Items[i]);
            }
        }
    }

    [Fact]
    public void DemandOneTable_text_matches()
    {
        var cases = new (object?[] Items, int Index, string Name)[]
        {
            ([new Record("account"), new Record("contact")], 1, "contact"),
            ([new Record("account"), new Record { LogicalName = null! }], 1, "(none)"),
            ([new Record("account"), null], 1, "(none)"),
        };
        foreach (var (items, index, name) in cases)
        {
            var request = Bulk(BulkTargets.UpdateMultiple, new RecordCollection { Records = [.. items.Cast<Record>()] });
            var sdk = new SdkMirror().Out(request)!;
            var model = BulkTargets.Read(request);
            model.Names[index].Should().Be(name == "(none)" ? null : name, "a null target or name is kept as null");

            var fault = Caught(() => BulkTargets.DemandOneTable(model, "account"));
            fault.Message.Should().Be(
                $"Target {index} of request 'UpdateMultiple' is a '{name}' record: every target must be a record of 'account'.");
            ShouldMatch(fault, Caught(() => BulkTargetsSdk.DemandOneTable(BulkTargetsSdk.Read(sdk), "account")));
        }

        // DeleteMultiple: a reference without a name and a null reference print "(none)" too.
        var references = new (RecordReference? Item, string Name)[]
        {
            (new RecordReference { LogicalName = null!, Id = Guid.NewGuid() }, "(none)"),
            (null, "(none)"),
        };
        foreach (var (item, name) in references)
        {
            var request = Bulk(BulkTargets.DeleteMultiple, AsReferences([new RecordReference { LogicalName = "account", Id = Guid.NewGuid() }, item]));
            var sdk = new SdkMirror().Out(request)!;
            var model = BulkTargets.Read(request);
            model.Names[1].Should().BeNull("a null reference or name is kept as null");

            var fault = Caught(() => BulkTargets.DemandOneTable(model, "account"));
            fault.Message.Should().Be(
                $"Target 1 of request 'DeleteMultiple' is a '{name}' record: every target must be a record of 'account'.");
            ShouldMatch(fault, Caught(() => BulkTargetsSdk.DemandOneTable(BulkTargetsSdk.Read(sdk), "account")));
        }
    }

    [Fact]
    public void IdOf_matches_the_sdk_IdOf()
    {
        var sdkTable = SdkMetadataBridge.ToSdk(Account);
        var id = Guid.NewGuid();
        var cases = new (object Target, Guid Expected)[]
        {
            (new Record("account", id), id),
            (new Record("account") { KeyAttributes = { ["accountid"] = id } }, id),
            (new Record("account") { KeyAttributes = { ["accountid"] = id.ToString() } }, id),
            (new Record("account") { Attributes = { ["accountid"] = id, ["name"] = "a" } }, id),
            (new Record("account") { Attributes = { ["name"] = "a" } }, Guid.Empty),
            (new RecordReference { LogicalName = "account", Id = id }, id),
            (new RecordReference { LogicalName = "account", KeyAttributes = { ["accountid"] = id } }, id),
            (new RecordReference { LogicalName = "account", KeyAttributes = { ["accountid"] = id.ToString() } }, id),
            (new Record("account") { KeyAttributes = { ["accountid"] = "not a guid" } }, Guid.Empty),
            (new RecordReference { LogicalName = "account", KeyAttributes = { ["accountid"] = "not a guid" } }, Guid.Empty),
        };
        foreach (var (target, expected) in cases)
        {
            var twin = new SdkMirror().Out(target);
            twin.Should().BeAssignableTo(target is Record ? typeof(Entity) : typeof(EntityReference));
            BulkTargets.IdOf(Account, target).Should().Be(expected);
            BulkTargets.IdOf(Account, target).Should().Be(BulkTargetsSdk.IdOf(sdkTable, twin));
        }
        BulkTargets.IdOf(Account, null).Should().Be(Guid.Empty);
    }

    [Fact]
    public void TargetIds_reads_created_ids_first()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var request = Bulk(BulkTargets.CreateMultiple, Targets(BulkTargets.CreateMultiple,
            new Record("account", first), new Record("account") { KeyAttributes = { ["accountid"] = second } }, new Record("account")));
        Guid[] created = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

        BulkTargets.TargetIds(request, Account, created).Should().BeSameAs(created);
        BulkTargets.TargetIds(request, Account, null).Should().Equal(first, second, Guid.Empty);
        BulkTargets.TargetIds(Bulk(BulkTargets.CreateMultiple, null, withTargets: false), Account, null).Should().BeEmpty();
    }

    // S.2f6b2b Task 2: the model twins of Prepare and Response against the SDK half.

    private static readonly TableDefinition Sensor = new()
    {
        LogicalName = "new_sensor", PrimaryIdAttribute = "new_sensorid", TableType = "Elastic",
    };

    /// <summary>A metadata store that answers <c>GetTable</c> only (the one read <c>Prepare</c> makes on either half).</summary>
    private class StoreProxy : DispatchProxy
    {
        public Dictionary<string, TableDefinition> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IMetadataStore.GetTable) && args is [string name]
                ? Tables.GetValueOrDefault(name)
                : throw new NotSupportedException(targetMethod.Name);
    }

    private static readonly IMetadataStore Store = MakeStore(Account, Sensor);

    private static IMetadataStore MakeStore(params TableDefinition[] tables)
    {
        var store = DispatchProxy.Create<IMetadataStore, StoreProxy>();
        foreach (var t in tables) ((StoreProxy)(object)store).Tables[t.LogicalName!] = t;
        return store;
    }

    /// <summary>
    /// The value text of <paramref name="value"/>, in the manner of the integration tests' <c>CoreDump</c>: <c>Type:value</c> for a
    /// scalar, every public readable property of an object (ordinal order), the entries of a dictionary and the items of a list in
    /// their own order.
    /// </summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        string s => "String:\"" + s + "\"",
        Guid or bool or Enum => value.GetType().Name + ":" + value,
        IFormattable f when value.GetType().IsPrimitive || value is decimal or DateTime => value.GetType().Name + ":" + f.ToString(null, CultureInfo.InvariantCulture),
        IDictionary d => value.GetType().Name + "{" + string.Join(", ", Entries(d).Select(e => Text(e.Key) + "=" + Text(e.Value))) + "}",
        IEnumerable e => value.GetType().Name + "[" + string.Join(", ", e.Cast<object?>().Select(Text)) + "]",
        _ => value.GetType().Name + "{" + string.Join(", ", value.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Name + "=" + Text(p.GetValue(value)))) + "}",
    };

    private static IEnumerable<DictionaryEntry> Entries(IDictionary dictionary)
    {
        var e = dictionary.GetEnumerator();
        while (e.MoveNext()) yield return e.Entry;
    }

    private static EntityCollection Entities(string? entityName, params Entity?[] entities)
    {
        var collection = new EntityCollection { EntityName = entityName };
        foreach (var e in entities) collection.Entities.Add(e!);
        return collection;
    }

    private static Entity Row(string table, Guid id = default, string? name = null)
    {
        var e = new Entity(table) { Id = id };
        if (name is not null) e["name"] = name;
        e["new_choice"] = new OptionSetValue(3);
        e["new_parent"] = new EntityReference("account", Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b201"));
        return e;
    }

    private sealed record PrepareCase(string Label, OrganizationRequest Sdk, Request? Model = null, int[]? Kept = null);

    private static IEnumerable<PrepareCase> PrepareCases()
    {
        Guid A = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b211"), B = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b212");
        var requestId = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b221");
        foreach (var table in new[] { Account, Sensor })
        {
            var t = table.LogicalName!;
            yield return new($"CreateMultiple {t}",
                new OrganizationRequest(BulkTargets.CreateMultiple) { RequestId = requestId, [BulkTargets.TargetsParameter] = Entities(t, Row(t, name: "a"), Row(t, A, "b")) },
                Kept: [0, 1]);
            yield return new($"UpdateMultiple {t}",
                new OrganizationRequest(BulkTargets.UpdateMultiple) { [BulkTargets.TargetsParameter] = Entities(t, Row(t, A, "a"), Row(t, B, "b")) },
                Kept: [0, 1]);
            yield return new($"UpsertMultiple {t}",
                new OrganizationRequest(BulkTargets.UpsertMultiple) { RequestId = requestId, [BulkTargets.TargetsParameter] = Entities(t, Row(t, A, "a"), Row(t, name: "b")) },
                Kept: [0, 1]);
            yield return new($"DeleteMultiple {t}",
                new OrganizationRequest(BulkTargets.DeleteMultiple)
                {
                    RequestId = requestId,
                    [BulkTargets.TargetsParameter] = new EntityReferenceCollection { new EntityReference(t, A), new EntityReference(t, B) },
                });
        }

        // UpdateMultiple: a repeated id (by Id, then by the primary key in the key attributes) is dropped; an empty id twice is kept.
        var byKey = new Entity("account") { KeyAttributes = { ["accountid"] = A } };
        yield return new("UpdateMultiple repeated id",
            new OrganizationRequest(BulkTargets.UpdateMultiple)
            {
                [BulkTargets.TargetsParameter] = Entities("account", Row("account", A, "a"), Row("account", B, "b"), Row("account", A, "c"), byKey),
            },
            Kept: [0, 1]);
        yield return new("UpdateMultiple empty id twice",
            new OrganizationRequest(BulkTargets.UpdateMultiple) { [BulkTargets.TargetsParameter] = Entities("account", Row("account", name: "a"), Row("account", name: "b")) },
            Kept: [0, 1]);
        yield return new("UpsertMultiple repeated id",
            new OrganizationRequest(BulkTargets.UpsertMultiple) { [BulkTargets.TargetsParameter] = Entities("account", Row("account", A, "a"), Row("account", A, "b")) });
        yield return new("collection without EntityName",
            new OrganizationRequest(BulkTargets.CreateMultiple) { [BulkTargets.TargetsParameter] = Entities(null, Row("account", name: "a"), Row("account", name: "b")) },
            Kept: [0, 1]);
        yield return new("collection with an empty EntityName",
            new OrganizationRequest(BulkTargets.UpsertMultiple) { [BulkTargets.TargetsParameter] = Entities("", Row("new_sensor", A, "a")) },
            Kept: [0]);

        foreach (var message in Messages)
        {
            var delete = message == BulkTargets.DeleteMultiple;
            yield return new($"{message} missing Targets", new OrganizationRequest(message));
            yield return new($"{message} null Targets", new OrganizationRequest(message) { [BulkTargets.TargetsParameter] = null });
            yield return new($"{message} wrongly typed Targets", new OrganizationRequest(message)
            {
                [BulkTargets.TargetsParameter] = delete
                    ? Entities("account", Row("account", A))
                    : new EntityReferenceCollection { new EntityReference("account", A) },
            });
            yield return new($"{message} empty Targets", new OrganizationRequest(message)
            {
                [BulkTargets.TargetsParameter] = delete ? new EntityReferenceCollection() : new EntityCollection { EntityName = "account" },
            });
            yield return new($"{message} target of another table", new OrganizationRequest(message)
            {
                [BulkTargets.TargetsParameter] = delete
                    ? new EntityReferenceCollection { new EntityReference("account", A), new EntityReference("new_sensor", B) }
                    : Entities("account", Row("account", A), Row("new_sensor", B)),
            });
            yield return new($"{message} unknown table", new OrganizationRequest(message)
            {
                [BulkTargets.TargetsParameter] = delete
                    ? new EntityReferenceCollection { new EntityReference("new_nosuch", A) }
                    : Entities("new_nosuch", Row("new_nosuch", A)),
            });

            // A null target: the SDK twin cannot cross to the model (the converters refuse a null entity), so both halves are built.
            var sdkNull = new OrganizationRequest(message)
            {
                [BulkTargets.TargetsParameter] = delete
                    ? new EntityReferenceCollection { new EntityReference("account", A), null! }
                    : Entities("account", Row("account", A), null),
            };
            var modelNull = new Request
            {
                Name = message,
                Parameters =
                {
                    [BulkTargets.TargetsParameter] = delete
                        ? AsReferences([new RecordReference { LogicalName = "account", Id = A }, null])
                        : new RecordCollection { EntityName = "account", Records = [new Record("account", A), null!] },
                },
            };
            yield return new($"{message} null target", sdkNull, modelNull);
        }
    }

    [Fact]
    public void Prepare_matches_the_sdk_prepare()
    {
        var kinds = new HashSet<string>();
        foreach (var c in PrepareCases())
        {
            var model = c.Model ?? c.Sdk.ToModel();
            var sdkCaught = Xunit.Record.Exception(() => BulkTargetsSdk.Prepare(c.Sdk, Store, out _));
            if (sdkCaught is not null)
            {
                c.Kept.Should().BeNull(c.Label + ": the case expects targets");
                ShouldMatch(Caught(() => BulkTargets.Prepare(model, Store, out _)), sdkCaught);
                kinds.Add("fault");
                continue;
            }
            if (c.Sdk.RequestName != BulkTargets.DeleteMultiple) c.Kept.Should().NotBeNull(c.Label + ": the SDK half did not fault");

            var sdk = BulkTargetsSdk.Prepare(c.Sdk, Store, out var sdkTable);
            var prepared = BulkTargets.Prepare(model, Store, out var table);

            table.Should().BeSameAs(Store.GetTable(sdkTable.LogicalName), c.Label);
            Store.GetEntity(table.LogicalName!).Should().BeSameAs(sdkTable, c.Label);
            prepared.Name.Should().Be(sdk.RequestName, c.Label);
            prepared.RequestId.Should().Be(sdk.RequestId, c.Label);
            prepared.Parameters.Keys.Should().Equal([.. sdk.Parameters.Keys], c.Label);

            if (c.Sdk.RequestName == BulkTargets.DeleteMultiple)
            {
                sdk.Should().BeSameAs(c.Sdk, c.Label);
                prepared.Should().BeSameAs(model, c.Label);
                kinds.Add("delete");
                continue;
            }

            var sdkKept = (EntityCollection)sdk[BulkTargets.TargetsParameter];
            var kept = (RecordCollection)prepared.Parameters[BulkTargets.TargetsParameter]!;
            var twin = sdkKept.ToModel();

            // Every member of the collection, the records apart (compared below by instance and value text).
            var members = typeof(RecordCollection).GetProperties().Where(p => p.Name != nameof(RecordCollection.Records)).ToList();
            members.Select(p => p.Name).Should().BeEquivalentTo(
                "EntityName", "MoreRecords", "PagingCookie", "TotalRecordCount", "TotalRecordCountLimitExceeded",
                "MinActiveRowVersion", "RecordCountLessThanMarv");
            foreach (var p in members) Text(p.GetValue(kept)).Should().Be(Text(p.GetValue(twin)), $"{c.Label}: {p.Name}");
            kept.TotalRecordCount.Should().Be(sdkKept.TotalRecordCount, c.Label).And.Be(0, "a step sees the SDK collection's default");
            kept.EntityName.Should().Be(table.LogicalName, c.Label);

            var sdkInput = ((EntityCollection)c.Sdk[BulkTargets.TargetsParameter]).Entities;
            var input = ((RecordCollection)model.Parameters[BulkTargets.TargetsParameter]!).Records;
            kept.Records.Count.Should().Be(c.Kept!.Length, c.Label);
            sdkKept.Entities.Count.Should().Be(c.Kept.Length, c.Label);
            for (var i = 0; i < c.Kept.Length; i++)
            {
                kept.Records[i].Should().BeSameAs(input[c.Kept[i]], $"{c.Label}: record {i}");
                sdkKept.Entities[i].Should().BeSameAs(sdkInput[c.Kept[i]], $"{c.Label}: entity {i}");
                Text(kept.Records[i]).Should().Be(Text(twin.Records[i]), $"{c.Label}: record {i}");
            }
            kinds.Add("kept");
        }
        kinds.Should().BeEquivalentTo("fault", "delete", "kept");
    }

    [Fact]
    public void Response_matches_the_sdk_response()
    {
        Guid A = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b231"), B = Guid.Parse("d0d0d0d0-0000-4000-8000-0000f6b2b232");

        // CreateMultiple: Ids in order.
        var creates = new OrganizationResponse?[]
        {
            new CreateResponse { ResponseName = "Create", Results = { ["id"] = A } },
            new CreateResponse { ResponseName = "Create", Results = { ["id"] = B } },
        };
        var sdkCreate = BulkTargetsSdk.Response(BulkTargets.CreateMultiple, creates);
        var modelCreate = BulkTargets.Response(BulkTargets.CreateMultiple, ModelOf(creates));
        modelCreate.Name.Should().Be(sdkCreate.ResponseName).And.Be(BulkTargets.CreateMultiple);
        modelCreate.Results.Keys.Should().Equal([.. sdkCreate.Results.Keys]);
        modelCreate.Results["Ids"].Should().BeOfType<Guid[]>().Which.Should().Equal((Guid[])sdkCreate.Results["Ids"]).And.Equal(A, B);

        // A null entry in a CreateMultiple throws on both halves.
        var withNull = new OrganizationResponse?[] { creates[0], null };
        ShouldMatch(Caught(() => BulkTargets.Response(BulkTargets.CreateMultiple, ModelOf(withNull))),
            Caught(() => BulkTargetsSdk.Response(BulkTargets.CreateMultiple, withNull)));

        // UpsertMultiple: one Upsert per single (a typed Upsert as it is, another name copied into an Upsert, null an empty Upsert).
        var upserts = new OrganizationResponse?[]
        {
            new UpsertResponse { ResponseName = "Upsert", Results = { ["RecordCreated"] = true, ["Target"] = new EntityReference("account", A) } },
            new OrganizationResponse { ResponseName = "Create", Results = { ["id"] = B } },
            null,
        };
        var modelSingles = ModelOf(upserts);
        var sdkUpsert = BulkTargetsSdk.Response(BulkTargets.UpsertMultiple, upserts);
        var modelUpsert = BulkTargets.Response(BulkTargets.UpsertMultiple, modelSingles);
        modelUpsert.Name.Should().Be(sdkUpsert.ResponseName).And.Be(BulkTargets.UpsertMultiple);
        modelUpsert.Results.Keys.Should().Equal([.. sdkUpsert.Results.Keys]);
        var sdkResults = (UpsertResponse[])sdkUpsert.Results["Results"];
        var results = modelUpsert.Results["Results"].Should().BeOfType<Response[]>().Subject;
        results.Should().HaveCount(sdkResults.Length).And.HaveCount(3);
        sdkResults[0].Should().BeSameAs(upserts[0]);
        results[0].Should().BeSameAs(modelSingles[0]);
        for (var i = 0; i < results.Length; i++)
        {
            var twin = sdkResults[i].ToModel();
            results[i].Name.Should().Be(twin.Name, $"result {i}").And.Be("Upsert");
            Text(results[i].Results).Should().Be(Text(twin.Results), $"result {i}");
        }
        results[2].Results.Should().BeEmpty();

        // UpdateMultiple and DeleteMultiple: empty, named; and a name in another casing answers the canonical one.
        foreach (var message in new[] { BulkTargets.UpdateMultiple, BulkTargets.DeleteMultiple, "updatemultiple" })
        {
            var singles = new OrganizationResponse?[] { new OrganizationResponse { ResponseName = "Update" }, null };
            var sdk = BulkTargetsSdk.Response(message, singles);
            var model = BulkTargets.Response(message, ModelOf(singles));
            model.Name.Should().Be(sdk.ResponseName, message);
            model.Results.Should().BeEmpty(message);
            sdk.Results.Should().BeEmpty(message);
        }
    }

    private static Response?[] ModelOf(OrganizationResponse?[] singles) => [.. singles.Select(s => s?.ToModel())];
}
