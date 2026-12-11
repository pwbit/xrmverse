using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Admin;
using Xrmd.Core;
using Xrmd.Core.EnvironmentVariables;
using Xrmd.Core.Errors;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Pipeline.EnvironmentVariables;
using Xrmd.Pipeline;
using Xrmd.Pipeline.Registration;
using Xrmd.TestSupport;

namespace Xrmd.Integration.Tests;

/// <summary>
/// Plan X.18, task 3: a Create, Update or Upsert (single or bulk) of a value of a secret environment variable (type Secret, secret
/// store 1) takes <c>value</c> out of the request after stage 20, encrypts it into <c>meta.environmentvariable_secret</c> and leaves the
/// data column null; no later stage, audit row or log line sees the plaintext.
/// </summary>
public sealed class EnvironmentVariableSecretWriteTests(GitKeyedFixture fx) : EnvironmentVariableSecretWriteTestsBase(fx), IClassFixture<GitKeyedFixture>;

/// <summary>The same tests on a PostgreSQL host of their own.</summary>
[Trait("Category", "Postgres")]
public sealed class EnvironmentVariableSecretWritePostgresTests(GitKeyedPostgresFixture fx)
    : EnvironmentVariableSecretWriteTestsBase(fx), IClassFixture<GitKeyedPostgresFixture>;

public abstract class EnvironmentVariableSecretWriteTestsBase(GitKeyedFixture fx)
{
    private const string Plain = "s3cret-EVW-NEVER-LEAK-0123456789";
    private const string Second = "s3cret-EVW-SECOND-NEVER-LEAK";

    private readonly string _tag = "evw" + Guid.NewGuid().ToString("N")[..8];
    private int _names;

    private IServiceProvider Services => fx.Keyed.Services;
    private IDbConnectionFactory Factory => Services.GetRequiredService<IDbConnectionFactory>();
    private SecretProtector Protector => SecretProtector.FromEnvironment(GitKeyedFixture.Key)!;
    private OrganizationService Admin => TestServices.NewOrganizationService(Services, fx.Inner.AdminObjectId);

    // ---- plumbing ------------------------------------------------------------------------------------------------------------

    private string NewName() => $"{_tag}_{++_names}";

    private async Task<T> InSessionAsync<T>(Func<DataSession, Task<T>> work)
    {
        await using var conn = await Factory.OpenAsync(default);
        return await work(new DataSession(conn, null));
    }

    private Task<int> ExecAsync(string sql) => InSessionAsync(async s =>
    {
        await using var cmd = s.Command(sql);
        return await cmd.ExecuteNonQueryAsync(default);
    });

    private Task<Guid> OrganizationIdAsync() =>
        InSessionAsync(async s => Guid.Parse(await Xrmd.Admin.Git.GitEndpoints.OrganizationIdAsync(s, default)));

    private async Task<string?> SecretAsync(Guid valueId, string name = "x") =>
        await InSessionAsync(async s => await EnvironmentVariableSecrets.ReadAsync(s, Protector, await OrganizationIdAsync(), valueId, name, default));

