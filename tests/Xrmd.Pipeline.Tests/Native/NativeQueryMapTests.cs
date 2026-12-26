using FluentAssertions;
using Xrmd.Model.Query;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;
using ApiQuery = Xrmd.Plugins.Query;
using ApiRecord = Xrmd.Plugins.Record;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>The typed query of a native plug-in as the model's query (S.4b, Decision 10).</summary>
public sealed class NativeQueryMapTests
{
    private const int InvalidArgument = unchecked((int)0x80040203);
    private static readonly Guid Id = new("00000000-0000-0000-0000-0000000000b1");

    [Fact]
    public void Maps_table_columns_filter_sorts_top_and_distinct()
    {
        var query = new ApiQuery("contact") { Columns = ["lastname", "firstname"], Distinct = true, Top = 5 }
            .Where("lastname", Comparison.BeginsWith, "Q")
            .OrderBy("lastname", descending: true)
            .OrderBy("firstname");

        var model = NativeQueryMap.ToModel(query);

        model.EntityName.Should().Be("contact");
        model.Columns!.AllColumns.Should().BeFalse();
        model.Columns.Columns.Should().Equal("lastname", "firstname");
        model.Criteria!.Logic.Should().Be(FilterLogic.And);
        model.Criteria.Conditions.Should().ContainSingle();
        model.Criteria.Conditions[0].AttributeName.Should().Be("lastname");
        model.Criteria.Conditions[0].Operator.Should().Be(FilterOperator.BeginsWith);
        model.Criteria.Conditions[0].Values.Should().Equal("Q");
        model.Criteria.Filters.Should().BeEmpty();
        model.Orders.Select(o => (o.AttributeName, o.Direction)).Should().Equal(
            ("lastname", SortDirection.Descending), ("firstname", SortDirection.Ascending));
        model.Links.Should().BeEmpty();
        model.Distinct.Should().BeTrue();
        model.TopCount.Should().Be(5);
        model.Paging.Should().BeNull();
    }

    [Fact]
    public void Null_columns_select_every_column()
    {
        var model = NativeQueryMap.ToModel(new ApiQuery("contact"));

        model.Columns!.AllColumns.Should().BeTrue();
        model.Columns.Columns.Should().BeEmpty();
        model.Criteria!.Conditions.Should().BeEmpty();
        model.Distinct.Should().BeFalse();
        model.TopCount.Should().BeNull();
    }

    [Theory]
    [InlineData(Comparison.Equal, FilterOperator.Equal)]
    [InlineData(Comparison.NotEqual, FilterOperator.NotEqual)]
    [InlineData(Comparison.GreaterThan, FilterOperator.GreaterThan)]
    [InlineData(Comparison.GreaterOrEqual, FilterOperator.GreaterEqual)]
    [InlineData(Comparison.LessThan, FilterOperator.LessThan)]
    [InlineData(Comparison.LessOrEqual, FilterOperator.LessEqual)]
    [InlineData(Comparison.Like, FilterOperator.Like)]
    [InlineData(Comparison.NotLike, FilterOperator.NotLike)]
    [InlineData(Comparison.BeginsWith, FilterOperator.BeginsWith)]
    [InlineData(Comparison.EndsWith, FilterOperator.EndsWith)]
    [InlineData(Comparison.In, FilterOperator.In)]
    [InlineData(Comparison.NotIn, FilterOperator.NotIn)]
    [InlineData(Comparison.Between, FilterOperator.Between)]
    [InlineData(Comparison.Null, FilterOperator.Null)]
    [InlineData(Comparison.NotNull, FilterOperator.NotNull)]
    public void Maps_every_comparison(Comparison comparison, FilterOperator expected)
    {
        var model = NativeQueryMap.ToModel(new ApiQuery("contact").Where("lastname", comparison, "a"));

        model.Criteria!.Conditions.Should().ContainSingle().Which.Operator.Should().Be(expected);
    }

    [Fact]
    public void Refuses_a_comparison_out_of_range()
    {
        var query = new ApiQuery("contact").Where("lastname", (Comparison)99, "a");

        var refusal = FluentActions.Invoking(() => NativeQueryMap.ToModel(query)).Should().Throw<RecordServiceException>().Which;

        refusal.ErrorCode.Should().Be(InvalidArgument);
        refusal.Message.Should().Be("The comparison 99 is not a comparison of a query.");
    }

