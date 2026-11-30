using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e4a, Task 5 (Decisions 7 and 8): the metadata store's table handlers take the model, the same <see cref="TableDefinition"/> the
/// store holds, and the handler files and <see cref="XrmdFaultException"/> name no SDK type.
/// </summary>
[Collection("xrmd")]
public sealed class MetadataHandlerModelTests(XrmdFixture fx)
{
    private static string NewName() => "pb_hm" + Guid.NewGuid().ToString("N")[..12];

    private sealed class Recorder : IEntityCreatedHandler, IEntityDeletedHandler, IAttributeDeletedHandler
    {
        public List<(string Event, TableDefinition Table, ColumnDefinition? Column)> Seen { get; } = [];

        public Task OnEntityCreatedAsync(TableDefinition entity, DataSession session, CancellationToken ct)
        {
            Seen.Add(("created", entity, null));
            return Task.CompletedTask;
        }

        public Task OnEntityDeletingAsync(TableDefinition entity, DataSession session, CancellationToken ct)
        {
            Seen.Add(("deleting", entity, null));
            return Task.CompletedTask;
        }

        public Task OnAttributeDeletingAsync(TableDefinition entity, ColumnDefinition attribute, DataSession session, CancellationToken ct)
        {
            Seen.Add(("attribute", entity, attribute));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Handlers_get_the_store_models()
    {
        var recorder = new Recorder();
        var factory = fx.App.Services.GetRequiredService<IDbConnectionFactory>();
        var store = new MetadataStore(factory, [recorder], [recorder], [recorder]);
        await store.LoadAsync();
        var name = NewName();

        var table = TestHelpers.Entity(name, "pb_Hm" + name[5..], "Hm");
        var primary = new StringAttributeMetadata { LogicalName = "pb_name", SchemaName = "pb_Name", MaxLength = 100 };
        await store.CreateEntityAsync(table, primary);

        var created = recorder.Seen.Single(s => s.Event == "created");
        created.Table.LogicalName.Should().Be(name);
        var stored = store.GetTable(name)!;
        created.Table.ObjectTypeCode.Should().Be(stored.ObjectTypeCode).And.NotBeNull();

        await store.AddAttributeAsync(name, new FileAttributeMetadata { LogicalName = "pb_doc", SchemaName = "pb_doc" });
        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        {
            var session = new DataSession(conn, await conn.BeginTransactionAsync());
            await store.DeleteAttributeAsync(session, name, "pb_doc", default);
            await session.Transaction!.CommitAsync();
            session.Committed();
        }
        var attribute = recorder.Seen.Single(s => s.Event == "attribute");
        attribute.Table.LogicalName.Should().Be(name);
        attribute.Column.Should().BeOfType<FileColumn>().Which.LogicalName.Should().Be("pb_doc");

        await using (var conn = await TestProvider.OpenAsync(fx.ConnectionString))
        {
            var session = new DataSession(conn, await conn.BeginTransactionAsync());
            await store.DeleteEntityAsync(session, name, default);
            await session.Transaction!.CommitAsync();
            session.Committed();
        }
        var deleting = recorder.Seen.Single(s => s.Event == "deleting");
        deleting.Table.LogicalName.Should().Be(name);
        deleting.Table.ObjectTypeCode.Should().Be(created.Table.ObjectTypeCode);
    }

    [Fact]
    public async Task A_failing_create_rolls_back_the_handler_session()
    {
        var recorder = new Recorder();
        var factory = fx.App.Services.GetRequiredService<IDbConnectionFactory>();
        var store = new MetadataStore(factory, [recorder, new Failing()]);
        await store.LoadAsync();
        var name = NewName();

        await FluentActions.Awaiting(() => store.CreateEntityAsync(
                TestHelpers.Entity(name, "pb_Hm" + name[5..], "Hm"),
                new StringAttributeMetadata { LogicalName = "pb_name", SchemaName = "pb_Name", MaxLength = 100 }))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("handler failed");
        recorder.Seen.Should().ContainSingle(s => s.Event == "created" && s.Table.LogicalName == name);
        store.GetTable(name).Should().BeNull();
    }

    private sealed class Failing : IEntityCreatedHandler
    {
        public Task OnEntityCreatedAsync(TableDefinition entity, DataSession session, CancellationToken ct) =>
            throw new InvalidOperationException("handler failed");
    }

    [Fact]
    public void Handler_files_are_sdk_free()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "xrmverse.sln"))) root = root.Parent;
        root.Should().NotBeNull();
        var files = new[]
        {
            "src/Xrmd.Abstractions/IEntityCreatedHandler.cs", "src/Xrmd.Security/PrivilegeCatalog.cs", "src/Xrmd.Security/SecurityCache.cs",
            "src/Xrmd.Pipeline/Registration/StepRegistry.cs", "src/Xrmd.Abstractions/Errors/XrmdFaultException.cs",
        };
        var sdk = new Regex(@"Microsoft\.(?:Xrm|Crm)\.Sdk|Microsoft\.PowerPlatform\.Dataverse|Xrmd\.Metadata\.Sdk", RegexOptions.CultureInvariant);
        foreach (var file in files)
            sdk.IsMatch(File.ReadAllText(Path.Combine(root!.FullName, file))).Should().BeFalse($"{file} names no SDK namespace");

        typeof(XrmdFaultException).GetMethods().Where(m => m.Name == "AccessDenied").Should().ContainSingle();
    }
}
