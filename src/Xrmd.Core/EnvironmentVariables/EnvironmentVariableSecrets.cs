using System.Data;
using System.Globalization;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Core.Secrets;
using Xrmd.Metadata;
using Xrmd.Model.Records;
using Xrmd.Pipeline.EnvironmentVariables;
using Xrmd.Security;

namespace Xrmd.Core.EnvironmentVariables;

/// <summary>
/// X.18: the encrypted values of the environment variables of type Secret. A secret value has no data column: it is protected with
/// the installation key (<see cref="SecretProtector"/>, purpose <see cref="Purpose"/>, the organization id in its "D" form) and kept in
/// <c>meta.environmentvariable_secret</c>, one row per <c>environmentvariablevalue</c> record, which no read path reaches. Only the
/// server reads a value back (<see cref="ReadAsync"/>); a value that cannot be decrypted fails with a message that never carries the
/// key, its id or the stored text.
/// </summary>
public static class EnvironmentVariableSecrets
{
    private const string SecretTable = "meta.environmentvariable_secret";

    /// <summary>The purpose of the secret protector (part of the associated data of every stored value).</summary>
    public const string Purpose = "envvar-secret";

    /// <summary>The upper bound of a secret value, in characters (the column's MaxLength lowers it, see
    /// <see cref="PendingEnvironmentVariableSecrets.EffectiveMaxLength"/>).</summary>
    public const int MaxLength = PendingEnvironmentVariableSecrets.MaxLength;

