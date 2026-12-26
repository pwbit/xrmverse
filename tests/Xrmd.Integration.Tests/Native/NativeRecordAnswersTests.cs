using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using Record = Xrmd.Plugins.Record;

namespace Xrmd.Integration.Tests.Native;

/// <summary>
/// What the server answers a native plug-in's record calls, and the test kit's <see cref="InMemoryRecordService"/> answers the same
/// (S.4c, Decision 4): a Retrieve and a typed query leave out the columns that hold no value and return the primary key (a
/// distinct query only when it names it), and a query filters on that key; Associate and Disassociate
/// of a record that does not exist answer "Does Not Exist"; a link between two records of one table has a direction, and
/// Disassociate removes it in both directions. The native plug-in <c>AnswersRecordCalls</c> runs the calls on the server, in an
/// organization on the Microsoft SDK, and the same plug-in runs them with the kit, over the same rows; both write the same lines.
/// </summary>
[Collection("xrmd")]
public sealed class NativeRecordAnswersTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string Plugin = "Xrmd.TestPlugins.Native.AnswersRecordCalls";

    /// <summary>A table with an N:N relationship to itself, made once for the run.</summary>
    private static readonly SemaphoreSlim SelfGate = new(1, 1);
    private static (string Table, string Relationship)? _self;

    private OrganizationService _admin = null!;
    private int _traceSetting;
    private Guid? _assembly;

    /// <summary>The rows the facts made, deleted after each fact (the self-referential table itself is made once for the run).</summary>
    private readonly List<(string Table, Guid Id)> _created = [];

    public async Task InitializeAsync()
    {
        await PluginTestHelper.ClearAsync(fx);
        _admin = ServiceFor(fx, fx.AdminObjectId);
        _traceSetting = Convert.ToInt32(await ScalarAsync("SELECT plugintracelogsetting FROM data.organization") ?? 0);
        await ExecAsync("UPDATE data.organization SET plugintracelogsetting = 2");
    }

    public async Task DisposeAsync()
    {
        try
        {
            for (var i = _created.Count - 1; i >= 0; i--) await _admin.DeleteAsync(_created[i].Table, _created[i].Id);
        }
        finally
        {
            await ExecAsync($"UPDATE data.organization SET plugintracelogsetting = {_traceSetting}");
            await PluginTestHelper.ClearAsync(fx);
        }
    }

    [Fact]
    public async Task Retrieve_leaves_out_columns_without_a_value_and_returns_the_primary_key()
    {
        var contact = await CreateAsync(new Entity("contact") { ["lastname"] = "Rowe", ["jobtitle"] = null });
        var script = $"retrieve|contact|{contact}|lastname,jobtitle,telephone1";
        var kit = new InMemoryRecordService();
        kit.Seed(new Record("contact", contact) { ["lastname"] = "Rowe", ["jobtitle"] = null });

        var server = await ServerAnswersAsync(script, fails: false);

        server.Should().Equal($"{script} => contactid={contact},lastname=Rowe");
        (await KitAnswersAsync(kit, script)).Should().Equal(server);
    }

    [Fact]
    public async Task Query_filters_on_the_primary_key_leaves_out_columns_without_a_value_and_returns_the_key()
    {
        var contact = await CreateAsync(new Entity("contact") { ["lastname"] = "Rowe", ["jobtitle"] = null });
        var other = await CreateAsync(new Entity("contact") { ["lastname"] = "Rowe" });
        var script = $"query|contact|{contact}|lastname,jobtitle,telephone1";
        var kit = new InMemoryRecordService();
        kit.Seed(new Record("contact", contact) { ["lastname"] = "Rowe", ["jobtitle"] = null }, new Record("contact", other) { ["lastname"] = "Rowe" });

        var server = await ServerAnswersAsync(script, fails: false);

        server.Should().Equal($"{script} => contactid={contact},lastname=Rowe");
        (await KitAnswersAsync(kit, script)).Should().Equal(server);
    }

    [Fact]
    public async Task Distinct_query_returns_the_primary_key_only_when_named()
    {
        var contact = await CreateAsync(new Entity("contact") { ["lastname"] = "Rowe" });
        var script = $"distinct|contact|{contact}|lastname;distinct|contact|{contact}|contactid,lastname";
        var kit = new InMemoryRecordService();
        kit.Seed(new Record("contact", contact) { ["lastname"] = "Rowe" });

        var server = await ServerAnswersAsync(script, fails: false);

        server.Should().Equal(
            $"distinct|contact|{contact}|lastname => lastname=Rowe",
            $"distinct|contact|{contact}|contactid,lastname => contactid={contact},lastname=Rowe");
        (await KitAnswersAsync(kit, script)).Should().Equal(server);
    }

    [Fact]
    public async Task Associate_and_disassociate_of_a_missing_record_answer_does_not_exist()
    {
        var (table, relationship) = await SelfAsync();
        var a = await CreateAsync(new Entity(table) { ["new_name"] = "a" });
        var missing = Guid.NewGuid();
        var kit = new InMemoryRecordService();
        kit.Seed(new Record(table, a) { ["new_name"] = "a" });
        var doesNotExist = $" => 0x80040217 {table} With Id = {missing} Does Not Exist";

        foreach (var script in new[]
                 {
                     $"associate|{relationship}|{table}|{a}|{table}|{missing}",
                     $"associate|{relationship}|{table}|{missing}|{table}|{a}",
                     $"disassociate|{relationship}|{table}|{a}|{table}|{missing}",
                     $"disassociate|{relationship}|{table}|{missing}|{table}|{a}",
                 })
        {
            var server = await ServerAnswersAsync(script, fails: true);

            server.Should().Equal(script + doesNotExist);
            (await KitAnswersAsync(kit, script)).Should().Equal(server);
        }
    }

    [Fact]
    public async Task Links_of_a_table_with_itself_have_a_direction_and_disassociate_removes_both()
    {
        var (table, relationship) = await SelfAsync();
        var a = await CreateAsync(new Entity(table) { ["new_name"] = "a" });
        var b = await CreateAsync(new Entity(table) { ["new_name"] = "b" });
        var kit = new InMemoryRecordService();
        kit.Seed(new Record(table, a) { ["new_name"] = "a" }, new Record(table, b) { ["new_name"] = "b" });
        string Call(string verb, Guid from, Guid to) => $"{verb}|{relationship}|{table}|{from}|{table}|{to}";
        // Both directions, then one Disassociate, then both directions again: neither is a duplicate, so the Disassociate removed both.
        string[] links = [Call("associate", a, b), Call("associate", b, a), Call("disassociate", a, b), Call("associate", a, b), Call("associate", b, a)];
        var duplicate = Call("associate", a, b);

        var server = await ServerAnswersAsync(string.Join(';', links), fails: false);
        var again = await ServerAnswersAsync(duplicate, fails: true);

        server.Should().Equal(links.Select(l => l + " => ok"));
        Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM data.{relationship}")).Should().Be(2, "a link in each direction");
        again.Should().Equal(duplicate + " => 0x80040237 Cannot insert duplicate key.");
        (await KitAnswersAsync(kit, string.Join(';', links))).Should().Equal(server);
        kit.Associations.Should().HaveCount(2);
        (await KitAnswersAsync(kit, duplicate)).Should().Equal(again);
    }

    /// <summary>
    /// Registers a stage-40 step of <c>AnswersRecordCalls</c> on Create of account with <paramref name="script"/>, creates an account
    /// through the Web API, which <paramref name="fails"/> (500: a refused call leaves a transaction that can only roll back) or
    /// answers 204, and returns the lines of the step's trace. The step and its type are deleted after.
    /// </summary>
    private async Task<string[]> ServerAnswersAsync(string script, bool fails)
    {
        var assembly = _assembly ??= await _admin.CreateAsync(new Entity("pluginassembly")
        {
            ["name"] = "Xrmd.TestPlugins.Native", ["content"] = Convert.ToBase64String(PluginTestHelper.NativePluginBytes),
            ["sourcetype"] = new OptionSetValue(0), ["isolationmode"] = new OptionSetValue(2),
        });
        var type = await PluginTestHelper.RegisterTypeAsync(_admin, assembly, Plugin);
        var step = await PluginTestHelper.RegisterStepAsync(_admin, type, "Create", "account", 40, config: script);
        try
        {
            // Through the Web API: the organization's own pipeline runs the step.
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/data/v9.2/accounts")
            {
                Content = new StringContent(new JsonObject { ["name"] = "Record answers " + Guid.NewGuid().ToString("N") }.ToJsonString(),
                    Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                DevTokenFactory.Create(fx.AdminObjectId, fx.Client.BaseAddress!.ToString()));
            using var response = await fx.Client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (fails) response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
            else response.StatusCode.Should().Be(HttpStatusCode.NoContent, body);
            if (!fails) _created.Add(("account", Guid.Parse(response.Headers.GetValues("OData-EntityId").Single().Split('(', ')')[1])));

            var trace = await ScalarAsync("SELECT messageblock FROM data.plugintracelog WHERE pluginstepid = @step", ("@step", step));
            trace.Should().BeOfType<string>("the step wrote its trace");
            return ((string)trace!).Split('\n');
        }
        finally
        {
            await _admin.DeleteAsync("sdkmessageprocessingstep", step);
            await _admin.DeleteAsync("plugintype", type);
        }
    }

    /// <summary>Creates <paramref name="entity"/> as the administrator and deletes it after the fact.</summary>
    private async Task<Guid> CreateAsync(Entity entity)
    {
        var id = await _admin.CreateAsync(entity);
        _created.Add((entity.LogicalName, id));
        return id;
    }

    /// <summary>The lines <c>AnswersRecordCalls</c> writes when the test kit runs it with <paramref name="script"/> over <paramref name="records"/>.</summary>
    private static async Task<string[]> KitAnswersAsync(InMemoryRecordService records, string script)
    {
        var builder = new PluginContextBuilder("Create", PipelineStage.PostOperation).Table("account").Configuration(script).RecordsAsCaller(records);
        var context = builder.Build();
        await PluginRunner.RunAsync((IXrmPlugin)Activator.CreateInstance(PluginType.Value)!, context);
        return builder.Log.Lines.ToArray();
    }

    /// <summary>The plug-in type, from the native test assembly next to the tests.</summary>
    private static readonly Lazy<Type> PluginType = new(() =>
        Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "Xrmd.TestPlugins.Native.dll")).GetType(Plugin, throwOnError: true)!);

    /// <summary>The user-owned table <c>new_kitself…</c> (primary name <c>new_name</c>) and its N:N relationship to itself.</summary>
    private async Task<(string Table, string Relationship)> SelfAsync()
    {
        await SelfGate.WaitAsync();
        try
        {
            if (_self is { } made) return made;
            var store = fx.App.Services.GetRequiredService<IMetadataStore>();
            var name = "new_kitself" + Guid.NewGuid().ToString("N")[..8];
            var entity = new EntityMetadata { LogicalName = name, SchemaName = name, OwnershipType = OwnershipTypes.UserOwned };
            entity.SetAttributes([]);
            await store.CreateEntityAsync(entity, new StringAttributeMetadata { LogicalName = "new_name", SchemaName = "new_Name", MaxLength = 100 });
            var relationship = name + "_self";
            await TestEntities.InSessionAsync(fx.ConnectionString, s => store.CreateManyToManyAsync(s, new ManyToManyRelationshipMetadata
            {
                SchemaName = relationship, Entity1LogicalName = name, Entity2LogicalName = name,
            }, default));
            _self = (name, relationship);
            return (name, relationship);
        }
        finally
        {
            SelfGate.Release();
        }
    }

    private async Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(conn, sql, parameters);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = await TestProvider.OpenAsync(fx.ConnectionString);
        await using var cmd = TestSql.Command(conn, sql);
        await cmd.ExecuteNonQueryAsync();
    }
}