    private Task<long> SecretCountAsync(Guid valueId) => InSessionAsync(async s =>
    {
        await using var cmd = s.Command("SELECT COUNT(*) FROM meta.environmentvariable_secret WHERE environmentvariablevalueid = @id");
        cmd.AddParameter("@id", DbType.Guid, valueId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
    });

    /// <summary>The raw <c>value</c> column of the value row (plain SQL, so no read path is involved).</summary>
    private Task<object?> ValueColumnAsync(Guid valueId) => InSessionAsync(async s =>
    {
        await using var cmd = s.Command("SELECT value FROM data.environmentvariablevalue WHERE environmentvariablevalueid = @id");
        cmd.AddParameter("@id", DbType.Guid, valueId);
        var value = await cmd.ExecuteScalarAsync(default);
        return value is DBNull ? null : value;
    });

    private Task<Guid> CreateDefinitionAsync(string name, VariableType type = VariableType.Secret, int? store = 1) =>
        CreateDefinitionAsync(Admin, name, type, store);

    private static Task<Guid> CreateDefinitionAsync(OrganizationService service, string name, VariableType type = VariableType.Secret, int? store = 1)
    {
        var definition = new Entity(EnvironmentVariableSchema.Definition)
        {
            [EnvironmentVariableSchema.SchemaName] = name, [EnvironmentVariableSchema.DisplayName] = name,
            [EnvironmentVariableSchema.Type] = new OptionSetValue((int)type),
        };
        if (store is not null) definition[EnvironmentVariableSchema.SecretStore] = new OptionSetValue(store.Value);
        return service.CreateAsync(definition);
    }

    private static Entity ValueRow(Guid definitionId, string? value, Guid? id = null, bool withValue = true)
    {
        var row = new Entity(EnvironmentVariableSchema.Value, id ?? Guid.Empty)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, definitionId),
        };
        if (withValue) row[EnvironmentVariableSchema.ValueColumn] = value;
        return row;
    }

    private Task<Guid> CreateValueAsync(Guid definitionId, string? value) => Admin.CreateAsync(ValueRow(definitionId, value));

    private Task UpdateValueAsync(Guid valueId, string? value) =>
        Admin.UpdateAsync(new Entity(EnvironmentVariableSchema.Value, valueId) { [EnvironmentVariableSchema.ValueColumn] = value });

    private static async Task<XrmdFaultException> RefusedAsync(Func<Task> act, int status = 400)
    {
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(status);
        return fault;
    }

    private static string BlankMessage(string name) => $"The value of the secret environment variable '{name}' cannot be empty.";
    private static string TooLongMessage(string name, int max = 4000) =>
        $"The value of the secret environment variable '{name}' is longer than {max} characters.";

    private static Task<OrganizationResponse> RetrieveSecretAsync(OrganizationService service, string name) =>
        service.ExecuteAsync(new OrganizationRequest("RetrieveEnvironmentVariableSecretValue") { ["EnvironmentVariableName"] = name });

    private HttpRequestMessage WebApi(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, "/api/data/v9.2/" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(fx.Inner.AdminObjectId, fx.Inner.BaseUrl));
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static Guid IdFromLocation(HttpResponseMessage response)
    {
        var location = response.Headers.Location!.ToString();
        return Guid.Parse(location[(location.LastIndexOf('(') + 1)..location.LastIndexOf(')')]);
    }

    // ---- writes ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_stores_secret_and_value_column_is_null()
    {
        var definitionId = await CreateDefinitionAsync(NewName());
        var post = await fx.KeyedClient.SendAsync(WebApi(HttpMethod.Post, "environmentvariablevalues", new Dictionary<string, object?>
        {
            ["value"] = Plain,
            ["EnvironmentVariableDefinitionId@odata.bind"] = $"/environmentvariabledefinitions({definitionId})",
        }));
        post.StatusCode.Should().Be(HttpStatusCode.NoContent, await post.Content.ReadAsStringAsync());
        var valueId = IdFromLocation(post);

        var get = await fx.KeyedClient.SendAsync(WebApi(HttpMethod.Get, $"environmentvariablevalues({valueId})?$select=value,schemaname"));
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonNode.Parse(await get.Content.ReadAsStringAsync())!;
        json["value"].Should().BeNull("the value column of a secret's row stays null");
        json["schemaname"]!.GetValue<string>().Should().NotBeNullOrEmpty();

        (await ValueColumnAsync(valueId)).Should().BeNull();
        (await SecretAsync(valueId)).Should().Be(Plain);
        var raw = await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT protectedvalue FROM meta.environmentvariable_secret WHERE environmentvariablevalueid = @id");
            cmd.AddParameter("@id", DbType.Guid, valueId);
            return (string)(await cmd.ExecuteScalarAsync(default))!;
        });
        raw.Should().NotContain(Plain);
    }

    [Fact]
    public async Task Update_replaces_secret()
    {
        var definitionId = await CreateDefinitionAsync(NewName());
        var valueId = await CreateValueAsync(definitionId, Plain);

        var patch = await fx.KeyedClient.SendAsync(WebApi(HttpMethod.Patch, $"environmentvariablevalues({valueId})",
            new Dictionary<string, object?> { ["value"] = Second }));
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent, await patch.Content.ReadAsStringAsync());
        (await SecretAsync(valueId)).Should().Be(Second);
        (await ValueColumnAsync(valueId)).Should().BeNull();

        // The lookup and the value together (the same definition).
        await Admin.UpdateAsync(ValueRow(definitionId, Plain, valueId));
        (await SecretAsync(valueId)).Should().Be(Plain);
        (await SecretCountAsync(valueId)).Should().Be(1);
        (await ValueColumnAsync(valueId)).Should().BeNull();
    }

    [Fact]
    public async Task Update_without_value_keeps_secret()
    {
        var definitionId = await CreateDefinitionAsync(NewName());
        var valueId = await CreateValueAsync(definitionId, Plain);

        await Admin.UpdateAsync(ValueRow(definitionId, null, valueId, withValue: false));
        await Admin.UpdateAsync(new Entity(EnvironmentVariableSchema.Value, valueId) { [EnvironmentVariableSchema.SchemaName] = NewName() + "_v" });
        (await SecretAsync(valueId)).Should().Be(Plain);
    }

    [Fact]
    public async Task Upsert_and_CreateMultiple_strip_secret()
    {
        // Upsert that creates, then one that updates (with the lookup, then with the value only).
        var upsertDefinition = await CreateDefinitionAsync(NewName());
        var upsertId = Guid.NewGuid();
        var created = (UpsertResponse)await Admin.ExecuteAsync(new UpsertRequest { Target = ValueRow(upsertDefinition, Plain, upsertId) });
        created.RecordCreated.Should().BeTrue();
        (await SecretAsync(upsertId)).Should().Be(Plain);
        (await ValueColumnAsync(upsertId)).Should().BeNull();
        var updated = (UpsertResponse)await Admin.ExecuteAsync(new UpsertRequest
        {
            Target = new Entity(EnvironmentVariableSchema.Value, upsertId) { [EnvironmentVariableSchema.ValueColumn] = Second },
        });
        updated.RecordCreated.Should().BeFalse();
        (await SecretAsync(upsertId)).Should().Be(Second);
        (await ValueColumnAsync(upsertId)).Should().BeNull();

        // CreateMultiple, then UpdateMultiple and UpsertMultiple of the same rows.
        var first = await CreateDefinitionAsync(NewName());
        var second = await CreateDefinitionAsync(NewName());
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await Admin.ExecuteAsync(new CreateMultipleRequest
        {
            Targets = new EntityCollection([ValueRow(first, Plain, a), ValueRow(second, Second, b)]) { EntityName = EnvironmentVariableSchema.Value },
        });
        (await SecretAsync(a)).Should().Be(Plain);
        (await SecretAsync(b)).Should().Be(Second);
        (await ValueColumnAsync(a)).Should().BeNull();
        (await ValueColumnAsync(b)).Should().BeNull();

        await Admin.ExecuteAsync(new UpdateMultipleRequest
        {
            Targets = new EntityCollection([
                new Entity(EnvironmentVariableSchema.Value, a) { [EnvironmentVariableSchema.ValueColumn] = "u-" + Second },
                new Entity(EnvironmentVariableSchema.Value, b) { [EnvironmentVariableSchema.ValueColumn] = "u-" + Plain },
            ]) { EntityName = EnvironmentVariableSchema.Value },
        });
        (await SecretAsync(a)).Should().Be("u-" + Second);
        (await SecretAsync(b)).Should().Be("u-" + Plain);

        var third = await CreateDefinitionAsync(NewName());
        var c = Guid.NewGuid();
        await Admin.ExecuteAsync(new UpsertMultipleRequest
        {
            Targets = new EntityCollection([
                new Entity(EnvironmentVariableSchema.Value, a) { [EnvironmentVariableSchema.ValueColumn] = "m-" + Plain },
                ValueRow(third, "m-" + Second, c),
            ]) { EntityName = EnvironmentVariableSchema.Value },
        });
        (await SecretAsync(a)).Should().Be("m-" + Plain);
        (await SecretAsync(c)).Should().Be("m-" + Second);
        foreach (var id in new[] { a, b, c }) (await ValueColumnAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task Blank_secret_is_T_Blank()
    {
        var name = NewName();
        var definitionId = await CreateDefinitionAsync(name);
        foreach (var blank in new[] { "", "   ", null })
            (await RefusedAsync(() => CreateValueAsync(definitionId, blank))).Message.Should().Be(BlankMessage(name));

        var valueId = await CreateValueAsync(definitionId, Plain);
        foreach (var blank in new[] { "", " \t", null })
            (await RefusedAsync(() => UpdateValueAsync(valueId, blank))).Message.Should().Be(BlankMessage(name));
        (await SecretAsync(valueId)).Should().Be(Plain, "a refused Update keeps the stored secret");

        // A value that is not a string is refused too, without echoing it.
        (await RefusedAsync(() => Admin.UpdateAsync(new Entity(EnvironmentVariableSchema.Value, valueId) { [EnvironmentVariableSchema.ValueColumn] = 42 })))
            .Message.Should().NotContain("42");
    }

    [Fact]
    public async Task Secret_over_4000_is_T_TooLong()
    {
        var name = NewName();
        var definitionId = await CreateDefinitionAsync(name);
        var valueId = await CreateValueAsync(definitionId, Plain);

        // The strip itself: 4000 characters is the maximum, T-TooLong above it, and the value is out of the Target either way.
        async Task<Xrmd.Model.Records.Record> StripAsync(string value)
        {
            var target = new Xrmd.Model.Records.Record(EnvironmentVariableSchema.Value, valueId) { [EnvironmentVariableSchema.ValueColumn] = value };
            await using var conn = await Factory.OpenAsync(default);
            await using var tx = await conn.BeginTransactionAsync();
            try { (await PendingEnvironmentVariableSecrets.StripAsync(target, new DataSession(conn, tx), default)).Should().BeTrue(); }
            finally { await tx.RollbackAsync(); }
            return target;
        }
        var longest = new string('x', 3990) + "NEVERLEAK1";
        var kept = await StripAsync(longest);
        kept.Contains(EnvironmentVariableSchema.ValueColumn).Should().BeFalse();
        PendingEnvironmentVariableSecrets.Claim(kept)!.Value.Should().Be(longest);

        var tooLong = new Xrmd.Model.Records.Record(EnvironmentVariableSchema.Value, valueId) { [EnvironmentVariableSchema.ValueColumn] = longest + "y" };
        var fault = await RefusedAsync(async () =>
        {
            await using var conn = await Factory.OpenAsync(default);
            await using var tx = await conn.BeginTransactionAsync();
            try { await PendingEnvironmentVariableSecrets.StripAsync(tooLong, new DataSession(conn, tx), default); }
            finally { await tx.RollbackAsync(); }
        });
        fault.Message.Should().Be(TooLongMessage(name));
        tooLong.Contains(EnvironmentVariableSchema.ValueColumn).Should().BeFalse("the value leaves the Target before the refusal");
        PendingEnvironmentVariableSecrets.Claim(tooLong).Should().BeNull();

        // Through the organization service: the longest value the seeded column accepts is stored; a longer one is refused (400)
        // without echoing it, and the stored secret stays.
        var columnMax = new string('w', 1990) + "NEVERLEAK2";
        await UpdateValueAsync(valueId, columnMax);
        (await SecretAsync(valueId)).Should().Be(columnMax);
        var refused = await RefusedAsync(() => UpdateValueAsync(valueId, longest + "y"));
        refused.Message.Should().NotContain("NEVERLEAK");
        (await SecretAsync(valueId)).Should().Be(columnMax);
    }

    [Fact]
    public async Task Secret_keeps_whitespace_exactly()
    {
        var definitionId = await CreateDefinitionAsync(NewName());
        const string spaced = "  a b \n";
        var valueId = await CreateValueAsync(definitionId, spaced);
        (await SecretAsync(valueId)).Should().Be(spaced);
        await UpdateValueAsync(valueId, "\t" + spaced + "\r\n");
        (await SecretAsync(valueId)).Should().Be("\t" + spaced + "\r\n");
    }

    [Fact]
    public async Task No_key_is_T_NoKey()
    {
        var unkeyed = TestServices.NewOrganizationService(fx.Inner.App.Services, fx.Inner.AdminObjectId);
        var name = NewName();
        var definitionId = await CreateDefinitionAsync(unkeyed, name);
        var fault = await RefusedAsync(() => unkeyed.CreateAsync(ValueRow(definitionId, Plain)));
        fault.Message.Should().Be(
            $"Environment variable '{name}' is a secret, and this installation has no secrets key (XRMD_SECRETS_KEY). Run 'xrmd server upgrade' to create it.");

        // Over the Web API: 400 with the same text.
        var post = await fx.UnkeyedClient.SendAsync(WebApi(HttpMethod.Post, "environmentvariablevalues", new Dictionary<string, object?>
        {
            ["value"] = Plain,
            ["EnvironmentVariableDefinitionId@odata.bind"] = $"/environmentvariabledefinitions({definitionId})",
        }));
        post.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var text = await post.Content.ReadAsStringAsync();
        text.Should().Contain("has no secrets key (XRMD_SECRETS_KEY)").And.NotContain(Plain);
    }

    [Fact]
    public async Task Store0_value_written_as_text_unchanged()
    {
        const string reference = "/subscriptions/x/resourceGroups/y/providers/Microsoft.KeyVault/vaults/z/secrets/s";
        var keyVault = await CreateDefinitionAsync(NewName(), VariableType.Secret, 0);
        var keyVaultValue = await CreateValueAsync(keyVault, reference);
        (await ValueColumnAsync(keyVaultValue)).Should().Be(reference);
        (await SecretCountAsync(keyVaultValue)).Should().Be(0);

        var unset = await CreateDefinitionAsync(NewName(), VariableType.Secret, null);
        var unsetValue = await CreateValueAsync(unset, reference);
        (await ValueColumnAsync(unsetValue)).Should().Be(reference);

        var plain = await CreateDefinitionAsync(NewName(), VariableType.String, null);
        var plainValue = await CreateValueAsync(plain, "  plain text ");
        (await ValueColumnAsync(plainValue)).Should().Be("  plain text ");
        (await SecretCountAsync(plainValue)).Should().Be(0);
    }

    [Fact]
    public async Task Repointing_secret_row_to_plain_definition_drops_secret()
    {
        var secret = await CreateDefinitionAsync(NewName());
        var valueId = await CreateValueAsync(secret, Plain);
        var plain = await CreateDefinitionAsync(NewName(), VariableType.String, null);

        await Admin.UpdateAsync(ValueRow(plain, "now plain", valueId));
        (await ValueColumnAsync(valueId)).Should().Be("now plain");
        (await SecretCountAsync(valueId)).Should().Be(0, "a secret no definition reads is not kept");
    }

    [Fact]
    public async Task Repointing_between_secret_definitions_without_value_drops_secret()
    {
        // Final review (R7): the row moves from secret A to secret B without a new value; A's secret must not answer for B.
        var (nameA, nameB) = (NewName(), NewName());
        var a = await CreateDefinitionAsync(nameA);
        var b = await CreateDefinitionAsync(nameB);
        var valueId = await CreateValueAsync(a, Plain);

        await Admin.UpdateAsync(ValueRow(b, null, valueId, withValue: false));
        (await SecretCountAsync(valueId)).Should().Be(0, "the secret belonged to the definition the row left");
        (await SecretAsync(valueId)).Should().BeNull();
        (await RetrieveSecretAsync(Admin, nameB)).Results["EnvironmentVariableSecretValue"].Should().BeNull();
        (await ValueColumnAsync(valueId)).Should().BeNull();

        // The same lookup again (no move) keeps the secret; a move with a new value stores the new value.
        await UpdateValueAsync(valueId, Second);
        await Admin.UpdateAsync(ValueRow(b, null, valueId, withValue: false));
        (await SecretAsync(valueId)).Should().Be(Second);
        await Admin.UpdateAsync(ValueRow(a, Plain, valueId));
        (await RetrieveSecretAsync(Admin, nameA)).Results["EnvironmentVariableSecretValue"].Should().Be(Plain);
        (await SecretAsync(valueId)).Should().Be(Plain);
        (await ValueColumnAsync(valueId)).Should().BeNull();
    }

    [Fact]
    public async Task Create_without_value_is_T_Blank()
    {
        // Final review (R10): a value row of a store-1 Secret is never created without its secret.
        var name = NewName();
        var definitionId = await CreateDefinitionAsync(name);
        var id = Guid.NewGuid();
        (await RefusedAsync(() => Admin.CreateAsync(ValueRow(definitionId, null, id, withValue: false)))).Message.Should().Be(BlankMessage(name));
        (await RefusedAsync(() => Admin.CreateAsync(ValueRow(definitionId, null, id)))).Message.Should().Be(BlankMessage(name));
        (await InSessionAsync(async s =>
        {
            await using var cmd = s.Command("SELECT COUNT(*) FROM data.environmentvariablevalue WHERE environmentvariablevalueid = @id");
            cmd.AddParameter("@id", DbType.Guid, id);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(default));
        })).Should().Be(0);

        // The core itself refuses it too (a write that skips the pipeline); a migration writes it as its source has it, without secret.
        var caller = await TestServices.CallerAsync(Services, fx.Inner.AdminObjectId);
        var row = new Xrmd.Model.Records.Record(EnvironmentVariableSchema.Value, id)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new Xrmd.Model.Records.RecordReference { LogicalName = EnvironmentVariableSchema.Definition, Id = definitionId },
        };
        async Task CoreCreateAsync(bool migration)
        {
            using var scope = Services.CreateScope();
            var core = scope.ServiceProvider.GetRequiredService<CoreOperations>();
            await using var conn = await Factory.OpenAsync(default);
            await using var tx = await conn.BeginTransactionAsync();
            using (migration ? MigrationScope.Enter() : null)
                await core.CreateRecordAsync(new DataSession(conn, tx), caller, row, default);
            await tx.CommitAsync();
        }
        (await RefusedAsync(() => CoreCreateAsync(migration: false))).Message.Should().Be(BlankMessage(name));
        await CoreCreateAsync(migration: true);
        (await SecretCountAsync(id)).Should().Be(0);
        (await ValueColumnAsync(id)).Should().BeNull();
        await Admin.DeleteAsync(EnvironmentVariableSchema.Value, id);
    }

    [Fact]
    public async Task Secret_lengthened_by_a_stage_20_plugin_over_the_column_is_T_TooLong()
    {
        // Final review (R9): the strip's limit is the column's MaxLength (2000), so a value a plug-in lengthened beyond what the
        // entry points accept is refused with the effective number.
        await Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        var name = NewName();
        var definitionId = await CreateDefinitionAsync(name);
        var valueId = await CreateValueAsync(definitionId, Plain);
        var admin = Admin;
        try
        {
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(admin, assembly, "Xrmd.TestPlugins.SetAttributePlugin");
            await PluginTestHelper.RegisterStepAsync(admin, type, "Update", EnvironmentVariableSchema.Value, 20,
                config: "value=" + new string('p', 2001));
            Services.GetRequiredService<StepRegistry>().Invalidate();

            (await RefusedAsync(() => UpdateValueAsync(valueId, Second))).Message.Should().Be(TooLongMessage(name, 2000));
            (await SecretAsync(valueId)).Should().Be(Plain, "the refused Update keeps the stored secret");
        }
        finally
        {
            await PluginTestHelper.ClearAsync(Services.GetRequiredService<IConfiguration>()["ConnectionStrings:Org"]!);
            Services.GetRequiredService<StepRegistry>().Invalidate();
        }

        // The strip with the table's limit (what the pipeline passes): 2000 is accepted, 2001 is not.
        var table = Services.GetRequiredService<IMetadataStore>().GetTable(EnvironmentVariableSchema.Value);
        PendingEnvironmentVariableSecrets.EffectiveMaxLength(table).Should().Be(2000);
        PendingEnvironmentVariableSecrets.EffectiveMaxLength(null).Should().Be(PendingEnvironmentVariableSecrets.MaxLength);
    }

    // ---- no leak -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Async_step_and_webhook_never_see_secret()
    {
        await Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        var options = Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        options.WebhookAllowAnyPort = true;
        using var receiver = new WebhookDeliveryTests.Receiver();
        var admin = Admin;
        try
        {
            var endpoint = await admin.CreateAsync(new Entity(ServiceEndpointSchema.Table)
            {
                ["name"] = _tag + " hook", ["contract"] = new OptionSetValue(ServiceEndpointSchema.WebhookContract),
                ["authtype"] = new OptionSetValue(ServiceEndpointSchema.WebhookKey), ["url"] = receiver.Url,
                [ServiceEndpointSchema.AuthValue] = "hook-key",
            });
            // Stage 20 sees the Target as sent (the positive control); stage 40, synchronous or not, and the async plug-in step do not.
            foreach (var (message, stage) in new[] { ("Create", 20), ("Create", 40), ("Update", 20), ("Update", 40) })
                await WebhookDeliveryTests.CreateWebhookStepAsync(admin, endpoint, message, EnvironmentVariableSchema.Value, stage);
            await WebhookDeliveryTests.CreateWebhookStepAsync(admin, endpoint, "Create", EnvironmentVariableSchema.Value, 40, mode: 1);
            var assembly = await PluginTestHelper.EnsureAssemblyAsync(admin, PluginTestHelper.TestPluginBytes);
            var type = await PluginTestHelper.RegisterTypeAsync(admin, assembly, "Xrmd.TestPlugins.ThrowPlugin");
            await PluginTestHelper.RegisterStepAsync(admin, type, "Create", EnvironmentVariableSchema.Value, 40, mode: 1);
            await PluginTestHelper.RegisterStepAsync(admin, type, "Update", EnvironmentVariableSchema.Value, 40, mode: 1);

            var definitionId = await CreateDefinitionAsync(NewName());
            var valueId = await CreateValueAsync(definitionId, Plain);
            await UpdateValueAsync(valueId, Second);
            (await SecretAsync(valueId)).Should().Be(Second);

            var bodies = receiver.Requests.Select(r => (Stage: r.Body.GetProperty("Stage").GetInt32(), r.Text)).ToList();
            bodies.Where(b => b.Stage == 20).Should().HaveCount(2).And.OnlyContain(b => b.Text.Contains(Plain) || b.Text.Contains(Second),
                "a stage-20 step sees the Target as sent");
            bodies.Where(b => b.Stage == 40).Should().HaveCount(2).And.OnlyContain(b => !b.Text.Contains(Plain) && !b.Text.Contains(Second)
                && b.Text.Contains(EnvironmentVariableSchema.Value));

            var jobs = await InSessionAsync(async s =>
            {
                await using var cmd = s.Command("SELECT data FROM data.asyncoperation");
                await using var rd = await cmd.ExecuteReaderAsync(CancellationToken.None);
                var all = new List<string>();
                while (await rd.ReadAsync(default)) all.Add(rd.IsDBNull(0) ? "" : rd.GetString(0));
                return all;
            });
            jobs.Where(j => j.Contains(valueId.ToString())).Should().HaveCount(3, "the async webhook and the two async plug-in steps queue a job each");
            jobs.Should().OnlyContain(j => !j.Contains(Plain) && !j.Contains(Second));
        }
        finally
        {
            options.WebhookAllowAnyPort = false;
            await PluginTestHelper.ClearAsync(Services.GetRequiredService<IConfiguration>()["ConnectionStrings:Org"]!);
            await ExecAsync("DELETE FROM data.serviceendpoint; DELETE FROM meta.serviceendpoint_secret; DELETE FROM data.asyncoperation");
            Services.GetRequiredService<StepRegistry>().Invalidate();
        }
    }

    [Fact]
    public async Task Audit_row_has_no_secret()
    {
        // xrmverse does not apply IsAuditEnabled to this system table (UpdateEntity refuses it), so the table's loaded definition is
        // turned on in memory for this test, with its value and schemaname columns: the audit must still never hold the plaintext.
        var admin = Admin;
        (await RefusedAsync(() => admin.ExecuteAsync(new UpdateEntityRequest
        {
            Entity = new EntityMetadata { LogicalName = EnvironmentVariableSchema.Value, IsAuditEnabled = new BooleanManagedProperty(true) },
        }))).Message.Should().Contain("IsAuditEnabled");
        var table = Services.GetRequiredService<IMetadataStore>().GetTable(EnvironmentVariableSchema.Value)!;
        var columns = (table.Attributes ?? []).Where(c => c.LogicalName is EnvironmentVariableSchema.ValueColumn or EnvironmentVariableSchema.SchemaName).ToList();
        columns.Should().HaveCount(2);
        var saved = (Table: table.IsAuditEnabled, Columns: columns.Select(c => c.IsAuditEnabled).ToList());
        var organization = await OrganizationIdAsync();
        await admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = true });
        table.IsAuditEnabled = new Xrmd.Model.Metadata.ManagedFlag { Value = true };
        foreach (var column in columns) column.IsAuditEnabled = new Xrmd.Model.Metadata.ManagedFlag { Value = true };
        try
        {
            var definitionId = await CreateDefinitionAsync(NewName());
            var valueId = await CreateValueAsync(definitionId, Plain);
            await UpdateValueAsync(valueId, Second);
            await Admin.UpdateAsync(ValueRow(definitionId, Plain, valueId));
            await Admin.UpdateAsync(new Entity(EnvironmentVariableSchema.Value, valueId) { [EnvironmentVariableSchema.SchemaName] = _tag + "_audited" });

            var rows = await InSessionAsync(async s =>
            {
                await using var cmd = s.Command("SELECT changedata FROM data.audit WHERE objectid = @id");
                cmd.AddParameter("@id", DbType.Guid, valueId);
                await using var rd = await cmd.ExecuteReaderAsync(CancellationToken.None);
                var all = new List<string>();
                while (await rd.ReadAsync(default)) all.Add(rd.IsDBNull(0) ? "" : rd.GetString(0));
                return all;
            });
            rows.Should().Contain(r => r.Contains(_tag + "_audited"), "the table is audited, or the check below is vacuous");
            rows.Should().OnlyContain(r => !r.Contains(Plain) && !r.Contains(Second));
        }
        finally
        {
            table.IsAuditEnabled = saved.Table;
            for (var i = 0; i < columns.Count; i++) columns[i].IsAuditEnabled = saved.Columns[i];
            await admin.UpdateAsync(new Entity("organization", organization) { ["isauditenabled"] = false });
        }
    }

    [Fact]
    public async Task Request_log_has_no_secret()
    {
        var name = NewName();
        var definitionId = await CreateDefinitionAsync(name);
        var responses = new List<string>();
        async Task<HttpResponseMessage> Send(HttpRequestMessage request, HttpStatusCode expected)
        {
            var response = await fx.KeyedClient.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(expected, text);
            responses.Add(text);
            return response;
        }

        var post = await Send(WebApi(HttpMethod.Post, "environmentvariablevalues", new Dictionary<string, object?>
        {
            ["value"] = Plain,
            ["EnvironmentVariableDefinitionId@odata.bind"] = $"/environmentvariabledefinitions({definitionId})",
        }), HttpStatusCode.NoContent);
        var valueId = IdFromLocation(post);
        await Send(WebApi(HttpMethod.Patch, $"environmentvariablevalues({valueId})", new Dictionary<string, object?> { ["value"] = Second }),
            HttpStatusCode.NoContent);
        await Send(WebApi(HttpMethod.Get, $"environmentvariablevalues({valueId})"), HttpStatusCode.OK);
        await Send(WebApi(HttpMethod.Get, $"environmentvariablevalues?$filter=environmentvariablevalueid eq {valueId}"), HttpStatusCode.OK);
        // A refusal does not echo the value either.
        await Send(WebApi(HttpMethod.Patch, $"environmentvariablevalues({valueId})",
            new Dictionary<string, object?> { ["value"] = new string('z', 4000) + Plain }), HttpStatusCode.BadRequest);
        responses.Should().OnlyContain(t => !t.Contains("NEVER-LEAK"));

        var log = Services.GetRequiredService<LogRingBuffer>().Query(LogLevel.Trace, null, 5000);
        log.Should().Contain(e => e.Message.Contains("/environmentvariablevalues"), "the request log must hold the calls, or the check below is vacuous");
        log.Should().OnlyContain(e => !(e.Message + e.Exception).Contains("NEVER-LEAK"));
    }
}
