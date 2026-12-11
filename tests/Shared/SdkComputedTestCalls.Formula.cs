using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Metadata.Computed;
using Xrmd.Workflows.Formula;

namespace Xrmd.Tests.Shared;

/// <summary>
/// The member of <see cref="SdkComputedTestCalls"/> that calls an internal translator (S.2h1a, Decision 9): linked only into the test
/// projects that see the internals of <c>Xrmd.Workflows</c>.
/// </summary>
internal static partial class SdkComputedTestCalls
{
    /// <summary><see cref="FormulaTranslator.Translate"/> with SDK metadata (S.2h1a, Decision 9).</summary>
    public static ComputedDefinition TranslateFormula(EntityMetadata entity, AttributeMetadata attribute, string formula,
        Func<string, EntityMetadata?> entities, Func<EntityMetadata, AttributeMetadata, ComputedDefinition> chained, FormulaCache? cache = null)
    {
        var models = Arguments(entity, attribute, entities);
        ArgumentNullException.ThrowIfNull(chained);
        return FormulaTranslator.Translate(models.Entity, models.Attribute, formula, models.Find,
            (table, column) => chained(models.SdkTable(table), models.SdkColumn(table, column)), cache);
    }
}
