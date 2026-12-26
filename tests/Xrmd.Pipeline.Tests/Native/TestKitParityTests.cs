using FluentAssertions;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;
using Filter = Xrmd.Plugins.Filter;
using ApiQuery = Xrmd.Plugins.Query;
using Record = Xrmd.Plugins.Record;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>
/// The test kit <c>Xrmd.Plugins.Testing</c> answers as the server (S.4c, Decision 4): the values it refuses are the ones
/// <see cref="NativeValues"/> refuses, with the same texts, and the runner's failures carry the step host's texts.
/// </summary>
public sealed class TestKitParityTests
{
    public static TheoryData<string, object?> Corpus()
    {
        var record = new Record("contact", Guid.NewGuid()) { ["lastname"] = "Rowe", ["parentcustomerid"] = new RecordRef("account", Guid.NewGuid()) };
        var twice = new RecordList { TableName = "contact" };
        twice.Add(record);
        twice.Add(record);
        var selfHolding = new Record("contact", Guid.NewGuid());
        selfHolding["self"] = selfHolding;
        var deepRecord = new Record("contact") { ["numbers"] = new[] { 1, 2 } };
        var deep = new RecordList();
        deep.Add(deepRecord);
        var nested = new Record("account") { ["primarycontact"] = new Record("contact") { ["tags"] = new HashSet<int>() } };
        var selfList = new RecordList();
        var listHolder = new Record("contact") { ["rows"] = selfList };
        selfList.Add(listHolder);
        var selfAliased = new Record("contact");
        selfAliased["alias"] = new AliasedValue("contact", "self", selfAliased);
        return new()
        {
            { "null", null },
            { "string", "text" },
            { "bool", true },
            { "int", 1 },
            { "long", 2L },
            { "double", 3.5 },
            { "decimal", 4.25m },
            { "Guid", Guid.NewGuid() },
            { "DateTime", new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc) },
            { "byte[]", new byte[] { 1, 2 } },
            { "Money", new Money(10m) },
            { "Choice", new Choice(3) },
            { "ChoiceList", new ChoiceList { new Choice(1) } },
            { "RecordRef", new RecordRef("account", Guid.NewGuid()) { Name = "Alder Works" } },
            { "RecordRefList", new RecordRefList { new RecordRef("account", Guid.NewGuid()), null! } },
            { "Record", record },
            { "RecordList holding one record twice", twice },
            { "AliasedValue", new AliasedValue("account", "name", "Alder Works") },
            { "int[]", new[] { 1, 2 } },
            { "List<string>", new List<string> { "a" } },
            { "Dictionary<string, object>", new Dictionary<string, object> { ["a"] = 1 } },
            { "ParameterBag", new ParameterBag() },
            { "float", 1.5f },
            { "short", (short)1 },
            { "DateTimeOffset", DateTimeOffset.UnixEpoch },
            { "Record holding itself", selfHolding },
            { "RecordList whose record holds an int[]", deep },
            { "Record whose record holds a HashSet<int>", nested },
            { "RecordList held by its own record", selfList },
            { "AliasedValue of its own record", selfAliased },
            { "AliasedValue of a List<int>", new AliasedValue("account", "numbers", new List<int> { 1 }) },
        };
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void Value_check_answers_as_the_server(string kind, object? value)
    {
        var server = Refusal(() => NativeValues.ToModel(value, "k"));
        var kit = Refusal(() => PluginValues.Check("k", value));

        kit.Should().Be(server, kind);
    }

    [Fact]
    public void Refusals_of_the_corpus_are_not_all_alike()
    {
        // Guards the corpus itself: it holds accepted values and both kinds of refusal.
        var answers = Corpus().Select(row => Refusal(() => NativeValues.ToModel(row[1], "k"))).ToList();

        answers.Should().Contain((string?)null);
        answers.Should().Contain(a => a != null && a.Contains("which a native plug-in cannot pass; use one of the types"));
        answers.Should().Contain(a => a != null && a.Contains("contains itself"));
    }

