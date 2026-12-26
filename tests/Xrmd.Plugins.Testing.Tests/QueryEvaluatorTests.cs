using FluentAssertions;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;

namespace Xrmd.Plugins.Testing.Tests;

public sealed class QueryEvaluatorTests
{
    private const int InvalidArgument = unchecked((int)0x80040203);

    private static readonly Guid Matching = new("00000000-0000-0000-0000-00000000a001");
    private static readonly Guid Other = new("00000000-0000-0000-0000-00000000a002");

    /// <summary>Each comparison with its values; the row named <c>Matching</c> meets it and the row named <c>Other</c> does not.</summary>
    public static TheoryData<Comparison, string, object?, object?, object?[]> Comparisons() => new()
    {
        { Comparison.Equal, "lastname", "Rowe", "Byron", ["Rowe"] },
        { Comparison.NotEqual, "lastname", "Byron", "Rowe", ["Rowe"] },
        { Comparison.GreaterThan, "age", 41, 40, [40] },
        { Comparison.GreaterOrEqual, "age", 40, 39, [40] },
        { Comparison.LessThan, "age", 39, 40, [40] },
        { Comparison.LessOrEqual, "age", 40, 41, [40] },
        { Comparison.Like, "lastname", "Rowland", "Byron", ["Ro_l%"] },
        { Comparison.NotLike, "lastname", "Byron", "Rowland", ["Ro%"] },
        { Comparison.BeginsWith, "lastname", "Rowland", "Byron", ["Row"] },
        { Comparison.EndsWith, "lastname", "Rowland", "Byron", ["land"] },
        { Comparison.In, "age", 40, 41, [39, 40] },
        { Comparison.NotIn, "age", 41, 40, [39, 40] },
        { Comparison.Between, "age", 40, 42, [39, 41] },
        { Comparison.Null, "fax", null, "555-0100", [] },
        { Comparison.NotNull, "fax", "555-0100", null, [] },
    };

    [Theory]
    [MemberData(nameof(Comparisons))]
    public async Task Each_comparison_keeps_the_rows_that_meet_it(Comparison comparison, string column, object? match, object? miss,
        object?[] values)
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", Matching) { [column] = match }, new Record("contact", Other) { [column] = miss });

        var result = await service.QueryAsync(new Query("contact").Where(column, comparison, values));

