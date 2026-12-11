using System.Data;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Records;
using static Xrmd.Metadata.EnvironmentVariableSchema;

namespace Xrmd.Security;

/// <summary>
/// The write rules of the environment variable tables (#167, ruling E2), run by the core on the final row of a Create or Update
/// (after the plug-ins, in the request's transaction), for every caller, the solution import included.
/// </summary>
public static class EnvironmentVariableRules
{
    /// <summary>
    /// For <c>environmentvariabledefinition</c>: <c>schemaname</c> is given on Create, unique among the definitions without regard to
    /// case, and unchanged by an Update. For <c>environmentvariablevalue</c>: the lookup names an existing definition that has no
    /// other value row (on Create, and on an Update that gives the lookup), and a Create without <c>schemaname</c> takes the
    /// definition's. Other tables: nothing. The rows read are locked (UPDLOCK, HOLDLOCK) until commit, so two concurrent writes
    /// cannot both pass.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument.</exception>
    public static async Task ApplyRowAsync(DataSession s, string entityLogicalName, Record row, bool isCreate, Guid id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(row);
        if (entityLogicalName == Definition) await DefinitionAsync(s, row, isCreate, id, ct);
        else if (entityLogicalName == Value) await ValueAsync(s, row, isCreate, id, ct);
    }

    /// <summary>
    /// The request-level part of E2, run by <see cref="SystemTableRules"/> before the privilege checks (which would answer a lookup
    /// to a missing record with 404): a Create or Update of <c>environmentvariablevalue</c> that gives the lookup must name an
    /// existing definition.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument.</exception>
    public static async Task DemandDefinitionGivenAsync(DataSession s, Record target, bool isCreate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(target);
        if (target.LogicalName != Value || (!isCreate && !target.Contains(DefinitionLookup))) return;
        var definitionId = DefinitionId(target);
        if (await StoredDefinitionNameAsync(s, definitionId, ct) is null) throw MissingDefinition(definitionId);
    }

    private static async Task DefinitionAsync(DataSession s, Record row, bool isCreate, Guid id, CancellationToken ct)
    {
        if (!isCreate && !row.Contains(SchemaName))
        {
            await SecretDefinitionAsync(s, row, id, ct);
            return;
        }
        var name = row.SdkValue<string>(SchemaName);
        if (isCreate)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw XrmdFaultException.InvalidArgument($"An environment variable definition needs a {SchemaName}.");
            // The key lock compares names ignoring case, as the read does.
            await s.KeyLockAsync(Definition, name, ct);
            await using var cmd = s.Command(s.Dialect.Limit($"""
                SELECT {s.Quote(SchemaName)} FROM {s.DataTable(Definition)}{s.Dialect.LockHint(RowLock.UpdateRange)}
                WHERE LOWER({s.Quote(SchemaName)}) = LOWER(@_name) AND {s.Quote(Definition + "id")} <> @_id
                """, "1") + s.Dialect.LockClause(RowLock.UpdateRange));
            cmd.AddParameter("@_name", DbType.String, name, 100);
            cmd.AddParameter("@_id", DbType.Guid, id);
            if (await cmd.ExecuteScalarAsync(ct) is string existing)
                throw XrmdFaultException.InvalidArgument(
                    $"An environment variable definition named '{existing}' already exists, so '{name}' cannot be created: schema names are compared without regard to case.");
            await SecretDefinitionAsync(s, row, id, ct);
            return;
        }

