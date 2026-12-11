using System.Data;
using System.Runtime.CompilerServices;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;
using Xrmd.Security;
using static Xrmd.Metadata.EnvironmentVariableSchema;

namespace Xrmd.Pipeline.EnvironmentVariables;

/// <summary>A secret value taken out of a Target (<see cref="PendingEnvironmentVariableSecrets"/>), with its definition's schema name.</summary>
/// <param name="Name">The schema name of the definition, for the messages of the core write (T-NoKey).</param>
/// <param name="Value">The plaintext, exactly as sent (never trimmed).</param>
public sealed record PendingEnvironmentVariableSecret(string Name, string Value)
{
    /// <summary>Never the plaintext: a record's generated text would carry it into a log or an assertion message.</summary>
    public override string ToString() => $"secret of environment variable '{Name}'";
}

/// <summary>
/// X.18: the <c>value</c> of an <c>environmentvariablevalue</c> whose definition is a Secret kept by xrmverse (secret store 1), between
/// the end of stage 20 and the core operation. As the mail secrets (<see cref="Mail.PendingMailSecrets"/>, plan 4.1b), the value is taken
/// out of the request's Target itself, so that no later stage sees it: not a synchronous stage-40 step, not an asynchronous step (whose
/// context is persisted), not a webhook and not the audit. <see cref="StripRequestAsync"/> keeps it aside, keyed by the model Target;
/// the core operation <see cref="Claim"/>s it, encrypts it and stores it. Plug-ins of stage 10 and 20 see the Target as sent.
/// </summary>
/// <remarks>
/// Unlike a mail secret, whether <c>value</c> is a secret depends on the row's definition: the Target's lookup when it gives one, else
/// the stored row's lookup; both are read in the run's session (and transaction).
/// </remarks>
public static class PendingEnvironmentVariableSecrets
{
    /// <summary>
    /// The upper bound of a secret value, in characters: the effective maximum is the smaller of this and the MaxLength of the
    /// <c>value</c> column (<see cref="EffectiveMaxLength"/>), T-TooLong above it.
    /// </summary>
    public const int MaxLength = 4000;

    /// <summary>
    /// The longest secret a write may give: <see cref="MaxLength"/>, or the MaxLength of the <c>value</c> column of
    /// <paramref name="table"/> when smaller (as <see cref="Mail.PendingMailSecrets"/> bounds a mail secret), so that a value a
    /// stage-10 or stage-20 plug-in lengthened obeys the same limit as one sent by the caller.
    /// </summary>
    public static int EffectiveMaxLength(TableDefinition? table) =>
        Math.Min(MaxLength, table?.Attributes?.FirstOrDefault(a => a.LogicalName == ValueColumn) switch
        {
            MemoColumn memo => memo.MaxLength ?? MaxLength, // the seeded column (2000)
            TextColumn text => text.MaxLength ?? MaxLength,
            _ => MaxLength,
        });

    private static readonly ConditionalWeakTable<Record, PendingEnvironmentVariableSecret> Pending = [];