        result.Select(r => r.Id).Should().Equal(Matching);
        result.TableName.Should().Be("contact");
    }

    [Fact]
    public async Task Filters_nest_all_and_any()
    {
        var service = Seeded(
            ("Ada", "Rowe", 30), ("Ada", "Byron", 40), ("Mary", "Rowe", 50), ("Mary", "Byron", 60));
        var query = new Query("contact") { Columns = ["firstname", "lastname"] };
        query.Filter.Where("age", Comparison.GreaterThan, 35);
        var any = new Filter { Mode = FilterMode.Any };
        any.Where("firstname", Comparison.Equal, "Ada").Where("lastname", Comparison.Equal, "Rowe");
        query.Filter.Filters.Add(any);

        var result = await service.QueryAsync(query);

        result.Select(r => $"{r["firstname"]} {r["lastname"]}").Should().Equal("Ada Byron", "Mary Rowe");
        result.Should().OnlyContain(r => r.Columns.Order().SequenceEqual(new[] { "contactid", "firstname", "lastname" }),
            "the columns asked for and the primary key, as on the server");
    }

    [Fact]
    public async Task Choice_money_and_ref_compare_as_the_server_maps_them()
    {
        var account = Guid.NewGuid();
        var service = new InMemoryRecordService();
        service.Seed(
            new Record("contact", Matching)
            {
                ["gendercode"] = new Choice(2), ["creditlimit"] = new Money(1500m), ["parentcustomerid"] = new RecordRef("account", account),
                ["age"] = 40L,
            },
            new Record("contact", Other)
            {
                ["gendercode"] = new Choice(1), ["creditlimit"] = new Money(10m), ["parentcustomerid"] = new RecordRef("account", Guid.NewGuid()),
                ["age"] = 41L,
            });

        foreach (var (column, value) in new (string, object?)[]
                 {
                     ("gendercode", 2), ("gendercode", new Choice(2)), ("creditlimit", 1500), ("creditlimit", new Money(1500m)),
                     ("creditlimit", 1500.0), ("parentcustomerid", account), ("parentcustomerid", new RecordRef("account", account)),
                     ("age", 40), ("age", 40m),
                 })
        {
            var result = await service.QueryAsync(new Query("contact").Where(column, Comparison.Equal, value));
            result.Select(r => r.Id).Should().Equal(new[] { Matching }, $"{column} = {value}");
        }
    }

    [Fact]
    public async Task Text_compares_ignoring_case()
    {
        var service = Seeded(("Ada", "ROWE", 1), ("Ada", "byron", 2));

        (await service.QueryAsync(new Query("contact").Where("lastname", Comparison.Equal, "rowe"))).Should().ContainSingle();
        (await service.QueryAsync(new Query("contact").Where("lastname", Comparison.Like, "r%E"))).Should().ContainSingle();
        (await service.QueryAsync(new Query("contact").Where("lastname", Comparison.In, "BYRON"))).Should().ContainSingle();
        (await service.QueryAsync(new Query("contact").OrderBy("lastname"))).Select(r => r["lastname"]).Should().Equal("byron", "ROWE");
    }

    [Fact]
    public async Task Sorts_put_nulls_first()
    {
        var service = new InMemoryRecordService();
        service.Seed(
            new Record("contact", Guid.NewGuid()) { ["lastname"] = "Rowe", ["age"] = 30 },
            new Record("contact", Guid.NewGuid()) { ["lastname"] = "Byron", ["age"] = 50 },
            new Record("contact", Guid.NewGuid()) { ["lastname"] = "Ada" },
            new Record("contact", Guid.NewGuid()) { ["lastname"] = "Carr", ["age"] = 30 });

        var ascending = await service.QueryAsync(new Query("contact").OrderBy("age").OrderBy("lastname"));
        var descending = await service.QueryAsync(new Query("contact").OrderBy("age", descending: true).OrderBy("lastname"));

        ascending.Select(r => r["lastname"]).Should().Equal("Ada", "Carr", "Rowe", "Byron");
        descending.Select(r => r["lastname"]).Should().Equal("Byron", "Carr", "Rowe", "Ada");
    }

    [Fact]
    public async Task Top_page_and_more_records()
    {
        var service = Seeded(("a", "A", 1), ("b", "B", 2), ("c", "C", 3), ("d", "D", 4), ("e", "E", 5));

        var top = await service.QueryAsync(new Query("contact") { Top = 2 }.OrderBy("age"));
        var second = await service.QueryAsync(new Query("contact") { PageSize = 2, Page = 2 }.OrderBy("age"));
        var last = await service.QueryAsync(new Query("contact") { PageSize = 2, Page = 3 }.OrderBy("age"));
        var unpaged = await service.QueryAsync(new Query("contact") { Page = 2 }.OrderBy("age"));

        top.Select(r => r["age"]).Should().Equal(1, 2);
        top.MoreRecords.Should().BeFalse();
        second.Select(r => r["age"]).Should().Equal(3, 4);
        second.MoreRecords.Should().BeTrue();
        second.PagingCookie.Should().BeNull();
        last.Select(r => r["age"]).Should().Equal(5);
        last.MoreRecords.Should().BeFalse();
        unpaged.Select(r => r["age"]).Should().Equal([1, 2, 3, 4, 5], "a page number without a page size is not read, as on the server");
        unpaged.MoreRecords.Should().BeFalse();
    }

    [Fact]
    public async Task Distinct_on_the_selected_columns()
    {
        var service = Seeded(("Ada", "Rowe", 1), ("Mary", "Rowe", 2), ("Ada", "ROWE", 3), ("Ada", "Byron", 4));

        var result = await service.QueryAsync(new Query("contact") { Columns = ["lastname"], Distinct = true }.OrderBy("lastname"));

        result.Select(r => r["lastname"]).Should().Equal("Byron", "Rowe");
    }

    [Fact]
    public async Task Primary_key_is_returned_filtered_and_sorted_on()
    {
        var service = new InMemoryRecordService();
        service.Seed(new Record("contact", Other) { ["lastname"] = "Rowe" }, new Record("contact", Matching) { ["lastname"] = "Rowe" });

        var named = await service.QueryAsync(new Query("contact") { Columns = ["lastname"] }.Where("contactid", Comparison.Equal, Matching));
        var all = await service.QueryAsync(new Query("contact").Where("contactid", Comparison.In, Matching, Other).OrderBy("contactid"));
        var distinct = await service.QueryAsync(new Query("contact") { Columns = ["lastname"], Distinct = true });
        var distinctKey = await service.QueryAsync(new Query("contact") { Columns = ["contactid", "lastname"], Distinct = true });

        named.Should().ContainSingle();
        named[0].Columns.Should().BeEquivalentTo("contactid", "lastname");
        named[0]["contactid"].Should().Be(Matching);
        all.Select(r => r["contactid"]).Should().Equal(Matching, Other);
        distinct.Should().ContainSingle("a distinct query returns the key only when it names it");
        distinct[0].Columns.Should().Equal("lastname");
        distinctKey.Should().HaveCount(2);
        service.Get("contact", Matching)!.Columns.Should().Equal(["lastname"], "the key is not stored as a column");
    }

    [Fact]
    public async Task Wrong_value_count_answers_the_core()
    {
        var service = Seeded(("Ada", "Rowe", 1));

        foreach (var (query, text) in new[]
                 {
                     (new Query("contact").Where("lastname", Comparison.Between, "A"),
                         "Operator Between on attribute 'lastname' requires exactly two values, got 1."),
                     (new Query("contact").Where("lastname", Comparison.Equal, "A", "B"),
                         "Operator Equal on attribute 'lastname' requires exactly one value, got 2."),
                 })
        {
            var thrown = (await service.Invoking(s => s.QueryAsync(query)).Should().ThrowAsync<RecordServiceException>()).Which;
            thrown.ErrorCode.Should().Be(InvalidArgument);
            thrown.Message.Should().Be(text);
        }
    }

    [Fact]
    public async Task Join_is_not_run()
    {
        var service = Seeded(("Ada", "Rowe", 1));
        var query = new Query("contact");
        query.Joins.Add(new Join("account", "parentcustomerid", "accountid"));

        var thrown = (await service.Invoking(s => s.QueryAsync(query)).Should().ThrowAsync<NotSupportedException>()).Which;

        thrown.Message.Should().Be("The in-memory record service does not run joins; answer the query with QueryHandler.");
    }

    [Fact]
    public async Task QueryHandler_answers_first()
    {
        var service = Seeded(("Ada", "Rowe", 1));
        var joined = new Query("contact");
        joined.Joins.Add(new Join("account", "parentcustomerid", "accountid"));
        var answer = new RecordList { TableName = "contact" };
        answer.Add(new Record("contact", Matching) { ["account.name"] = new AliasedValue("account", "name", "Alder Works") });
        service.QueryHandler = query => query.Joins.Count > 0 ? answer : null;

        var handled = await service.QueryAsync(joined);
        var evaluated = await service.QueryAsync(new Query("contact"));

        handled.Should().NotBeSameAs(answer);
        handled.Single().Id.Should().Be(Matching);
        ((AliasedValue)handled.Single()["account.name"]!).Value.Should().Be("Alder Works");
        evaluated.Single()["lastname"].Should().Be("Rowe", "a null answer falls through to the evaluator");
        service.Calls.Should().Equal(new RecordCall("Query", "contact"), new RecordCall("Query", "contact"));
    }

    private static InMemoryRecordService Seeded(params (string First, string Last, int Age)[] rows)
    {
        var service = new InMemoryRecordService();
        service.Seed(rows.Select(r => new Record("contact", Guid.NewGuid()) { ["firstname"] = r.First, ["lastname"] = r.Last, ["age"] = r.Age })
            .ToArray());
        return service;
    }
}