        var stored = await StoredDefinitionNameAsync(s, id, ct);
        if (stored is not null && !string.Equals(stored, name, StringComparison.Ordinal))
            throw XrmdFaultException.InvalidArgument(
                $"The {SchemaName} of the environment variable definition '{stored}' cannot change once it is created.");
        await SecretDefinitionAsync(s, row, id, ct);
    }

    /// <summary>
    /// X.18, on the final row of a definition: a Secret (either store) has no default value (T-Default), and a definition that has a
    /// value row keeps its type's secret-ness and its secret store (T-Change; an Update that sets the stored values is no change).
    /// An Update that touches none of <c>type</c>, <c>secretstore</c> and <c>defaultvalue</c> is not checked.
    /// </summary>
    private static async Task SecretDefinitionAsync(DataSession s, Record row, Guid id, CancellationToken ct)
    {
        var typeGiven = row.Contains(EnvironmentVariableSchema.Type);
        var storeGiven = row.Contains(SecretStore);
        var defaultGiven = row.Contains(DefaultValue);
        if (!typeGiven && !storeGiven && !defaultGiven) return;

        // The stored row (Create: none yet), locked like the other reads of the rules.
        string? name = null, storedDefault = null;
        int? storedType = null, storedStore = null;
        var found = false;
        await using (var cmd = s.Command($"""
                         SELECT {s.Quote(SchemaName)}, {s.Quote(EnvironmentVariableSchema.Type)}, {s.Quote(SecretStore)}, {s.Quote(DefaultValue)}
                         FROM {s.DataTable(Definition)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(Definition + "id")} = @_id{s.Dialect.LockClause(RowLock.UpdateRange)}
                         """))
        {
            cmd.AddParameter("@_id", DbType.Guid, id);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (found = await rd.ReadAsync(ct))
            {
                name = rd.IsDBNull(0) ? null : rd.GetString(0);
                storedType = rd.IsDBNull(1) ? null : Convert.ToInt32(rd.GetValue(1));
                storedStore = rd.IsDBNull(2) ? null : Convert.ToInt32(rd.GetValue(2));
                storedDefault = rd.IsDBNull(3) ? null : rd.GetString(3);
            }
        }
        name = row.Contains(SchemaName) ? row.SdkValue<string>(SchemaName) ?? name : name;

        var type = typeGiven ? ChoiceOf(row[EnvironmentVariableSchema.Type]) : storedType;
        var store = storeGiven ? ChoiceOf(row[SecretStore]) : storedStore;
        var defaultValue = defaultGiven ? row.SdkValue<string>(DefaultValue) : storedDefault;
        var isSecret = type == (int)VariableType.Secret;
        if (isSecret && !string.IsNullOrEmpty(defaultValue))
            throw XrmdFaultException.InvalidArgument($"Environment variable '{name}' is a secret: a secret cannot have a default value.");

        if (!found) return; // Create: no value row can exist yet
        var changed = (storedType == (int)VariableType.Secret) != isSecret || (storedStore ?? 0) != (store ?? 0);
        if ((typeGiven || storeGiven) && changed && await HasValueRowAsync(s, id, ct))
            throw XrmdFaultException.InvalidArgument($"Environment variable '{name}' has a value: remove the value before changing its type or secret store.");
    }

    private static async Task<bool> HasValueRowAsync(DataSession s, Guid definitionId, CancellationToken ct)
    {
        await using var cmd = s.Command($"SELECT COUNT(*) FROM {s.DataTable(Value)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(DefinitionLookup)} = @_definition");
        cmd.AddParameter("@_definition", DbType.Guid, definitionId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    private static int? ChoiceOf(object? value) => value switch
    {
        ChoiceValue c => c.Value,
        null => null,
        _ => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static async Task ValueAsync(DataSession s, Record row, bool isCreate, Guid id, CancellationToken ct)
    {
        if (!isCreate && !row.Contains(DefinitionLookup))
        {
            // X.18: a plain value written to a row that already belongs to a store-1 Secret definition.
            if (row.SdkValue<string>(ValueColumn) is not null) await DemandNoPlainValueAsync(s, id, ct);
            return;
        }
        var definitionId = DefinitionId(row);
        var name = await StoredDefinitionNameAsync(s, definitionId, ct) ?? throw MissingDefinition(definitionId);

        await s.KeyLockAsync(Value, definitionId, ct);
        await using (var cmd = s.Command($"""
                         SELECT COUNT(*) FROM {s.DataTable(Value)}{s.Dialect.LockHint(RowLock.UpdateRange)}
                         WHERE {s.Quote(DefinitionLookup)} = @_definition AND {s.Quote(Value + "id")} <> @_id
                         """))
        {
            cmd.AddParameter("@_definition", DbType.Guid, definitionId);
            cmd.AddParameter("@_id", DbType.Guid, id);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) > 0)
                throw XrmdFaultException.InvalidArgument(
                    $"The environment variable '{name}' already has a value: change that value row instead of adding another (one value per definition).");
        }

        // X.18: after the strip of the core write, a non-null value of a store-1 Secret is a bypass (T-Bypass). That covers a Create,
        // an Update that writes the value, and one that re-points a row holding a plain value to such a definition.
        if (await DefinitionKindAsync(s, definitionId, ct) is { IsSecret: true, Store: 1 })
        {
            var plain = row.Contains(ValueColumn) ? row.SdkValue<string>(ValueColumn) is not null : !isCreate && await StoredValueIsPlainAsync(s, id, ct);
            if (plain) throw Bypass(name);
        }

        if (isCreate && string.IsNullOrEmpty(row.SdkValue<string>(SchemaName))) row[SchemaName] = name;
    }

    /// <summary>X.18: T-Bypass when the stored value row (or the definition it is given) makes a plain <c>value</c> a secret's.</summary>
    private static async Task DemandNoPlainValueAsync(DataSession s, Guid valueId, CancellationToken ct)
    {
        Guid? definitionId;
        {
            await using var cmd = s.Command($"SELECT {s.Quote(DefinitionLookup)} FROM {s.DataTable(Value)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(Value + "id")} = @_id{s.Dialect.LockClause(RowLock.UpdateRange)}");
            cmd.AddParameter("@_id", DbType.Guid, valueId);
            definitionId = await cmd.ExecuteScalarAsync(ct) as Guid?;
        }
        if (definitionId is { } d && await DefinitionKindAsync(s, d, ct) is { IsSecret: true, Store: 1 } kind)
            throw Bypass(kind.Name);
    }

    private static async Task<bool> StoredValueIsPlainAsync(DataSession s, Guid valueId, CancellationToken ct)
    {
        await using var cmd = s.Command($"SELECT {s.Quote(ValueColumn)} FROM {s.DataTable(Value)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(Value + "id")} = @_id{s.Dialect.LockClause(RowLock.UpdateRange)}");
        cmd.AddParameter("@_id", DbType.Guid, valueId);
        return await cmd.ExecuteScalarAsync(ct) is string;
    }

    private static XrmdFaultException Bypass(string name) => XrmdFaultException.InvalidArgument(
        $"The value of the secret environment variable '{name}' can only be written by a Create, Update or Upsert of environmentvariablevalue.");

    /// <summary>
    /// X.18: the name, whether the type is Secret, and the secret store (null when unset, which is Key Vault) of a definition, read
    /// with the same lock as <see cref="StoredDefinitionNameAsync"/>; null when the definition does not exist.
    /// </summary>
    public static async Task<(string Name, bool IsSecret, int? Store)?> DefinitionKindAsync(DataSession s, Guid definitionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command(
            $"SELECT {s.Quote(SchemaName)}, {s.Quote(EnvironmentVariableSchema.Type)}, {s.Quote(SecretStore)} FROM {s.DataTable(Definition)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(Definition + "id")} = @_id{s.Dialect.LockClause(RowLock.UpdateRange)}");
        cmd.AddParameter("@_id", DbType.Guid, definitionId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return (rd.IsDBNull(0) ? "" : rd.GetString(0),
            !rd.IsDBNull(1) && Convert.ToInt32(rd.GetValue(1)) == (int)VariableType.Secret,
            rd.IsDBNull(2) ? null : Convert.ToInt32(rd.GetValue(2)));
    }

    /// <summary>The definition a value row names; 400 when it names none.</summary>
    private static Guid DefinitionId(Record row) =>
        DuplicateRuleRules.IdOf(row.Contains(DefinitionLookup) ? row[DefinitionLookup] : null) is { } id && id != Guid.Empty
            ? id
            : throw XrmdFaultException.InvalidArgument($"An environment variable value needs {DefinitionLookup}, the definition it gives a value to.");

    private static XrmdFaultException MissingDefinition(Guid id) =>
        XrmdFaultException.InvalidArgument($"The environment variable definition {id} named by {DefinitionLookup} does not exist.");

    /// <summary>The stored <c>schemaname</c> of a definition (read with UPDLOCK, HOLDLOCK); null when it does not exist.</summary>
    private static async Task<string?> StoredDefinitionNameAsync(DataSession s, Guid id, CancellationToken ct)
    {
        await using var cmd = s.Command(
            $"SELECT {s.Quote(SchemaName)} FROM {s.DataTable(Definition)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(Definition + "id")} = @_id{s.Dialect.LockClause(RowLock.UpdateRange)}");
        cmd.AddParameter("@_id", DbType.Guid, id);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }
}
