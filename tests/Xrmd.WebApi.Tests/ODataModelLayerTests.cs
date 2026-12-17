using System.Reflection;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6a: the OData layer reads table, column and relationship definitions on the model. A table built of model columns only (no SDK
/// fixture) is read the way the SDK view of it was: each column class picks its arm of the JSON reader, the columns it cannot write
/// are refused naming their type, and a Customer column has one navigation property per target.
/// </summary>
public class ODataModelLayerTests
{
    private static readonly FakeStore Store = new();

    /// <summary><c>ODataEdmModelBuilder.IsExposed</c> (internal).</summary>
    private static bool IsExposed(ColumnDefinition column) =>
        (bool)(typeof(ODataEdmModelBuilder).GetMethod("IsExposed", BindingFlags.NonPublic | BindingFlags.Static, [typeof(ColumnDefinition)])
            ?? throw new InvalidOperationException("ODataEdmModelBuilder.IsExposed(ColumnDefinition) not found")).Invoke(null, [column])!;

    private static TableDefinition Table(params ColumnDefinition[] columns) => new()
    {
        LogicalName = "t", EntitySetName = "ts", PrimaryIdAttribute = "tid", Attributes = [.. columns],
    };

    private static T Named<T>(T column, string name) where T : ColumnDefinition
    {
        column.LogicalName = name;
        column.SchemaName = name;
        column.EntityLogicalName = "t";
        return column;
    }

    private static readonly (ColumnDefinition Column, string Json, Type Expected)[] Readable =
    [
        (Named(new TextColumn(), "c_text"), "\"a\"", typeof(string)),
        (Named(new MemoColumn(), "c_memo"), "\"a\"", typeof(string)),
        (Named(new MultiChoiceColumn(), "c_choices"), "\"1,2\"", typeof(OptionSetValueCollection)),
        (Named(new EntityNameColumn(), "c_entityname"), "\"account\"", typeof(string)),
        (Named(new IntegerColumn(), "c_int"), "1", typeof(int)),
        (Named(new BigIntColumn(), "c_bigint"), "1", typeof(long)),
        (Named(new DecimalColumn(), "c_decimal"), "1.5", typeof(decimal)),
        (Named(new MoneyColumn(), "c_money"), "1.5", typeof(Money)),
        (Named(new DoubleColumn(), "c_double"), "1.5", typeof(double)),
        (Named(new BooleanColumn(), "c_bool"), "true", typeof(bool)),
        (Named(new DateTimeColumn(), "c_when"), "\"2026-12-03T10:00:00Z\"", typeof(DateTime)),
        (Named(new UniqueIdentifierColumn(), "c_guid"), "\"6f1c2d3e-0000-4000-8000-000000000001\"", typeof(Guid)),
        (Named(new ImageColumn(), "c_image"), "\"AQID\"", typeof(byte[])),
        (Named(new ChoiceColumn(), "c_choice"), "1", typeof(OptionSetValue)),
        (Named(new StateColumn(), "statecode"), "0", typeof(OptionSetValue)),
        (Named(new StatusColumn(), "statuscode"), "1", typeof(OptionSetValue)),
    ];

    private static ColumnDefinition Virtual()
    {
        var column = Named(new ColumnDefinition(), "c_virtual");
        column.AttributeType = ColumnTypeCode.Virtual;
        return column;
    }

    private static Entity FromJson(TableDefinition table, string name, string json) =>
        ODataJson.ReadRecord(JsonNode.Parse($"{{ \"{name}\": {json} }}")!.AsObject(), table, Store).ToSdk();

    private static string Refusal(TableDefinition table, string name, string json)
    {
        var act = () => FromJson(table, name, json);
        return act.Should().Throw<XrmdFaultException>().Where(e => e.HttpStatus == 400).Which.Message;
    }

    [Fact]
    public void Model_layer_reads_each_column_kind()
    {
        var managed = Named(new ManagedPropertyColumn(), "c_managed");
        var virtualColumn = Virtual();
        var file = Named(new FileColumn(), "c_file");
        var lookup = Named(new LookupColumn { Targets = ["account"] }, "c_lookupid");
        var table = Table([.. Readable.Select(r => r.Column), managed, virtualColumn, file, lookup]);

        foreach (var column in table.Attributes!.Where(c => c.AttributeOf is null))
            IsExposed(column).Should().BeTrue(column.LogicalName);

        foreach (var (column, json, expected) in Readable)
        {
            var value = FromJson(table, column.LogicalName!, json)[column.LogicalName!];
            value.Should().BeOfType(expected, column.LogicalName);
        }
        ((DateTime)FromJson(table, "c_when", "\"2026-12-03T10:00:00Z\"")["c_when"]).Kind.Should().Be(DateTimeKind.Utc);
        ((OptionSetValueCollection)FromJson(table, "c_choices", "\"1,2\"")["c_choices"]).Select(o => o.Value).Should().Equal(1, 2);

        Refusal(table, "c_managed", "1").Should().Be(
            "Property 'c_managed' of type 'Microsoft.Dynamics.CRM.t' (ManagedProperty) cannot be written.");
        Refusal(table, "c_virtual", "1").Should().Be(
            "Property 'c_virtual' of type 'Microsoft.Dynamics.CRM.t' (Virtual) cannot be written.");
        Refusal(table, "c_lookupid", "\"x\"").Should().StartWith("'c_lookupid' is a navigation property: set it with ");
        Refusal(table, "_c_lookupid_value", "\"x\"").Should().StartWith("Property '_c_lookupid_value' is read-only: set the lookup with ");
        Refusal(table, "c_int", "\"x\"").Should().Be("Cannot convert the literal '\"x\"' to the type of property 'c_int' (Integer).");
    }

    [Fact]
    public void Navigations_follow_the_model_relationships()
    {
        var customer = Named(new LookupColumn { Targets = ["account", "contact"] }, "c_customerid");
        customer.AttributeType = ColumnTypeCode.Customer;
        var table = Table(customer);
        OneToManyRelationship Relationship(string target, string navigation) => new()
        {
            SchemaName = navigation, ReferencedEntity = target, ReferencedAttribute = target + "id",
            ReferencingEntity = "t", ReferencingAttribute = "c_customerid", ReferencingEntityNavigationPropertyName = navigation,
        };
        List<OneToManyRelationship> relationships = [Relationship("account", "c_Customer_Account"), Relationship("contact", "c_Customer_Contact")];

        ODataEdmModelBuilder.NavigationNames(table, customer, relationships)
            .Should().Equal(("c_Customer_Account", "account"), ("c_Customer_Contact", "contact"));
        foreach (var (navigation, target) in new[] { ("c_Customer_Account", "account"), ("c_Customer_Contact", "contact") })
        {
            var found = ODataEdmModelBuilder.FindNavigation(table, navigation, relationships);
            found.Should().NotBeNull();
            found!.Value.Lookup.Should().BeSameAs(customer);
            found.Value.Target.Should().Be(target);
        }
        ODataEdmModelBuilder.FindNavigation(table, "c_customerid", relationships).Should().BeNull();
    }
}
