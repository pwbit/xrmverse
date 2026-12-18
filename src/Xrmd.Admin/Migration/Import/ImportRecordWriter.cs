using System.Data;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Migration.Records;
using Xrmd.Model.Records;

namespace Xrmd.Admin.Migration.Import;

/// <summary>
/// Creates the records of one sub-chunk through the core, in the sub-chunk's transaction (plan M4a): a record that already exists
/// is skipped (a resume), lookups are written, deferred or nulled as <see cref="ImportRecordBuilder"/> says, and the deferred and
/// nulled ones go to the ledger with the record. A column the target lacks is reported once per table and column.
/// </summary>
public sealed class ImportRecordWriter(CoreOperations core, Caller caller, MigrationLedger ledger, ImportRecordBuilder builder, int phase,
    IMetadataStore metadata)
{
    /// <summary>
    /// Tables whose rows the organization makes itself for each new row of another table (a user's settings): an exported row that
    /// already exists updates it, rather than being skipped.
    /// </summary>
    public static readonly IReadOnlySet<string> UpdatedWhenPresent = new HashSet<string>(StringComparer.Ordinal) { "usersettings" };

    private readonly HashSet<(string Table, string Column)> _missingReported = [];

    public ImportRecordBuilder Builder => builder;

    /// <summary>
    /// Writes <paramref name="rows"/> of <paramref name="table"/> in <paramref name="s"/>; <paramref name="adjust"/> changes the model
    /// record of a record before it is created (null: create nothing for that record).
    /// </summary>
    /// <remarks>
    /// (S.2h2b1, Decision 3) The model Create and Update: the bodies the SDK twins ran after copying the entity. The record is
    /// validated in place, as the twins' validation removed values from the caller's entity, so the party lists read after the
    /// write are the ones written.
    /// </remarks>
    public async Task WriteAsync(DataSession s, string table, IReadOnlyList<MigrationRecord> rows,
        Func<DataSession, MigrationRecord, Record, Task<Record?>>? adjust, CancellationToken ct)
    {
        builder.Reset();
        await builder.LoadAsync(s, table, rows, ct);
        foreach (var record in rows)
        {
            ct.ThrowIfCancellationRequested();
            var id = builder.Map(record.Id);
            var present = builder.Exists(table, id);
            if (present && !UpdatedWhenPresent.Contains(table)) continue;
            var built = builder.Build(table, record);
            foreach (var column in built.Missing)
                if (_missingReported.Add((table, column)))
                    await ledger.IssueAsync(new MigrationIssue(phase, MigrationIssue.Warning, "column-missing", table, null, column,
                        $"The column '{column}' of '{table}' does not exist in the organization: its values are not imported."), ct);
            var entity = adjust is null ? built.Record : await adjust(s, record, built.Record);
            if (entity is null) continue;
            if (present) await core.UpdateRecordAsync(s, caller, entity, ct);
            else await core.CreateRecordAsync(s, caller, entity, ct);
            await KeepStateAsync(s, table, record, id, ct);
            builder.Written(table, id);
            foreach (var d in built.Deferred)
                await ledger.DeferAsync(s, table, id, d.Column, d.RefTable, d.RefId, ModifiedOn(record), ct);
            foreach (var n in built.Nulled)
                await ledger.IssueAsync(entity.GetValue<object>(n.Column) is RecordCollection
                    ? new MigrationIssue(phase, MigrationIssue.Warning, "party-dropped", table, id, n.Column,
                        $"A party of '{n.Column}' is {n.RefTable} {n.RefId}, which is not in the organization: the party is left out.")
                    : new MigrationIssue(phase, MigrationIssue.Warning, "lookup-nulled", table, id, n.Column,
                        $"The column '{n.Column}' referenced {n.RefTable} {n.RefId}, which is not in the package: it is left empty."), s, ct);
        }
    }

    /// <summary>
    /// The exported <c>statecode</c> and <c>statuscode</c>, written as they are (spec §7.5): the create applies the defaults of a new
    /// row (an activity starts open), so the row gets them afterwards, in the same transaction.
    /// </summary>
    private async Task KeepStateAsync(DataSession s, string table, MigrationRecord record, Guid id, CancellationToken ct)
    {
        // (S.2h2b1, Decision 3) The model table.
        if (metadata.GetTable(table) is not { } m) return;
        var columns = new[] { "statecode", "statuscode" }
            .Where(c => record.Values.GetValueOrDefault(c) is OptionValue && m.Attributes?.Any(a => a.LogicalName == c) == true).ToList();
        if (columns.Count == 0) return;
        await using var cmd = s.Command($"UPDATE {s.DataTable(m.LogicalName!)} SET " +
            string.Join(", ", columns.Select(c => $"{s.Quote(c)} = @{c}")) + $" WHERE {s.Quote(SystemAttributes.PrimaryIdName(m))} = @id");
        foreach (var c in columns) cmd.AddParameter("@" + c, DbType.Int32, ((OptionValue)record.Values[c]).Value);
        cmd.AddParameter("@id", DbType.Guid, id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Sets on <paramref name="record"/> the <c>modifiedon</c> and <c>modifiedby</c> its row has now (the exported ones, written by the
    /// records phase), unless it already carries them: an update of a later phase keeps them, since the migration scope keeps what
    /// the record carries and otherwise stamps the importing user and the current time.
    /// </summary>
    /// <remarks>(S.2h2b1, Decision 3) On a model record: a UTC <see cref="DateTime"/> and a <see cref="RecordReference"/>, as on the SDK.</remarks>
    public static async Task KeepModifiedAsync(DataSession s, IMetadataStore metadata, Record record, CancellationToken ct)
    {
        if (metadata.GetTable(record.LogicalName) is not { } m) return;
        var columns = new[] { "modifiedon", "modifiedby" }
            .Where(c => !record.Contains(c) && m.Attributes?.Any(a => a.LogicalName == c) == true).ToList();
        if (columns.Count == 0) return;
        await using var cmd = s.Command($"SELECT {string.Join(", ", columns.Select(s.Quote))} FROM {s.DataTable(m.LogicalName!)} WHERE {s.Quote(SystemAttributes.PrimaryIdName(m))} = @id");
        cmd.AddParameter("@id", DbType.Guid, record.Id);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return;
        for (var i = 0; i < columns.Count; i++)
        {
            if (rd.IsDBNull(i)) continue;
            record[columns[i]] = columns[i] == "modifiedon" ? DateTime.SpecifyKind(rd.GetDateTime(i), DateTimeKind.Utc)
                : new RecordReference { LogicalName = "systemuser", Id = rd.GetGuid(i) };
        }
    }

    /// <summary>The record's exported <c>modifiedon</c>, which the deferred update keeps.</summary>
    public static DateTime? ModifiedOn(MigrationRecord record) =>
        record.Values.GetValueOrDefault("modifiedon") is DateTimeValue d ? d.Utc : null;
}
