using Xrmd.Model.Metadata;

namespace Xrmd.Metadata;

/// <summary>The logical names of the tables a relationship joins, read on the model (S.2i2a, Decision 5).</summary>
public static class RelationshipTables
{
    /// <summary>
    /// The referenced and the referencing table of a one-to-many, the two tables of a many-to-many, in that order; null and empty
    /// names dropped, distinct (ordinal); empty for null or another kind.
    /// </summary>
    public static IReadOnlyList<string> Of(RelationshipDefinition? relationship) =>
        (relationship switch
        {
            OneToManyRelationship oneToMany => new[] { oneToMany.ReferencedEntity, oneToMany.ReferencingEntity },
            ManyToManyRelationship manyToMany => [manyToMany.Entity1LogicalName, manyToMany.Entity2LogicalName],
            _ => [],
        }).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary><see cref="Of(RelationshipDefinition?)"/> of a stored relationship definition.</summary>
    public static IReadOnlyList<string> Of(string json) => Of(MetadataJson.DeserializeRelationship(json));
}