    /// <summary>
    /// Protects <paramref name="plaintext"/> and keeps it for the value record in <paramref name="s"/>'s transaction (update, else
    /// insert, under the record's key lock).
    /// </summary>
    public static async Task StoreAsync(DataSession s, SecretProtector protector, Guid organizationId, Guid valueId, string plaintext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(plaintext);
        var protectedValue = protector.Protect(Purpose, Organization(organizationId), plaintext);
        var now = DateTime.UtcNow;
        await s.KeyLockAsync(SecretTable, valueId, ct);
        await using (var update = s.Command($"UPDATE {SecretTable} SET protectedvalue = @value, modifiedon = @on WHERE environmentvariablevalueid = @id"))
        {
            update.AddParameter("@id", DbType.Guid, valueId);
            update.AddParameter("@value", DbType.String, protectedValue);
            update.AddParameter("@on", DbType.DateTime2, now);
            if (await update.ExecuteNonQueryAsync(ct) > 0) return;
        }
        await using var insert = s.Command($"INSERT INTO {SecretTable} (environmentvariablevalueid, protectedvalue, modifiedon) VALUES (@id, @value, @on)");
        insert.AddParameter("@id", DbType.Guid, valueId);
        insert.AddParameter("@value", DbType.String, protectedValue);
        insert.AddParameter("@on", DbType.DateTime2, now);
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The protector a claimed secret (<see cref="PendingEnvironmentVariableSecrets.Claim"/>) is stored with: T-NoKey (400) when the
    /// installation has no secrets key, before anything of the write happens.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument (T-NoKey).</exception>
    public static SecretProtector DemandProtector(SecretProtector? protector, PendingEnvironmentVariableSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return protector ?? throw XrmdFaultException.InvalidArgument(
            $"Environment variable '{secret.Name}' is a secret, and this installation has no secrets key (XRMD_SECRETS_KEY). Run 'xrmd server upgrade' to create it.");
    }

    /// <summary>
    /// The end of the core Create or Update of the value record <paramref name="valueId"/> (after its INSERT or UPDATE, in its
    /// transaction): a claimed secret is stored (<see cref="StoreAsync"/>); without one, an Update that points the row at another
    /// definition than <paramref name="previousDefinitionId"/> removes the row's stored secret: it belonged to the definition the row
    /// left (no read would reach it, or the new definition would answer with it), and the new definition's secret is set again.
    /// </summary>
    /// <param name="row">The row the core wrote (its lookup tells whether the Update re-pointed it).</param>
    /// <param name="previousDefinitionId">The row's definition before the Update (<see cref="StoredDefinitionAsync"/>, read before
    /// the UPDATE); ignored on Create.</param>
    public static async Task AfterWriteAsync(DataSession s, SecretProtector? protector, Guid valueId, Record row,
        PendingEnvironmentVariableSecret? secret, bool isCreate, Guid? previousDefinitionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(row);
        if (secret is not null)
        {
            await StoreAsync(s, DemandProtector(protector, secret), await OrganizationIdAsync(s, ct), valueId, secret.Value, ct);
            return;
        }
        if (isCreate || !row.Contains(EnvironmentVariableSchema.DefinitionLookup)) return;
        if (DuplicateRuleRules.IdOf(row[EnvironmentVariableSchema.DefinitionLookup]) is { } definitionId
            && definitionId == previousDefinitionId
            && await EnvironmentVariableRules.DefinitionKindAsync(s, definitionId, ct) is { IsSecret: true, Store: 1 })
            return;
        await DeleteAsync(s, valueId, ct);
    }

    /// <summary>
    /// The Create of a value record that claimed no secret: when its definition is a Secret of store 1, T-Blank (400), since the row
    /// would hold no value. Called after <see cref="EnvironmentVariableRules.ApplyRowAsync"/>, which refuses a missing definition and a
    /// plain value (T-Bypass) first.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 InvalidArgument (T-Blank).</exception>
    public static async Task DemandSecretOnCreateAsync(DataSession s, Record row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(row);
        if (DuplicateRuleRules.IdOf(row.Contains(EnvironmentVariableSchema.DefinitionLookup) ? row[EnvironmentVariableSchema.DefinitionLookup] : null) is { } definitionId
            && await EnvironmentVariableRules.DefinitionKindAsync(s, definitionId, ct) is { IsSecret: true, Store: 1 } kind)
            throw XrmdFaultException.InvalidArgument($"The value of the secret environment variable '{kind.Name}' cannot be empty.");
    }

    /// <summary>The definition the stored value record <paramref name="valueId"/> names (null when it has none or does not exist).</summary>
    public static async Task<Guid?> StoredDefinitionAsync(DataSession s, Guid valueId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command(
            $"SELECT {s.Quote(EnvironmentVariableSchema.DefinitionLookup)} FROM {s.DataTable(EnvironmentVariableSchema.Value)} WHERE {s.Quote(EnvironmentVariableSchema.Value + "id")} = @_id");
        cmd.AddParameter("@_id", DbType.Guid, valueId);
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }

    /// <summary>
    /// The organization's id (the associated data of every stored value, as the Git credentials use it).
    /// </summary>
    /// <exception cref="InvalidOperationException">The organization has no row.</exception>
    public static async Task<Guid> OrganizationIdAsync(DataSession s, CancellationToken ct)
    {
        await using var cmd = s.Command(s.Dialect.Limit($"SELECT organizationid FROM {s.DataTable("organization")}", "1"));
        return await cmd.ExecuteScalarAsync(ct) is Guid id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("The organization has no row (data.organization is empty): a secret cannot be protected.");
    }

    /// <summary>
    /// The plain secret of the value record, or null when it has none. For server use only. Fails with T-Decrypt (500) when there is
    /// no key (<paramref name="protector"/> null) or the stored value cannot be decrypted with it; <paramref name="schemaName"/>
    /// names the variable in the message.
    /// </summary>
    public static async Task<string?> ReadAsync(DataSession s, SecretProtector? protector, Guid organizationId, Guid valueId,
        string schemaName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command($"SELECT protectedvalue FROM {SecretTable} WHERE environmentvariablevalueid = @id");
        cmd.AddParameter("@id", DbType.Guid, valueId);
        if (await cmd.ExecuteScalarAsync(ct) is not string stored) return null;
        try
        {
            if (protector is null) throw new SecretProtectionException("No secrets key is configured.");
            return protector.Unprotect(Purpose, Organization(organizationId), stored);
        }
        catch (SecretProtectionException)
        {
            throw new XrmdFaultException(ErrorCodes.Unexpected,
                $"The secret of environment variable '{schemaName}' cannot be decrypted (key changed?): set it again.", 500);
        }
    }

    /// <summary>
    /// X.18: the definition whose <c>schemaname</c> is <paramref name="name"/>, compared without regard to case as the rules compare it
    /// (its id, its stored schema name, whether its type is Secret and its secret store, null when unset), with the id of its value row
    /// (null when it has none); null when no definition has that name.
    /// </summary>
    public static async Task<(Guid DefinitionId, string Name, bool IsSecret, int? Store, Guid? ValueId)?> FindByNameAsync(DataSession s,
        string name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(name);
        // schemaname is at most 100 characters: a longer name matches nothing (the parameter below would truncate it to another name).
        if (name.Length > 100) return null;
        Guid definitionId;
        string schemaName;
        bool isSecret;
        int? store;
        await using (var cmd = s.Command(s.Dialect.Limit($"""
                         SELECT {s.Quote(EnvironmentVariableSchema.Definition + "id")}, {s.Quote(EnvironmentVariableSchema.SchemaName)},
                             {s.Quote(EnvironmentVariableSchema.Type)}, {s.Quote(EnvironmentVariableSchema.SecretStore)}
                         FROM {s.DataTable(EnvironmentVariableSchema.Definition)}
                         WHERE LOWER({s.Quote(EnvironmentVariableSchema.SchemaName)}) = LOWER(@_name)
                         """, "1")))
        {
            cmd.AddParameter("@_name", DbType.String, name, 100);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return null;
            definitionId = rd.GetGuid(0);
            schemaName = rd.IsDBNull(1) ? name : rd.GetString(1);
            isSecret = !rd.IsDBNull(2) && Convert.ToInt32(rd.GetValue(2), CultureInfo.InvariantCulture) == (int)VariableType.Secret;
            store = rd.IsDBNull(3) ? null : Convert.ToInt32(rd.GetValue(3), CultureInfo.InvariantCulture);
        }
        await using var value = s.Command(s.Dialect.Limit(
            $"SELECT {s.Quote(EnvironmentVariableSchema.Value + "id")} FROM {s.DataTable(EnvironmentVariableSchema.Value)} WHERE {s.Quote(EnvironmentVariableSchema.DefinitionLookup)} = @_definition",
            "1"));
        value.AddParameter("@_definition", DbType.Guid, definitionId);
        return (definitionId, schemaName, isSecret, store, await value.ExecuteScalarAsync(ct) as Guid?);
    }

    /// <summary>Removes the secret of a deleted value record (in the Delete's transaction).</summary>
    public static async Task DeleteAsync(DataSession s, Guid valueId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command($"DELETE FROM {SecretTable} WHERE environmentvariablevalueid = @id");
        cmd.AddParameter("@id", DbType.Guid, valueId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>How many secrets are stored (for the doctor, which warns when there are some and no key).</summary>
    public static async Task<int> CountAsync(DataSession s, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command($"SELECT COUNT(*) FROM {SecretTable}");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The schema names of the definitions of the value records <paramref name="valueIds"/> (for the doctor); the id itself, in
    /// the "D" format, stands for a stored secret whose value record no longer exists.
    /// </summary>
    public static async Task<IReadOnlyList<string>> SchemaNamesAsync(DataSession s, IEnumerable<Guid> valueIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        var names = new List<string>();
        foreach (var id in valueIds)
        {
            await using var cmd = s.Command($"""
                SELECT d.{s.Quote(EnvironmentVariableSchema.SchemaName)}
                FROM {s.DataTable(EnvironmentVariableSchema.Value)} v
                JOIN {s.DataTable(EnvironmentVariableSchema.Definition)} d ON d.{s.Quote(EnvironmentVariableSchema.Definition + "id")} = v.{s.Quote(EnvironmentVariableSchema.DefinitionLookup)}
                WHERE v.{s.Quote(EnvironmentVariableSchema.Value + "id")} = @id
                """);
            cmd.AddParameter("@id", DbType.Guid, id);
            names.Add(await cmd.ExecuteScalarAsync(ct) as string ?? id.ToString("D", CultureInfo.InvariantCulture));
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>
    /// The schema names of the Secret definitions of store 1 whose value row still holds text in its <c>value</c> column (written
    /// before X.18 encrypted secrets; for the doctor), sorted. The text itself is never read.
    /// </summary>
    public static async Task<IReadOnlyList<string>> PlainValueNamesAsync(DataSession s, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        await using var cmd = s.Command($"""
            SELECT d.{s.Quote(EnvironmentVariableSchema.SchemaName)}
            FROM {s.DataTable(EnvironmentVariableSchema.Value)} v
            JOIN {s.DataTable(EnvironmentVariableSchema.Definition)} d ON d.{s.Quote(EnvironmentVariableSchema.Definition + "id")} = v.{s.Quote(EnvironmentVariableSchema.DefinitionLookup)}
            WHERE d.{s.Quote(EnvironmentVariableSchema.Type)} = @_secret AND d.{s.Quote(EnvironmentVariableSchema.SecretStore)} = 1
                AND v.{s.Quote(EnvironmentVariableSchema.ValueColumn)} IS NOT NULL
            """);
        cmd.AddParameter("@_secret", DbType.Int32, (int)VariableType.Secret);
        var names = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(0)) names.Add(reader.GetString(0));
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>The ids of the value records whose stored secret the <paramref name="protector"/> cannot decrypt (for the doctor).</summary>
    public static async Task<IReadOnlyList<Guid>> UndecryptableAsync(DataSession s, SecretProtector protector, Guid organizationId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(protector);
        var rows = new List<(Guid Id, string Stored)>();
        await using (var cmd = s.Command($"SELECT environmentvariablevalueid, protectedvalue FROM {SecretTable}"))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetGuid(0), reader.GetString(1)));
        var organization = Organization(organizationId);
        var broken = new List<Guid>();
        foreach (var (id, stored) in rows)
        {
            try { protector.Unprotect(Purpose, organization, stored); }
            catch (SecretProtectionException) { broken.Add(id); }
        }
        return broken;
    }

    private static string Organization(Guid organizationId) => organizationId.ToString("D", CultureInfo.InvariantCulture);
}