    [Fact]
    public void Maps_nested_filters_with_their_mode()
    {
        var query = new ApiQuery("contact");
        query.Filter.Mode = FilterMode.Any;
        query.Where("lastname", Comparison.Equal, "a");
        var inner = new Filter().Where("firstname", Comparison.Equal, "b").Where("jobtitle", Comparison.NotNull);
        var innermost = new Filter { Mode = FilterMode.Any }.Where("telephone1", Comparison.Null);
        inner.Filters.Add(innermost);
        query.Filter.Filters.Add(inner);

        var model = NativeQueryMap.ToModel(query);

        model.Criteria!.Logic.Should().Be(FilterLogic.Or);
        model.Criteria.Conditions.Select(c => c.AttributeName).Should().Equal("lastname");
        var mappedInner = model.Criteria.Filters.Should().ContainSingle().Subject;
        mappedInner.Logic.Should().Be(FilterLogic.And);
        mappedInner.Conditions.Select(c => (c.AttributeName, c.Operator)).Should().Equal(
            ("firstname", FilterOperator.Equal), ("jobtitle", FilterOperator.NotNull));
        mappedInner.Conditions[1].Values.Should().BeEmpty();
        var mappedInnermost = mappedInner.Filters.Should().ContainSingle().Subject;
        mappedInnermost.Logic.Should().Be(FilterLogic.Or);
        mappedInnermost.Conditions.Select(c => c.AttributeName).Should().Equal("telephone1");
        mappedInnermost.Filters.Should().BeEmpty();
    }

    [Fact]
    public void Maps_joins_with_alias_default_and_outer_mode()
    {
        var query = new ApiQuery("contact");
        var account = new Join("account", "parentcustomerid", "accountid") { Alias = "a" };
        account.Columns.Add("name");
        account.Filter.Where("name", Comparison.BeginsWith, "Q");
        var owner = new Join("systemuser", "ownerid", "systemuserid", JoinMode.Outer);
        owner.Columns.Add("fullname");
        account.Joins.Add(owner);
        query.Joins.Add(account);
        query.Joins.Add(new Join("account", "accountid", "primarycontactid", JoinMode.Outer));

        var model = NativeQueryMap.ToModel(query);

        model.Links.Should().HaveCount(2);
        var first = model.Links[0];
        first.FromEntityName.Should().Be("contact");
        first.FromAttributeName.Should().Be("parentcustomerid");
        first.ToEntityName.Should().Be("account");
        first.ToAttributeName.Should().Be("accountid");
        first.Join.Should().Be(JoinKind.Inner);
        first.Alias.Should().Be("a");
        first.Columns!.AllColumns.Should().BeFalse();
        first.Columns.Columns.Should().Equal("name");
        first.Criteria!.Logic.Should().Be(FilterLogic.And);
        first.Criteria.Conditions.Should().ContainSingle().Which.AttributeName.Should().Be("name");
        var nested = first.Links.Should().ContainSingle().Subject;
        nested.FromEntityName.Should().Be("account", "a nested join joins from the table of its parent join");
        nested.FromAttributeName.Should().Be("ownerid");
        nested.ToEntityName.Should().Be("systemuser");
        nested.ToAttributeName.Should().Be("systemuserid");
        nested.Join.Should().Be(JoinKind.LeftOuter);
        nested.Alias.Should().Be("systemuser");
        nested.Columns!.Columns.Should().Equal("fullname");
        var second = model.Links[1];
        second.FromEntityName.Should().Be("contact");
        second.Join.Should().Be(JoinKind.LeftOuter);
        second.Alias.Should().Be("account", "the alias defaults to the joined table's name");
        second.Columns!.AllColumns.Should().BeFalse();
        second.Columns.Columns.Should().BeEmpty("a join with no columns returns none");
        second.Links.Should().BeEmpty();
    }

    [Fact]
    public void Maps_paging_only_with_a_page_size()
    {
        NativeQueryMap.ToModel(new ApiQuery("contact") { Page = 3, PagingCookie = "c" }).Paging.Should().BeNull();

        var paging = NativeQueryMap.ToModel(new ApiQuery("contact") { PageSize = 2, Page = 3, PagingCookie = "c" }).Paging;

        paging.Should().NotBeNull();
        paging!.Count.Should().Be(2);
        paging.PageNumber.Should().Be(3);
        paging.PagingCookie.Should().Be("c");
        NativeQueryMap.ToModel(new ApiQuery("contact") { PageSize = 10 }).Paging!.PageNumber.Should().Be(1);
    }