    private static readonly HashSet<string> WriteMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Create", "Update", "Upsert", "CreateMultiple", "UpdateMultiple", "UpsertMultiple",
    };

    /// <summary>
    /// <see cref="StripAsync"/> on every Target of a write message of <c>environmentvariablevalue</c>: the <c>Target</c> of Create, Update
    /// and Upsert and the <c>Targets</c> of the bulk messages (all rows at once, so that no row's secret waits in the context of the
    /// row before it). Any other request: nothing.
    /// </summary>
    /// <returns>True when a Target changed. A fault of a later row leaves the rows before it stripped.</returns>
    /// <exception cref="XrmdFaultException">400 (T-Blank, T-TooLong, a value that is not a string).</exception>
    /// <param name="maxLength">The longest secret (<see cref="EffectiveMaxLength"/>).</param>
    public static async Task<bool> StripRequestAsync(Request request, DataSession s, CancellationToken ct, int maxLength = MaxLength)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(s);
        if (request.Name is not { } message || !WriteMessages.Contains(message)) return false;
        var stripped = false;
        if (request.Parameters.TryGetValue("Target", out var target) && target is Record single) stripped |= await StripAsync(single, s, ct, maxLength);
        if (request.Parameters.TryGetValue("Targets", out var targets) && targets is RecordCollection rows)
            foreach (var row in rows.Records)
                if (row is not null) stripped |= await StripAsync(row, s, ct, maxLength); // a null row is BulkTargets' 400, not an exception here
        return stripped;
    }

    /// <summary>
    /// Takes <c>value</c> out of <paramref name="target"/> (in place) when the row's definition is a Secret of store 1, and keeps it for
    /// <see cref="Claim"/>. A Target of another table, without <c>value</c>, or whose definition is unknown or not such a Secret, is
    /// left as it is (the core's rules answer a missing definition).
    /// </summary>
    /// <returns>True when <c>value</c> was taken out.</returns>
    /// <exception cref="XrmdFaultException">400: a value that is not a string, empty or blank (T-Blank), longer than
    /// <paramref name="maxLength"/> (T-TooLong). The value is out of the Target before the refusal, and no message carries it.</exception>
    /// <param name="maxLength">The longest secret (<see cref="EffectiveMaxLength"/>; never more than <see cref="MaxLength"/>).</param>
    public static async Task<bool> StripAsync(Record target, DataSession s, CancellationToken ct, int maxLength = MaxLength)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(s);
        if (target.LogicalName != Value || !target.Attributes.TryGetValue(ValueColumn, out var raw)) return false;
        var definitionId = target.Attributes.TryGetValue(DefinitionLookup, out var lookup)
            ? DuplicateRuleRules.IdOf(lookup)
            : await StoredDefinitionAsync(s, target, ct);
        if (definitionId is not { } d || d == Guid.Empty
            || await EnvironmentVariableRules.DefinitionKindAsync(s, d, ct) is not { IsSecret: true, Store: 1 } kind)
            return false;

        target.Attributes.Remove(ValueColumn);
        if (raw is not (null or string))
            throw XrmdFaultException.InvalidArgument($"Attribute '{ValueColumn}' of entity '{Value}' must be a string.");
        var text = (string?)raw;
        if (string.IsNullOrWhiteSpace(text))
            throw XrmdFaultException.InvalidArgument($"The value of the secret environment variable '{kind.Name}' cannot be empty.");
        var max = Math.Min(maxLength, MaxLength);
        if (text.Length > max)
            throw XrmdFaultException.InvalidArgument(
                $"The value of the secret environment variable '{kind.Name}' is longer than {max} characters.");
        Pending.AddOrUpdate(target, new PendingEnvironmentVariableSecret(kind.Name, text));
        return true;
    }

    /// <summary>The secret <see cref="StripAsync"/> took out of <paramref name="target"/>, once; null when there is none.</summary>
    public static PendingEnvironmentVariableSecret? Claim(Record target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Pending.TryGetValue(target, out var taken)) return null;
        Pending.Remove(target);
        return taken;
    }

    /// <summary>
    /// Hands the secret <see cref="StripAsync"/> took out of <paramref name="source"/> (an Upsert's model Target) to
    /// <paramref name="copy"/> (the model Target of its inner Create or Update). The source keeps none.
    /// </summary>
    public static void Carry(Record source, Record copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (Claim(source) is { } taken) Pending.AddOrUpdate(copy, taken);
    }

    /// <summary>The definition of the stored row the Target names by its id (an Update or Upsert); null for a new row.</summary>
    private static async Task<Guid?> StoredDefinitionAsync(DataSession s, Record target, CancellationToken ct)
    {
        var id = target.Id != Guid.Empty ? target.Id
            : target.Attributes.TryGetValue(Value + "id", out var given) && given is Guid g ? g
            : Guid.Empty;
        if (id == Guid.Empty) return null;
        await using var cmd = s.Command(
            $"SELECT {s.Quote(DefinitionLookup)} FROM {s.DataTable(Value)}{s.Dialect.LockHint(RowLock.UpdateRange)} WHERE {s.Quote(Value + "id")} = @_id{s.Dialect.LockClause(RowLock.UpdateRange)}");
        cmd.AddParameter("@_id", DbType.Guid, id);
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }
}
