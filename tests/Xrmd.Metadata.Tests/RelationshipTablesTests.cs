using System.Text.Json;
using FluentAssertions;
using Xrmd.Model.Metadata;

namespace Xrmd.Metadata.Tests;

/// <summary>The tables a relationship joins, read on the model (S.2i2a, Decision 5).</summary>
public class RelationshipTablesTests
{
    private static readonly OneToManyRelationship AccountContact = new() { ReferencedEntity = "account", ReferencingEntity = "contact" };
    private static readonly OneToManyRelationship SelfReferential = new() { ReferencedEntity = "account", ReferencingEntity = "account" };
    private static readonly ManyToManyRelationship OneNamed = new() { Entity1LogicalName = "a", Entity2LogicalName = "" };

    [Fact]
    public void A_one_to_many_names_the_referenced_then_the_referencing_table() =>
        RelationshipTables.Of(AccountContact).Should().Equal("account", "contact");

    [Fact]
    public void A_self_referential_one_to_many_names_its_table_once() =>
        RelationshipTables.Of(SelfReferential).Should().Equal("account");

    [Fact]
    public void A_many_to_many_drops_an_empty_name() =>
        RelationshipTables.Of(OneNamed).Should().Equal("a");

    [Fact]
    public void A_many_to_many_drops_a_null_name() =>
        RelationshipTables.Of(new ManyToManyRelationship { Entity1LogicalName = null, Entity2LogicalName = "b" }).Should().Equal("b");

    [Fact]
    public void No_relationship_names_no_table() =>
        RelationshipTables.Of((RelationshipDefinition?)null).Should().BeEmpty();

    [Fact]
    public void A_stored_definition_names_the_same_tables()
    {
        foreach (RelationshipDefinition relationship in new RelationshipDefinition[] { AccountContact, SelfReferential, OneNamed })
            RelationshipTables.Of(MetadataJson.SerializeRelationship(relationship)).Should().Equal(RelationshipTables.Of(relationship));
    }

    [Fact]
    public void A_malformed_stored_definition_is_refused()
    {
        FluentActions.Invoking(() => RelationshipTables.Of("{")).Should().Throw<JsonException>();
        FluentActions.Invoking(() => RelationshipTables.Of("null")).Should().Throw<JsonException>();
    }
}
