using FluentAssertions;
using Xrmd.Plugins;

namespace Xrmd.Plugins.Tests;

public sealed class RecordTests
{
    [Fact]
    public void Absent_column_reads_null_and_Contains_is_false()
    {
        var record = new Record("account");

        record["name"].Should().BeNull();
        record.Contains("name").Should().BeFalse();
        record.Columns.Should().BeEmpty();
    }

    [Fact]
    public void Columns_are_ordinal()
    {
        var record = new Record("account")
        {
            ["Name"] = "Upper",
            ["name"] = "lower",
        };

        record.Columns.Should().BeEquivalentTo(new[] { "Name", "name" });
        record["Name"].Should().Be("Upper");
        record["name"].Should().Be("lower");
        record.Contains("NAME").Should().BeFalse();
    }

    [Fact]
    public void Remove_removes_and_Get_converts()
    {
        var record = new Record("account") { ["numberofemployees"] = 12, ["revenue"] = new Money(3.5m) };

        record.Get<int>("numberofemployees").Should().Be(12);
        record.Get<int?>("numberofemployees").Should().Be(12);
        record.Get<Money>("revenue").Should().Be(new Money(3.5m));
        record.Get<long>("numberofemployees").Should().Be(12L);
        record.Get<decimal?>("numberofemployees").Should().Be(12m);
        record.Invoking(r => r.Get<string>("numberofemployees")).Should().Throw<InvalidCastException>();
        record.Remove("numberofemployees").Should().BeTrue();
        record.Remove("numberofemployees").Should().BeFalse();
        record.Contains("numberofemployees").Should().BeFalse();
        record.Get<int?>("numberofemployees").Should().BeNull();
        record.Get<string>("absent").Should().BeNull();
    }

    [Fact]
    public void Enumeration_lists_every_column_and_its_value()
    {
        var record = new Record("contact") { ["firstname"] = "Ada", ["lastname"] = null };

        record.Should().BeEquivalentTo(new[]
        {
            new KeyValuePair<string, object?>("firstname", "Ada"),
            new KeyValuePair<string, object?>("lastname", null),
        });
    }

    [Fact]
    public void ToRef_carries_table_and_id()
    {
        var id = Guid.NewGuid();
        var record = new Record("contact", id);

        record.ToRef().Should().Be(new RecordRef("contact", id));
        record.Id = Guid.Empty;
        record.ToRef().Id.Should().Be(Guid.Empty);
        new Record("contact").Id.Should().Be(Guid.Empty);
    }
}
