using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Metadata.Computed;
using Xrmd.Model.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Metadata.Tests.Computed;

/// <summary>The model members of <see cref="RollupColumns"/> (S.2e4a, Task 2, Decision 4) and their SDK twins.</summary>
public class RollupColumnsModelTests
{
    private static RollupDefinition Definition(RollupAggregate aggregate) =>
        new(aggregate, "xrmv_amount", new RollupRelated("xrmv_o_xrmv_tid_xrmv_t", "xrmv_o", "xrmv_tid", null), null, null, []);

    private static T Rollup<T>(T column) where T : ColumnDefinition
    {
        column.LogicalName = "xrmv_total";
        column.SchemaName = "xrmv_total";
        column.SourceType = RollupColumns.Rollup;
        return column;
    }

    public static TheoryData<RollupAggregate> Aggregates() =>
        [RollupAggregate.Count, RollupAggregate.Sum, RollupAggregate.Avg, RollupAggregate.Min, RollupAggregate.Max];

    [Theory]
    [MemberData(nameof(Aggregates))]
    public void Empty_set_values_are_the_sdk_twins(RollupAggregate aggregate)
    {
        var d = Definition(aggregate);
        var none = aggregate is RollupAggregate.Min or RollupAggregate.Max;

        var integer = Rollup(new IntegerColumn());
        var @decimal = Rollup(new DecimalColumn());
        var money = Rollup(new MoneyColumn());

        var modelInteger = RollupColumns.EmptySetValue(integer, d);
        var modelDecimal = RollupColumns.EmptySetValue(@decimal, d);
        var modelMoney = RollupColumns.EmptySetValue(money, d);
        var sdkInteger = SdkRollupColumns.EmptySetValue(SdkMetadataBridge.ToSdk(integer), d);
        var sdkDecimal = SdkRollupColumns.EmptySetValue(SdkMetadataBridge.ToSdk(@decimal), d);
        var sdkMoney = SdkRollupColumns.EmptySetValue(SdkMetadataBridge.ToSdk(money), d);

        if (none)
        {
            new[] { modelInteger, modelDecimal, modelMoney, sdkInteger, sdkDecimal, sdkMoney }.Should().AllSatisfy(v => v.Should().BeNull());
            return;
        }
        modelInteger.Should().BeOfType<int>().Which.Should().Be(0);
        modelDecimal.Should().BeOfType<decimal>().Which.Should().Be(0m);
        modelMoney.Should().BeOfType<MoneyValue>().Which.Should().Be(new MoneyValue(0m));
        sdkInteger.Should().BeOfType<int>().Which.Should().Be(0);
        sdkDecimal.Should().BeOfType<decimal>().Which.Should().Be(0m);
        sdkMoney.Should().BeOfType<Money>().Which.Value.Should().Be(0m);
    }

    [Fact]
    public void Empty_set_value_of_another_type_is_null()
    {
        RollupColumns.EmptySetValue(Rollup(new DateTimeColumn()), Definition(RollupAggregate.Count)).Should().BeNull();
    }
}
