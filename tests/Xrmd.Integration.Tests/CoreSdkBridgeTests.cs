using System.Data.Common;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Files;
using Xrmd.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e3b Task 4 (plan Decision 5): each write bridge of <see cref="CoreSdkBridges"/> skips its SDK helper when the helper's own guard
/// says it does nothing (no crossing counted, the row untouched) and otherwise crosses once, the helper's change read back into the
/// same <see cref="Record"/> (or its fault raised). The crossings are counted for this test's flow only
/// (<see cref="CoreSdkBridges.CountCrossings"/>), so tests running in parallel do not disturb them. Task 5 adds the bridges after the write
/// (audit). The tests of a bridge whose helper moved to the model moved with it, onto the model member: S.2e3c2b Task 4 to
/// <see cref="Stage20ModelTests"/>, S.2e4a Task 3 to <see cref="RollupEdgeProbeTests"/>, S.2e4c1 Tasks 2 to 4 to
/// <see cref="MailEdgeProbeTests"/>.
/// </summary>
[Collection("xrmd")]
public sealed class CoreSdkBridgeTests(XrmdFixture fx)
{
    private const string FileTable = "new_crbfile";

    private static readonly Guid Unknown = CoreScenarioKit.UnknownId;

    /// <summary>The crossings <paramref name="call"/> makes in this flow; a fault it raises is returned, not thrown.</summary>
    private static async Task<(long Crossings, Exception? Fault)> CrossingsOf(Func<Task> call)
    {
        using var count = CoreSdkBridges.CountCrossings();
        try
        {
            await call();
            return (count.Value, null);
        }
        catch (XrmdFaultException ex)
        {
            return (count.Value, ex);
        }
    }

    private static Task<(long Crossings, Exception? Fault)> CrossingsOf(Action call) => CrossingsOf(() =>
    {
        call();
        return Task.CompletedTask;
    });

    /// <summary>A session in a transaction that is never committed (also used by <see cref="SecurityModelTests"/>).</summary>
    internal sealed class Session : IAsyncDisposable
    {
        private DbConnection _connection = null!;
        private DbTransaction _transaction = null!;

        public DataSession S { get; private set; } = null!;

        public static async Task<Session> OpenAsync(string connectionString)
        {
            var session = new Session { _connection = await TestProvider.OpenAsync(connectionString) };
            session._transaction = await session._connection.BeginTransactionAsync();
            session.S = new DataSession(session._connection, session._transaction);
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private static void ShouldBeRefused((long Crossings, Exception? Fault) result, int status = 400)
    {
        result.Crossings.Should().Be(1);
        result.Fault.Should().BeOfType<XrmdFaultException>().Which.HttpStatus.Should().Be(status);
    }

    private static void ShouldBeSkipped((long Crossings, Exception? Fault) result)
    {
        result.Fault.Should().BeNull();
        result.Crossings.Should().Be(0);
    }

    private static void ShouldHaveRun((long Crossings, Exception? Fault) result)
    {
        result.Fault.Should().BeNull();
        result.Crossings.Should().Be(1);
    }

    // ---- validation ----

    [Fact]
    public async Task Bridge_skips_NormalizeElasticKeys_when_standard_table_without_keys()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var record = new Record("contact") { ["lastname"] = "crb" };
        ShouldBeSkipped(await CrossingsOf(() => CoreSdkBridges.NormalizeElasticKeys(kit.Store.GetTable("contact")!, record, true, kit.Store)));
        record.Id.Should().Be(Guid.Empty);
    }

    [Fact]
    public async Task Bridge_runs_NormalizeElasticKeys_when_it_applies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsureElasticTableAsync();
        var table = kit.Store.GetTable("new_crgelastic")!;
        var id = Guid.NewGuid();
        var record = new Record("new_crgelastic") { ["new_name"] = "crb" };
        record.KeyAttributes[SystemAttributes.PrimaryIdName(table)] = id;
        record.KeyAttributes[ElasticTables.PartitionId] = "crb-partition";
        ShouldHaveRun(await CrossingsOf(() => CoreSdkBridges.NormalizeElasticKeys(table, record, true, kit.Store)));
        record.Id.Should().Be(id);
        record[ElasticTables.PartitionId].Should().Be("crb-partition");
    }

