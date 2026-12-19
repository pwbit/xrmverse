using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Abstractions;
using Xrmd.Metadata.Sdk;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata.Computed;

/// <summary>
/// The SDK twins of <see cref="ComputedColumnRules"/> that change their argument in place (S.2b2; removed with the SDK view, S.2i):
/// <see cref="ApplyMask(EntityMetadata, AttributeMetadata, Func{string, EntityMetadata?}, IComputedColumns?)"/>,
/// <see cref="WithoutMask(AttributeMetadata)"/> and <see cref="SetFormula(AttributeMetadata, string?)"/> keep their SDK bodies, and so
/// do the plain reads they use (<see cref="IsComputed(AttributeMetadata?)"/>, <see cref="MaskOf(AttributeMetadata)"/>). Only the
/// translation <c>ApplyMask</c> asks for is made on a fresh model (S.2h1a, Decision 2), and the test-only <c>ValidateDefinition</c>
/// copies the rules' changes back into its argument. They set SDK properties the SDK exposes read-only, so they stay here and move with
/// the SDK view (S.2i3); the twins with test callers only are copies in the tests (S.2i1, Decision 5).
/// </summary>
public static partial class ComputedColumnRules
{
    /// <summary>The SDK twin of <see cref="IsComputed(ColumnDefinition?)"/>.</summary>
    public static bool IsComputed(AttributeMetadata? a) => a?.SourceType is Calculated or Formula;

    /// <summary>
    /// The SDK twin of <see cref="ValidateDefinition(TableDefinition, ColumnDefinition, ColumnDefinition?, Func{string, TableDefinition?}, IComputedColumns?, IRollupColumns?, Func{string, OneToManyRelationship?}?, int, int)"/>:
    /// the changes the rules make to the column are copied back into <paramref name="a"/>.
    /// </summary>
    /// <remarks>
    /// Test only (internal; ruling on the Task 4 review). Unlike the other mutating twins, which keep their SDK bodies and change
    /// the caller's objects in place, this one validates a fresh model copy (<see cref="SdkTwin.FreshModel"/>) and copies the
    /// resulting column properties back into <paramref name="a"/> by reflection (<see cref="SdkTwin.CopyInto(AttributeMetadata, ColumnDefinition)"/>).
    /// It is not reference-preserving: a nested object of <paramref name="a"/> (its option set, labels, formula definition) is
    /// replaced by a new instance, not changed in place.
    /// </remarks>
    /// <exception cref="XrmdValidationException">The definition is refused.</exception>
    internal static void ValidateDefinition(EntityMetadata entity, AttributeMetadata a, AttributeMetadata? current,
        Func<string, EntityMetadata?> entities, IComputedColumns? computed, IRollupColumns? rollups = null,
        Func<string, OneToManyRelationshipMetadata?>? relationships = null, int otherRollupsOnTable = 0, int otherRollupsInOrg = 0)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(entities);
        var (table, column) = SdkTwin.FreshModel(entity, a);
        ValidateDefinition(table, column, SdkTwin.ModelOrNull(current), SdkTwin.Memo(entities, (entity, table)), computed, rollups,
            relationships is null ? null : SdkTwin.Model(relationships), otherRollupsOnTable, otherRollupsInOrg);
        SdkTwin.CopyInto(a, column);
    }

    /// <summary>The SDK twin of <see cref="ApplyMask(TableDefinition, ColumnDefinition, Func{string, TableDefinition?}, IComputedColumns?)"/>.</summary>
    /// <remarks>
    /// The translator gets a fresh model of <paramref name="entity"/> and <paramref name="a"/>, and of each table
    /// <paramref name="entities"/> finds, once per call; the mask is written into <paramref name="a"/> (S.2h1a, Decision 2).
    /// </remarks>
    public static void ApplyMask(EntityMetadata entity, AttributeMetadata a, Func<string, EntityMetadata?> entities, IComputedColumns? computed)
    {
        if (a.GetType().GetProperty("SourceTypeMask") is null) return;
        if (!IsComputed(a)) { SetMask(a, 0); return; }
        try
        {
            if (computed is null)
            {
                SetMask(a, null);
                return;
            }
            var (table, column) = SdkTwin.FreshModel(entity, a);
            SetMask(a, computed.Translate(table, column, SdkTwin.Memo(entities, (entity, table))).SourceTypeMask);
        }
        catch (XrmdValidationException)
        {
            SetMask(a, null);
        }
    }

    /// <summary>The SDK twin of <see cref="WithoutMask(ColumnDefinition)"/>.</summary>
    public static AttributeMetadata WithoutMask(AttributeMetadata a)
    {
        if (MaskOf(a) is null) return a;
        var copy = MetadataSerializer.Clone(a);
        SetMask(copy, null);
        return copy;
    }

    private static void SetMask(AttributeMetadata a, int? mask) => SdkProperty.Set(a, "SourceTypeMask", mask);

    /// <summary>The SDK twin of <see cref="SetFormula(ColumnDefinition, string?)"/>.</summary>
    public static void SetFormula(AttributeMetadata a, string? formula) => SdkProperty.Set(a, "FormulaDefinition", formula);

    /// <summary>The SDK twin of <see cref="MaskOf(ColumnDefinition)"/>.</summary>
    public static int? MaskOf(AttributeMetadata a) => a.GetType().GetProperty("SourceTypeMask")?.GetValue(a) as int?;
}
