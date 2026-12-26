using FluentAssertions;
using Xrmd.Plugins;

namespace Xrmd.Plugins.Tests;

public sealed class QueryTests
{
    [Fact]
    public void Where_adds_to_the_root_filter_and_returns_the_query()
    {
        var query = new Query("contact");

        var returned = query.Where("lastname", Comparison.BeginsWith, "Q").Where("statecode", Comparison.In, 0, 1);

        returned.Should().BeSameAs(query);
        query.Filter.Conditions.Should().BeEquivalentTo(new[]
        {
            new Condition("lastname", Comparison.BeginsWith, new object?[] { "Q" }),
            new Condition("statecode", Comparison.In, new object?[] { 0, 1 }),
        }, o => o.ComparingByMembers<Condition>().WithStrictOrdering());
        query.Filter.Mode.Should().Be(FilterMode.All);
        query.Filter.Filters.Should().BeEmpty();
    }

    [Fact]
    public void Where_of_a_filter_adds_to_it_and_returns_it()
    {
        var filter = new Filter { Mode = FilterMode.Any };

        filter.Where("lastname", Comparison.Null).Should().BeSameAs(filter);

        filter.Conditions.Should().ContainSingle();
        filter.Conditions[0].Column.Should().Be("lastname");
        filter.Conditions[0].Comparison.Should().Be(Comparison.Null);
        filter.Conditions[0].Values.Should().BeEmpty();
    }

    [Fact]
    public void OrderBy_adds_a_sort_and_returns_the_query()
    {
        var query = new Query("contact");

        query.OrderBy("lastname", descending: true).OrderBy("firstname").Should().BeSameAs(query);

        query.Sorts.Should().Equal(new Sort("lastname", true), new Sort("firstname"));
    }

    [Fact]
    public void Columns_null_means_every_column()
    {
        var query = new Query("contact");

        query.TableName.Should().Be("contact");
        query.Columns.Should().BeNull();
        query.Joins.Should().BeEmpty();
        query.Sorts.Should().BeEmpty();
        query.Distinct.Should().BeFalse();
        query.Top.Should().BeNull();
    }

    [Fact]
    public void Page_defaults_to_1()
    {
        var query = new Query("contact");

        query.Page.Should().Be(1);
        query.PageSize.Should().BeNull();
        query.PagingCookie.Should().BeNull();
    }

    [Fact]
    public void Comparison_values_are_in_order()
    {
        Enum.GetValues<Comparison>().Select(c => (c.ToString(), (int)c)).Should().Equal(
            ("Equal", 0), ("NotEqual", 1), ("GreaterThan", 2), ("GreaterOrEqual", 3), ("LessThan", 4), ("LessOrEqual", 5), ("Like", 6),
            ("NotLike", 7), ("BeginsWith", 8), ("EndsWith", 9), ("In", 10), ("NotIn", 11), ("Between", 12), ("Null", 13), ("NotNull", 14));
        ((int)FilterMode.All).Should().Be(0);
        ((int)FilterMode.Any).Should().Be(1);
        ((int)JoinMode.Inner).Should().Be(0);
        ((int)JoinMode.Outer).Should().Be(1);
    }

    [Fact]
    public void Join_defaults()
    {
        var join = new Join("account", "parentcustomerid", "accountid");

        join.TableName.Should().Be("account");
        join.FromColumn.Should().Be("parentcustomerid");
        join.ToColumn.Should().Be("accountid");
        join.Mode.Should().Be(JoinMode.Inner);
        join.Alias.Should().BeNull();
        join.Columns.Should().BeEmpty();
        join.Filter.Conditions.Should().BeEmpty();
        join.Filter.Mode.Should().Be(FilterMode.All);
        join.Joins.Should().BeEmpty();
        new Join("account", "parentcustomerid", "accountid", JoinMode.Outer).Mode.Should().Be(JoinMode.Outer);
    }

    [Fact]
    public void Condition_keeps_a_copy_of_its_values()
    {
        var values = new object?[] { "a", "b" };

        var condition = new Condition("lastname", Comparison.In, values);
        values[0] = "changed";

        condition.Values.Should().Equal("a", "b");
        condition.Values.Should().NotBeSameAs(values);
        (condition with { Values = values }).Values.Should().Equal("changed", "b");
        FluentActions.Invoking(() => ((IList<object?>)condition.Values)[0] = "x").Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Conditions_with_equal_values_are_equal()
    {
        var first = new Condition("statecode", Comparison.In, new object?[] { 0, null });
        var second = new Condition("statecode", Comparison.In, new object?[] { 0, null });

        first.Should().Be(second);
        first.GetHashCode().Should().Be(second.GetHashCode());
        first.Should().NotBe(new Condition("statecode", Comparison.In, new object?[] { 1, null }));
        first.Should().NotBe(new Condition("statecode", Comparison.NotIn, new object?[] { 0, null }));
        first.Should().NotBe(new Condition("statuscode", Comparison.In, new object?[] { 0, null }));
        first.Should().NotBe(new Condition("statecode", Comparison.In, new object?[] { 0 }));
    }

    [Fact]
    public void Sort_is_ascending_by_default()
    {
        new Sort("lastname").Descending.Should().BeFalse();
    }
}