    [Fact]
    public void Converts_choice_money_and_ref_values()
    {
        var query = new ApiQuery("contact")
            .Where("statuscode", Comparison.In, new Choice(3), new Choice(4))
            .Where("creditlimit", Comparison.Equal, new Money(2m))
            .Where("parentcustomerid", Comparison.Equal, new RecordRef("account", Id));

        var conditions = NativeQueryMap.ToModel(query).Criteria!.Conditions;

        conditions[0].Values.Should().Equal(3, 4);
        conditions[1].Values.Should().Equal(2m);
        conditions[2].Values.Should().Equal(Id);
    }

    [Fact]
    public void Keeps_the_plain_values_as_they_are()
    {
        var date = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var values = new object?[] { "a", true, 7, 8L, 1.5, 2.5m, Id, date };

        var condition = NativeQueryMap.ToModel(new ApiQuery("contact").Where("x", Comparison.In, values)).Criteria!.Conditions[0];

        condition.Values.Should().Equal(values);
        condition.Values.Select(v => v!.GetType()).Should().Equal(values.Select(v => v!.GetType()));
    }

    [Fact]
    public void Refuses_a_value_it_cannot_compare()
    {
        var query = new ApiQuery("contact").Where("lastname", Comparison.Equal, new ApiRecord("contact"));

        var refusal = FluentActions.Invoking(() => NativeQueryMap.ToModel(query)).Should().Throw<RecordServiceException>().Which;

        refusal.ErrorCode.Should().Be(unchecked((int)0x80040203));
        refusal.Message.Should().Be("The condition on 'lastname' has a value of type Xrmd.Plugins.Record, which a query cannot compare.");
    }

    [Fact]
    public void Refuses_a_value_it_cannot_compare_in_a_nested_filter_or_a_join()
    {
        var nested = new ApiQuery("contact");
        nested.Filter.Filters.Add(new Filter().Where("firstname", Comparison.Equal, (object?)null, new ChoiceList()));
        var joined = new ApiQuery("contact");
        var join = new Join("account", "parentcustomerid", "accountid");
        join.Filter.Where("name", Comparison.Equal, new Uri("https://example.com"));
        joined.Joins.Add(join);

        FluentActions.Invoking(() => NativeQueryMap.ToModel(nested)).Should().Throw<RecordServiceException>()
            .WithMessage("The condition on 'firstname' has a value of type Xrmd.Plugins.ChoiceList, which a query cannot compare.");
        FluentActions.Invoking(() => NativeQueryMap.ToModel(joined)).Should().Throw<RecordServiceException>()
            .WithMessage("The condition on 'name' has a value of type System.Uri, which a query cannot compare.");
    }

    // A filter or a join that contains itself is mapped in a process of its own (the check probe), so that a mapping without an
    // end cannot stop the test host.
    [Fact]
    public async Task Refuses_a_filter_that_contains_itself()
    {
        var (exitCode, output) = await CheckProbe.RunQueryAsync("filter-in-itself", "filter-in-a-nested-filter", "filter-in-a-join-filter");

        output.Should().Be(
            "filter-in-itself refused 0x80040203 A filter of the query contains itself." + Environment.NewLine +
            "filter-in-a-nested-filter refused 0x80040203 A filter of the query contains itself." + Environment.NewLine +
            "filter-in-a-join-filter refused 0x80040203 A filter of the query contains itself." + Environment.NewLine);
        exitCode.Should().Be(0);
    }

    [Fact]
    public async Task Refuses_a_join_that_contains_itself()
    {
        var (exitCode, output) = await CheckProbe.RunQueryAsync("join-in-itself", "join-in-a-nested-join");

        output.Should().Be(
            "join-in-itself refused 0x80040203 A join of the query contains itself." + Environment.NewLine +
            "join-in-a-nested-join refused 0x80040203 A join of the query contains itself." + Environment.NewLine);
        exitCode.Should().Be(0);
    }

    [Fact]
    public void Refuses_the_same_filter_or_join_in_two_places()
    {
        var filter = new Filter().Where("lastname", Comparison.Equal, "a");
        var twoFilters = new ApiQuery("contact");
        twoFilters.Filter.Filters.Add(filter);
        twoFilters.Filter.Filters.Add(filter);
        var join = new Join("account", "parentcustomerid", "accountid");
        var twoJoins = new ApiQuery("contact");
        twoJoins.Joins.Add(join);
        twoJoins.Joins.Add(join);

        Refusal(twoFilters).Should().Be("A filter appears more than once in the query.");
        Refusal(twoJoins).Should().Be("A join appears more than once in the query.");
    }

