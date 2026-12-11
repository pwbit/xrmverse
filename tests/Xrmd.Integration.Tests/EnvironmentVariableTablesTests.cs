using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Metadata.Sdk;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;

namespace Xrmd.Integration.Tests;

/// <summary>#167, task 1 (needs a database): the seeded environment variable tables and their write rules (ruling E2).</summary>
[Collection("xrmd")]
public sealed class EnvironmentVariableTablesTests(XrmdFixture fx)
{
    private IMetadataStore Store => fx.App.Services.GetRequiredService<IMetadataStore>();

    private static string NewName() => "xv_Var" + Guid.NewGuid().ToString("N")[..10];

    private Task<Guid> CreateDefinitionAsync(string schemaName, string? defaultValue = null)
    {
        var definition = new Entity(EnvironmentVariableSchema.Definition)
        {
            [EnvironmentVariableSchema.SchemaName] = schemaName,
            [EnvironmentVariableSchema.DisplayName] = schemaName,
            [EnvironmentVariableSchema.Type] = new OptionSetValue((int)VariableType.String),
        };
        if (defaultValue is not null) definition[EnvironmentVariableSchema.DefaultValue] = defaultValue;
        return ServiceFor(fx, fx.AdminObjectId).CreateAsync(definition);
    }

    private Task<Guid> CreateValueAsync(Guid definitionId, string value, string? schemaName = null)
    {
        var row = new Entity(EnvironmentVariableSchema.Value)
        {
            [EnvironmentVariableSchema.ValueColumn] = value,
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, definitionId),
        };
        if (schemaName is not null) row[EnvironmentVariableSchema.SchemaName] = schemaName;
        return ServiceFor(fx, fx.AdminObjectId).CreateAsync(row);
    }

    private async Task<Guid> BasicUserAsync(Guid objectId)
    {
        var userId = await CreateUserAsync(fx, await RootBusinessUnitAsync(fx), objectId);
        await AssignRoleAsync(fx, userId, StandardRoles.BasicUser);
        return userId;
    }

    [Theory]
    [InlineData("environmentvariabledefinition", "environmentvariabledefinitions", "environmentvariabledefinitionid", 380)]
    [InlineData("environmentvariablevalue", "environmentvariablevalues", "environmentvariablevalueid", 381)]
    public void Tables_exist_with_dataverse_names(string table, string set, string id, int otc)
    {
        var e = Store.GetEntity(table);
        e.Should().NotBeNull();
        (e!.EntitySetName, e.PrimaryIdAttribute, e.PrimaryNameAttribute, e.ObjectTypeCode, e.OwnershipType)
            .Should().Be((set, id, EnvironmentVariableSchema.SchemaName, otc, OwnershipTypes.UserOwned));
        Store.GetEntityByObjectTypeCode(otc)!.LogicalName.Should().Be(table);
        Store.GetRelationship(EnvironmentVariableSchema.Relationship).Should().NotBeNull();
    }

    [Fact]
    public async Task Basic_user_reads_definitions_and_values()
    {
        var definition = await CreateDefinitionAsync(NewName(), "fallback");
        await CreateValueAsync(definition, "current");
        var alice = Guid.NewGuid();
        await BasicUserAsync(alice);
        foreach (var set in new[] { "environmentvariabledefinitions", "environmentvariablevalues" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/data/v9.2/{set}?$top=5");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", DevTokenFactory.Create(alice, fx.BaseUrl));
            var response = await fx.Client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, set + ": " + body);
            body.Should().Contain("schemaname");
        }
    }

    [Fact]
    public async Task Duplicate_schema_name_is_refused()
    {
        var name = NewName();
        await CreateDefinitionAsync(name);
        var act = () => CreateDefinitionAsync(name.ToLowerInvariant());
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(400);
        fault.Message.Should().Contain(name.ToLowerInvariant());
    }

    [Fact]
    public async Task Schema_name_cannot_change()
    {
        var name = NewName();
        var id = await CreateDefinitionAsync(name);
        var service = ServiceFor(fx, fx.AdminObjectId);
        // Writing the same name again (or changing another column) is allowed.
        await service.UpdateAsync(new Entity(EnvironmentVariableSchema.Definition, id)
        {
            [EnvironmentVariableSchema.SchemaName] = name, [EnvironmentVariableSchema.DefaultValue] = "x",
        });
        var act = () => service.UpdateAsync(new Entity(EnvironmentVariableSchema.Definition, id) { [EnvironmentVariableSchema.SchemaName] = name + "2" });
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(400);
        fault.Message.Should().Contain(name);
    }

    [Fact]
    public async Task Second_value_is_refused()
    {
        var name = NewName();
        var definition = await CreateDefinitionAsync(name);
        await CreateValueAsync(definition, "one");
        var act = () => CreateValueAsync(definition, "two");
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(400);
        fault.Message.Should().Contain(name);

        // Moving another definition's value onto this one is refused too.
        var other = await CreateDefinitionAsync(NewName());
        var otherValue = await CreateValueAsync(other, "three");
        var move = () => ServiceFor(fx, fx.AdminObjectId).UpdateAsync(new Entity(EnvironmentVariableSchema.Value, otherValue)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, definition),
        });
        (await move.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(400);
    }

    [Fact]
    public async Task Value_needs_an_existing_definition()
    {
        var missing = () => CreateValueAsync(Guid.NewGuid(), "orphan");
        (await missing.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(400);
        var none = () => ServiceFor(fx, fx.AdminObjectId).CreateAsync(new Entity(EnvironmentVariableSchema.Value)
        {
            [EnvironmentVariableSchema.ValueColumn] = "orphan",
        });
        (await none.Should().ThrowAsync<XrmdFaultException>()).Which.HttpStatus.Should().Be(400);
    }

    [Fact]
    public async Task Value_schema_name_defaults_to_definition()
    {
        var name = NewName();
        var definition = await CreateDefinitionAsync(name);
        var value = await CreateValueAsync(definition, "v");
        var row = await ServiceFor(fx, fx.AdminObjectId).RetrieveAsync(EnvironmentVariableSchema.Value, value,
            new ColumnSet(EnvironmentVariableSchema.SchemaName));
        row.GetAttributeValue<string>(EnvironmentVariableSchema.SchemaName).Should().Be(name);

        var given = await CreateValueAsync(await CreateDefinitionAsync(NewName()), "w", schemaName: "xv_Own");
        (await ServiceFor(fx, fx.AdminObjectId).RetrieveAsync(EnvironmentVariableSchema.Value, given, new ColumnSet(EnvironmentVariableSchema.SchemaName)))
            .GetAttributeValue<string>(EnvironmentVariableSchema.SchemaName).Should().Be("xv_Own");
    }

    [Fact]
    public async Task Deleting_definition_deletes_value()
    {
        var definition = await CreateDefinitionAsync(NewName());
        var value = await CreateValueAsync(definition, "gone");
        var service = ServiceFor(fx, fx.AdminObjectId);
        await service.DeleteAsync(EnvironmentVariableSchema.Definition, definition);
        var query = new QueryExpression(EnvironmentVariableSchema.Value) { ColumnSet = new ColumnSet(false) };
        query.Criteria.AddCondition(EnvironmentVariableSchema.Value + "id", ConditionOperator.Equal, value);
        (await service.RetrieveMultipleAsync(query)).Entities.Should().BeEmpty();
    }

    [Fact]
    public async Task Plugin_style_query_with_outer_link_returns_value()
    {
        var withValue = NewName();
        await CreateValueAsync(await CreateDefinitionAsync(withValue, "default-a"), "value-a");
        var withoutValue = NewName();
        await CreateDefinitionAsync(withoutValue, "default-b");
        var bob = Guid.NewGuid();
        await BasicUserAsync(bob);

        var query = new QueryExpression(EnvironmentVariableSchema.Definition)
        {
            ColumnSet = new ColumnSet(EnvironmentVariableSchema.SchemaName, EnvironmentVariableSchema.DefaultValue),
        };
        query.Criteria.AddCondition(EnvironmentVariableSchema.SchemaName, ConditionOperator.In, withValue, withoutValue);
        var link = query.AddLink(EnvironmentVariableSchema.Value, "environmentvariabledefinitionid", EnvironmentVariableSchema.DefinitionLookup,
            JoinOperator.LeftOuter);
        link.EntityAlias = "v";
        link.Columns = new ColumnSet(EnvironmentVariableSchema.ValueColumn);

        var rows = (await ServiceFor(fx, bob).RetrieveMultipleAsync(query)).Entities;
        rows.Should().HaveCount(2);
        var a = rows.Single(r => r.GetAttributeValue<string>(EnvironmentVariableSchema.SchemaName) == withValue);
        a.GetAttributeValue<string>(EnvironmentVariableSchema.DefaultValue).Should().Be("default-a");
        a.GetAttributeValue<AliasedValue>("v.value").Value.Should().Be("value-a");
        var b = rows.Single(r => r.GetAttributeValue<string>(EnvironmentVariableSchema.SchemaName) == withoutValue);
        b.GetAttributeValue<string>(EnvironmentVariableSchema.DefaultValue).Should().Be("default-b");
        b.Contains("v.value").Should().BeFalse();
    }

    // ---- X.18 task 2: the rules for Secret definitions and their value rows ----------------------------------------------

    private const string DefaultRefused = "is a secret: a secret cannot have a default value.";
    private const string ChangeRefused = "has a value: remove the value before changing its type or secret store.";
    private const string BypassRefused = "can only be written by a Create, Update or Upsert of environmentvariablevalue.";

    private Task<Guid> CreateTypedDefinitionAsync(string schemaName, VariableType type, int? store = null, string? defaultValue = null)
    {
        var definition = new Entity(EnvironmentVariableSchema.Definition)
        {
            [EnvironmentVariableSchema.SchemaName] = schemaName,
            [EnvironmentVariableSchema.DisplayName] = schemaName,
            [EnvironmentVariableSchema.Type] = new OptionSetValue((int)type),
        };
        if (store is not null) definition[EnvironmentVariableSchema.SecretStore] = new OptionSetValue(store.Value);
        if (defaultValue is not null) definition[EnvironmentVariableSchema.DefaultValue] = defaultValue;
        return ServiceFor(fx, fx.AdminObjectId).CreateAsync(definition);
    }

    private static async Task Refused(Func<Task> act, params string[] contains)
    {
        var fault = (await act.Should().ThrowAsync<XrmdFaultException>()).Which;
        fault.HttpStatus.Should().Be(400);
        foreach (var text in contains) fault.Message.Should().Contain(text);
    }

    private Task UpdateDefinitionAsync(Guid id, params (string Column, object? Value)[] columns)
    {
        var e = new Entity(EnvironmentVariableSchema.Definition, id);
        foreach (var (column, value) in columns) e[column] = value;
        return ServiceFor(fx, fx.AdminObjectId).UpdateAsync(e);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Secret_definition_with_default_is_refused(int store)
    {
        var name = NewName();
        await Refused(() => CreateTypedDefinitionAsync(name, VariableType.Secret, store, "clear"), $"'{name}'", DefaultRefused);

        // Update: a default given to a Secret, and a Secret type given to a definition that has a default.
        var secret = NewName();
        var secretId = await CreateTypedDefinitionAsync(secret, VariableType.Secret, store);
        await Refused(() => UpdateDefinitionAsync(secretId, (EnvironmentVariableSchema.DefaultValue, "clear")), $"'{secret}'", DefaultRefused);
        var plain = NewName();
        var plainId = await CreateTypedDefinitionAsync(plain, VariableType.String, null, "d");
        await Refused(() => UpdateDefinitionAsync(plainId, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.Secret))), $"'{plain}'", DefaultRefused);
        // An empty default is no default.
        await UpdateDefinitionAsync(secretId, (EnvironmentVariableSchema.DefaultValue, ""));
    }

    [Fact]
    public async Task Type_change_with_value_is_refused()
    {
        var toSecret = NewName();
        var toSecretId = await CreateTypedDefinitionAsync(toSecret, VariableType.String);
        await CreateValueAsync(toSecretId, "v");
        await Refused(() => UpdateDefinitionAsync(toSecretId, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.Secret))),
            $"'{toSecret}'", ChangeRefused);

        var fromSecret = NewName();
        var fromSecretId = await CreateTypedDefinitionAsync(fromSecret, VariableType.Secret);
        await CreateValueAsync(fromSecretId, "v"); // store 0 keeps the text
        await Refused(() => UpdateDefinitionAsync(fromSecretId, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.String))),
            $"'{fromSecret}'", ChangeRefused);

        // Setting the same values is no change.
        await UpdateDefinitionAsync(fromSecretId, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.Secret)),
            (EnvironmentVariableSchema.SecretStore, new OptionSetValue(0)));
        // A change between two non-secret types is allowed.
        await UpdateDefinitionAsync(toSecretId, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.Json)));
    }

    [Fact]
    public async Task Store_change_with_value_is_refused()
    {
        var name = NewName();
        var id = await CreateTypedDefinitionAsync(name, VariableType.Secret, 0);
        await CreateValueAsync(id, "v");
        await Refused(() => UpdateDefinitionAsync(id, (EnvironmentVariableSchema.SecretStore, new OptionSetValue(1))), $"'{name}'", ChangeRefused);
        await UpdateDefinitionAsync(id, (EnvironmentVariableSchema.SecretStore, new OptionSetValue(0)));
    }

    [Fact]
    public async Task Type_change_without_value_is_allowed()
    {
        var id = await CreateTypedDefinitionAsync(NewName(), VariableType.String);
        await UpdateDefinitionAsync(id, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.Secret)),
            (EnvironmentVariableSchema.SecretStore, new OptionSetValue(1)));
        await UpdateDefinitionAsync(id, (EnvironmentVariableSchema.SecretStore, new OptionSetValue(0)));
        await UpdateDefinitionAsync(id, (EnvironmentVariableSchema.Type, new OptionSetValue((int)VariableType.String)));
    }

    [Fact]
    public async Task Plain_value_repointed_to_store1_secret_is_refused()
    {
        var plainId = await CreateTypedDefinitionAsync(NewName(), VariableType.String);
        var valueId = await CreateValueAsync(plainId, "clear text");
        var secret = NewName();
        var secretId = await CreateTypedDefinitionAsync(secret, VariableType.Secret, 1);
        // The update only moves the lookup, but the row still holds plain text.
        await Refused(() => ServiceFor(fx, fx.AdminObjectId).UpdateAsync(new Entity(EnvironmentVariableSchema.Value, valueId)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, secretId),
        }), $"'{secret}'", BypassRefused);
        // A plain value written to the row of a store-0 secret keeps today's behaviour.
        var keyVaultId = await CreateTypedDefinitionAsync(NewName(), VariableType.Secret, 0);
        await ServiceFor(fx, fx.AdminObjectId).UpdateAsync(new Entity(EnvironmentVariableSchema.Value, valueId)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, keyVaultId),
        });
    }

    [Fact]
    public async Task Value_column_written_for_store1_secret_outside_strip_is_refused()
    {
        // The rule is called directly on a final row, as a path that skipped Task 3's strip would reach it (the pipeline strips first).
        var name = NewName();
        var secretId = await CreateTypedDefinitionAsync(name, VariableType.Secret, 1);
        var keyVaultId = await CreateTypedDefinitionAsync(NewName(), VariableType.Secret, 0);
        var factory = fx.App.Services.GetRequiredService<IDbConnectionFactory>();

        async Task ApplyAsync(Guid definitionId, string? value)
        {
            await using var conn = await factory.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            var row = new Xrmd.Model.Records.Record(EnvironmentVariableSchema.Value);
            row[EnvironmentVariableSchema.DefinitionLookup] = definitionId;
            row[EnvironmentVariableSchema.ValueColumn] = value;
            try { await EnvironmentVariableRules.ApplyRowAsync(new DataSession(conn, tx), EnvironmentVariableSchema.Value, row, isCreate: true, Guid.NewGuid(), default); }
            finally { await tx.RollbackAsync(); }
        }

        await Refused(() => ApplyAsync(secretId, "clear"), $"'{name}'", BypassRefused);
        await ApplyAsync(secretId, null);
        await ApplyAsync(keyVaultId, "clear");
    }

    [Fact]
    public async Task Value_column_updated_for_store1_secret_outside_strip_is_refused()
    {
        // X.18, task 3 (carried from task 2's review): an Update's final row, as a path that skipped the strip would reach the rule.
        var name = NewName();
        var secretId = await CreateTypedDefinitionAsync(name, VariableType.Secret, 1);
        // A value row of the secret without text (a Create refuses it since the final review: T-Blank), made from a row of a plain
        // definition whose lookup is then moved with raw SQL.
        var carrierId = await CreateTypedDefinitionAsync(NewName(), VariableType.String);
        var secretValueId = await ServiceFor(fx, fx.AdminObjectId).CreateAsync(new Entity(EnvironmentVariableSchema.Value)
        {
            [EnvironmentVariableSchema.DefinitionLookup] = new EntityReference(EnvironmentVariableSchema.Definition, carrierId),
        });
        var factory = fx.App.Services.GetRequiredService<IDbConnectionFactory>();
        await using (var conn = await factory.OpenAsync())
        {
            var s = new DataSession(conn, null);
            await using var move = s.Command(
                $"UPDATE {s.DataTable(EnvironmentVariableSchema.Value)} SET {s.Quote(EnvironmentVariableSchema.DefinitionLookup)} = @d WHERE {s.Quote(EnvironmentVariableSchema.Value + "id")} = @id");
            move.AddParameter("@d", System.Data.DbType.Guid, secretId);
            move.AddParameter("@id", System.Data.DbType.Guid, secretValueId);
            (await move.ExecuteNonQueryAsync()).Should().Be(1);
        }
        var plainId = await CreateTypedDefinitionAsync(NewName(), VariableType.String);
        var plainValueId = await CreateValueAsync(plainId, "clear");

        async Task ApplyAsync(Guid valueId, Guid? definitionId, string? value)
        {
            await using var conn = await factory.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            var row = new Xrmd.Model.Records.Record(EnvironmentVariableSchema.Value);
            if (definitionId is { } d) row[EnvironmentVariableSchema.DefinitionLookup] = d;
            row[EnvironmentVariableSchema.ValueColumn] = value;
            try { await EnvironmentVariableRules.ApplyRowAsync(new DataSession(conn, tx), EnvironmentVariableSchema.Value, row, isCreate: false, valueId, default); }
            finally { await tx.RollbackAsync(); }
        }

        await Refused(() => ApplyAsync(secretValueId, null, "clear"), $"'{name}'", BypassRefused);
        await Refused(() => ApplyAsync(secretValueId, secretId, "clear"), $"'{name}'", BypassRefused);
        await ApplyAsync(secretValueId, null, null);
        await ApplyAsync(secretValueId, secretId, null);
        await ApplyAsync(plainValueId, null, "changed");
        await ApplyAsync(plainValueId, plainId, "changed");
    }

    [Fact]
    public async Task DefinitionKind_reads_name_secret_and_store()
    {
        var name = NewName();
        var id = await CreateTypedDefinitionAsync(name, VariableType.Secret, 1);
        var plain = await CreateTypedDefinitionAsync(NewName(), VariableType.String);
        var factory = fx.App.Services.GetRequiredService<IDbConnectionFactory>();
        await using var conn = await factory.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var s = new DataSession(conn, tx);
        (await EnvironmentVariableRules.DefinitionKindAsync(s, id, default))!.Value.Should().Be((name, true, (int?)1));
        (await EnvironmentVariableRules.DefinitionKindAsync(s, plain, default))!.Value.IsSecret.Should().BeFalse();
        (await EnvironmentVariableRules.DefinitionKindAsync(s, Guid.NewGuid(), default)).Should().BeNull();
        await tx.RollbackAsync();
    }
}