    /// <summary>Malformed typed queries, and two well-formed ones, that the server checks before the core reads them.</summary>
    public static TheoryData<string, ApiQuery> Queries()
    {
        static ApiQuery Nested(int depth)
        {
            var query = new ApiQuery("contact");
            var filter = query.Filter;
            for (var level = 1; level < depth; level++)
            {
                var inner = new Filter();
                filter.Filters.Add(inner);
                filter = inner;
            }

            filter.Where("lastname", Comparison.Equal, "Rowe");
            return query;
        }

        var nullColumnName = new ApiQuery("contact") { Columns = ["lastname", null!] };
        var nullCondition = new ApiQuery("contact");
        nullCondition.Filter.Conditions.Add(null!);
        var noColumn = new ApiQuery("contact");
        noColumn.Filter.Conditions.Add(new Condition(null!, Comparison.Equal, ["Rowe"]));
        var noValues = new ApiQuery("contact");
        noValues.Filter.Conditions.Add(new Condition("lastname", Comparison.Equal, null!));
        var nullFilter = new ApiQuery("contact");
        nullFilter.Filter.Filters.Add(null!);
        var selfHolding = new ApiQuery("contact");
        selfHolding.Filter.Filters.Add(selfHolding.Filter);
        var shared = new Filter().Where("lastname", Comparison.Equal, "Rowe");
        var twice = new ApiQuery("contact");
        twice.Filter.Filters.Add(shared);
        twice.Filter.Filters.Add(shared);
        var nullSort = new ApiQuery("contact");
        nullSort.Sorts.Add(null!);
        var sortWithoutColumn = new ApiQuery("contact");
        sortWithoutColumn.Sorts.Add(new Sort(null!));
        var comparisonOutOfRange = new ApiQuery("contact").Where("lastname", (Comparison)99, "Rowe");
        var array = new ApiQuery("contact").Where("age", Comparison.Equal, new[] { 1, 2 });
        var record = new ApiQuery("contact").Where("parentcustomerid", Comparison.Equal, new Record("account"));
        var bytes = new ApiQuery("contact").Where("photo", Comparison.Equal, new byte[] { 1 });
        var nullColumnAndFilter = new ApiQuery("contact") { Columns = [null!] };
        nullColumnAndFilter.Filter.Conditions.Add(null!);
        var conditionBeforeNested = new ApiQuery("contact").Where("age", Comparison.Equal, new List<int>());
        conditionBeforeNested.Filter.Filters.Add(null!);
        return new()
        {
            { "well formed", new ApiQuery("contact").Where("lastname", Comparison.In, "Rowe", new Choice(1), new Money(2m), new RecordRef("account", Guid.Empty)).OrderBy("lastname") },
            { "filters 32 levels deep", Nested(32) },
            { "filters 33 levels deep", Nested(33) },
            { "a null column name", nullColumnName },
            { "a null condition", nullCondition },
            { "a condition without a column", noColumn },
            { "a condition without a list of values", noValues },
            { "a null nested filter", nullFilter },
            { "a filter that holds itself", selfHolding },
            { "a filter in two places", twice },
            { "a null sort", nullSort },
            { "a sort without a column", sortWithoutColumn },
            { "a comparison out of range", comparisonOutOfRange },
            { "an int[] value", array },
            { "a Record value", record },
            { "a byte[] value", bytes },
            { "a null column name before a null condition", nullColumnAndFilter },
            { "a condition before a null nested filter", conditionBeforeNested },
        };
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task Query_check_answers_as_the_server(string kind, ApiQuery query)
    {
        var server = QueryRefusal(() =>
        {
            NativeQueryMap.ToModel(query);
            return Task.CompletedTask;
        });
        var kit = QueryRefusal(() => new InMemoryRecordService().QueryAsync(query));

        (await kit).Should().Be(await server, kind);
    }

    [Fact]
    public async Task Query_refusals_of_the_corpus_are_not_all_alike()
    {
        // Guards the corpus itself: it holds accepted queries and refusals of several kinds.
        var answers = new List<string?>();
        foreach (var row in Queries())
            answers.Add(await QueryRefusal(() =>
            {
                NativeQueryMap.ToModel((ApiQuery)row[1]);
                return Task.CompletedTask;
            }));

        answers.Should().Contain((string?)null);
        answers.Where(a => a is not null).Distinct().Should().HaveCountGreaterThan(10);
    }

    [Fact]
    public async Task Runner_failures_carry_the_step_host_texts()
    {
        var context = new PluginContextBuilder("Create", PipelineStage.PreOperation).Build();

        var timeout = await FluentActions.Awaiting(() => PluginRunner.RunAsync(new Waits(), context, TimeSpan.FromMilliseconds(50)))
            .Should().ThrowAsync<TimeoutException>();
        var none = await FluentActions.Awaiting(() => PluginRunner.RunAsync(new ReturnsNull(), context))
            .Should().ThrowAsync<InvalidOperationException>();

        timeout.Which.Message.Should().Be(NativeErrorMap.TimeoutMessage);
        none.Which.Message.Should().Be(NativePluginStepHost.NoTaskMessage);
    }

    /// <summary>The message of the <see cref="PluginException"/> <paramref name="act"/> throws, or null when it throws none.</summary>
    private static string? Refusal(Action act)
    {
        try
        {
            act();
            return null;
        }
        catch (PluginException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>The code and message of the <see cref="RecordServiceException"/> <paramref name="act"/> throws, or null when it throws none.</summary>
    private static async Task<string?> QueryRefusal(Func<Task> act)
    {
        try
        {
            await act();
            return null;
        }
        catch (RecordServiceException ex)
        {
            return $"0x{ex.ErrorCode:x8}: {ex.Message}";
        }
    }

    private sealed class Waits : IXrmPlugin
    {
        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class ReturnsNull : IXrmPlugin
    {
        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) => null!;
    }
}