    [Fact]
    public void Refuses_filters_nested_deeper_than_the_core_reads()
    {
        // The core reads 32 levels of filters, the top filter of the query or of a join being the first (QueryLimits.MaxFilterDepth).
        NativeQueryMap.ToModel(Nested(31, inAJoin: false)).Criteria.Should().NotBeNull();
        Refusal(Nested(32, inAJoin: false)).Should().Be("Filters are nested more than 32 levels deep.");
        NativeQueryMap.ToModel(Nested(31, inAJoin: true)).Links.Should().ContainSingle();
        Refusal(Nested(32, inAJoin: true)).Should().Be("Filters are nested more than 32 levels deep.");
        Refusal(Nested(1_000, inAJoin: false)).Should().Be("Filters are nested more than 32 levels deep.");

        static ApiQuery Nested(int levels, bool inAJoin)
        {
            var query = new ApiQuery("contact");
            var filter = query.Filter;
            if (inAJoin)
            {
                var join = new Join("account", "parentcustomerid", "accountid");
                query.Joins.Add(join);
                filter = join.Filter;
            }

            for (var i = 0; i < levels; i++)
            {
                var inner = new Filter().Where("lastname", Comparison.Equal, "a");
                filter.Filters.Add(inner);
                filter = inner;
            }

            return query;
        }
    }

    [Fact]
    public void Refuses_joins_nested_deeper_than_the_core_reads()
    {
        // The core reads 10 levels of joins, a join of the query being the first (QueryLimits.MaxLinkDepth).
        NativeQueryMap.ToModel(Joined(10)).Links.Should().ContainSingle();
        Refusal(Joined(11)).Should().Be("Link-entities are nested more than 10 levels deep.");
        Refusal(Joined(1_000)).Should().Be("Link-entities are nested more than 10 levels deep.");

        static ApiQuery Joined(int levels)
        {
            var query = new ApiQuery("contact");
            var joins = query.Joins;
            for (var i = 0; i < levels; i++)
            {
                var join = new Join("account", "parentcustomerid", "accountid") { Alias = "a" + i };
                joins.Add(join);
                joins = join.Joins;
            }

            return query;
        }
    }

    public static TheoryData<string, string> NullParts() => new()
    {
        { "condition", "A filter of the query holds a null condition." },
        { "nested filter", "A filter of the query holds a null nested filter." },
        { "sort", "The query holds a null sort." },
        { "join", "The query holds a null join." },
        { "nested join", "The query holds a null join." },
        { "condition column", "A condition of the query has no column." },
        { "condition values", "The condition on 'lastname' has no list of values." },
        { "sort column", "A sort of the query has no column." },
        { "column", "The columns of the query hold a null name." },
        { "join column", "The columns of the join to 'account' hold a null name." },
    };

    [Theory]
    [MemberData(nameof(NullParts))]
    public void Refuses_a_null_part(string part, string expected)
    {
        var query = new ApiQuery("contact");
        var join = new Join("account", "parentcustomerid", "accountid");
        query.Joins.Add(join);
        switch (part)
        {
            case "condition": query.Filter.Conditions.Add(null!); break;
            case "nested filter": join.Filter.Filters.Add(null!); break;
            case "sort": query.Sorts.Add(null!); break;
            case "join": query.Joins.Add(null!); break;
            case "nested join": join.Joins.Add(null!); break;
            case "condition column": query.Filter.Conditions.Add(new Condition(null!, Comparison.Equal, ["a"])); break;
            case "condition values": query.Filter.Conditions.Add(new Condition("lastname", Comparison.Equal, null!)); break;
            case "sort column": query.Sorts.Add(new Sort(null!)); break;
            case "column": query.Columns = ["lastname", null!]; break;
            case "join column": join.Columns.Add(null!); break;
            default: throw new ArgumentOutOfRangeException(nameof(part), part, null);
        }

        Refusal(query).Should().Be(expected);
    }

    /// <summary>The text of the refusal of <paramref name="query"/>, after checking its code.</summary>
    private static string Refusal(ApiQuery query)
    {
        var refusal = FluentActions.Invoking(() => NativeQueryMap.ToModel(query)).Should().Throw<RecordServiceException>().Which;
        refusal.ErrorCode.Should().Be(InvalidArgument);
        return refusal.Message;
    }
}