    [Fact]
    public async Task Bridge_skips_DemandElasticWrite_when_standard_table()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        ShouldBeSkipped(await CrossingsOf(() =>
            CoreSdkBridges.DemandElasticWrite(kit.Store.GetTable("contact")!, new Record("contact") { [ElasticTables.TtlInSeconds] = 0 }, true)));
    }

    [Fact]
    public async Task Bridge_runs_DemandElasticWrite_when_it_applies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await kit.EnsureElasticTableAsync();
        ShouldBeRefused(await CrossingsOf(() => CoreSdkBridges.DemandElasticWrite(kit.Store.GetTable("new_crgelastic")!,
            new Record("new_crgelastic") { [ElasticTables.TtlInSeconds] = 0 }, true)));
    }

    [Fact]
    public async Task Bridge_skips_WriteAudit_when_not_audited()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await using var scope = kit.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<Xrmd.Audit.AuditWriter>();
        await using var session = await Session.OpenAsync(kit.ConnectionString);
        await TestEntities.EnsurePipeAsync(kit.Store);
        ShouldBeSkipped(await CrossingsOf(() => CoreSdkBridges.WriteAuditAsync(audit, session.S, kit.Caller, 1, 1,
            kit.Store.GetTable(TestEntities.Pipe)!, Unknown, null, new Record(TestEntities.Pipe) { ["pb_name"] = "crb" }, default)));
        var audited = (await kit.AuditedRowAsync()).Row;
        ShouldBeSkipped(await CrossingsOf(() => CoreSdkBridges.WriteAuditAsync(audit, session.S, kit.Caller, 1, 1,
            kit.Store.GetTable(audited.LogicalName)!, audited.Id, null, null, default)));
    }

    [Fact]
    public async Task Bridge_runs_WriteAudit_when_it_applies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var audited = (await kit.AuditedRowAsync()).Row;
        await using var scope = kit.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<Xrmd.Audit.AuditWriter>();
        await using var session = await Session.OpenAsync(kit.ConnectionString);
        ShouldHaveRun(await CrossingsOf(() => CoreSdkBridges.WriteAuditAsync(audit, session.S, kit.Caller, 2, 2,
            kit.Store.GetTable(audited.LogicalName)!, audited.Id, new Record(audited.LogicalName) { ["new_name"] = "crb before" },
            new Record(audited.LogicalName) { ["new_name"] = "crb after" }, default)));
        await using var cmd = session.S.Command("SELECT COUNT(*) FROM data.audit WHERE objectid = @id AND changedata LIKE '%crb after%'");
        cmd.AddParameter("@id", System.Data.DbType.Guid, audited.Id);
        Convert.ToInt32(await cmd.ExecuteScalarAsync()).Should().Be(1, "the audit row of the change is written");
    }

    // ---- Elastic, queues ----

    /// <summary>A table (never stored) with a lookup that has a partition column, and one without.</summary>
    private static TableDefinition LookupTable() => new()
    {
        LogicalName = "new_crblookup",
        Attributes =
        [
            new UniqueIdentifierColumn { LogicalName = "new_crblookupid" },
            new LookupColumn { LogicalName = "new_parentid", Targets = ["new_crgelastic"] },
            new TextColumn { LogicalName = "new_parentidpid", MaxLength = 100 },
            new LookupColumn { LogicalName = "new_accountid", Targets = ["account"] },
        ],
    };

    [Fact]
    public async Task Bridge_skips_ApplyLookupPartitions_when_no_partitioned_lookup()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var table = LookupTable();
        var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
        var row = new Record(table.LogicalName!) { ["new_accountid"] = null };
        ShouldBeSkipped(await CrossingsOf(() => CoreSdkBridges.ApplyLookupPartitionsAsync(null!, kit.Store, columns, table, row, default)));
        row.Attributes.Keys.Should().Equal("new_accountid");
    }

    [Fact]
    public async Task Bridge_runs_ApplyLookupPartitions_when_it_applies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var table = LookupTable();
        var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
        var row = new Record(table.LogicalName!) { ["new_parentid"] = null };
        ShouldHaveRun(await CrossingsOf(() => CoreSdkBridges.ApplyLookupPartitionsAsync(null!, kit.Store, columns, table, row, default)));
        row.Attributes.Keys.Should().Equal("new_parentid", "new_parentidpid"); // a cleared lookup clears its partition
        row["new_parentidpid"].Should().BeNull();
    }

    // ---- Files, duplicates, rollups ----

    [Fact]
    public async Task Bridge_skips_ApplyImages_when_no_image_column()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await new RowKit(kit).EnsureTablesAsync();
        var table = kit.Store.GetTable(RowKit.ImageTable)!;
        var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
        var row = new Record(RowKit.ImageTable) { ["new_name"] = "crb" };
        ShouldBeSkipped(await CrossingsOf(() => CoreSdkBridges.ApplyImagesAsync(kit.Services.GetRequiredService<FileColumnService>(), null!, table,
            columns, Unknown, row, true, default)));
        row.Attributes.Keys.Should().Equal("new_name");
    }

    [Fact]
    public async Task Bridge_runs_ApplyImages_when_it_applies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        await new RowKit(kit).EnsureTablesAsync();
        var table = kit.Store.GetTable(RowKit.ImageTable)!;
        var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
        var row = new Record(RowKit.ImageTable) { ["new_pic"] = null };
        ShouldHaveRun(await CrossingsOf(() => CoreSdkBridges.ApplyImagesAsync(kit.Services.GetRequiredService<FileColumnService>(), null!, table,
            columns, Unknown, row, true, default)));
        row.Contains("new_pic" + FileColumns.ImageIdSuffix).Should().BeTrue(); // a cleared image clears its id
        row["new_pic" + FileColumns.ImageIdSuffix].Should().BeNull();
    }

    private async Task<TableDefinition> FileTableAsync(CoreScenarioKit kit)
    {
        if (kit.Store.GetTable(FileTable) is null)
        {
            await kit.Admin.ExecuteAsync(new CreateEntityRequest
            {
                Entity = TestHelpers.Entity(FileTable, FileTable, "Bridge files"),
                PrimaryAttribute = new StringAttributeMetadata
                {
                    LogicalName = "new_name", SchemaName = "new_name", MaxLength = 100, DisplayName = TestHelpers.Label("Name"),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                },
            });
            await kit.Admin.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = FileTable, Attribute = new FileAttributeMetadata { LogicalName = "new_doc", SchemaName = "new_doc", DisplayName = TestHelpers.Label("Doc") },
            });
        }
        return kit.Store.GetTable(FileTable)!;
    }

    [Fact]
    public async Task Bridge_skips_ApplyFilesOnUpdate_when_no_commit_and_no_cleared_file()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var table = await FileTableAsync(kit);
        var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
        var row = new Record(FileTable) { ["new_name"] = "crb" };
        ShouldBeSkipped(await CrossingsOf(() => CoreSdkBridges.ApplyFilesOnUpdateAsync(kit.Services.GetRequiredService<FileColumnService>(), null!,
            table, columns, Unknown, row, null, default)));
        row.Attributes.Keys.Should().Equal("new_name");
    }

    [Fact]
    public async Task Bridge_runs_ApplyFilesOnUpdate_when_it_applies()
    {
        await using var kit = await CoreScenarioKit.StartAsync(fx, ownDatabase: false);
        var table = await FileTableAsync(kit);
        var columns = table.Attributes!.ToDictionary(a => a.LogicalName!, StringComparer.Ordinal);
        await using var session = await Session.OpenAsync(kit.ConnectionString);
        var fileId = Guid.NewGuid();
        var row = new Record(FileTable) { ["new_name"] = "crb" };
        ShouldHaveRun(await CrossingsOf(() => CoreSdkBridges.ApplyFilesOnUpdateAsync(kit.Services.GetRequiredService<FileColumnService>(), session.S,
            table, columns, Unknown, row, new FileCommitGrant(FileTable, Unknown, "new_doc", fileId, "crb.txt"), default)));
        row["new_doc"].Should().Be(fileId); // the commit's column gets its file id
    }
}
