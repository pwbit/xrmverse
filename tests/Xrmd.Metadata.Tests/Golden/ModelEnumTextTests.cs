using System.Globalization;
using System.Reflection;
using FluentAssertions;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Model;

namespace Xrmd.Metadata.Tests.Golden;

/// <summary>
/// S.2f6d1, Task 1: a model enum prints each value as its SDK twin does, so a fault text that interpolates an enum reads the same
/// whichever side builds it (S.2f6d1, Decision 6). The model enums are reached by their <see cref="WireTypeAttribute"/> and paired with
/// the public SDK enum of that name, as <see cref="ModelInventoryTests"/> pairs them.
/// </summary>
public sealed class ModelEnumTextTests
{
    private static readonly Assembly SdkAssembly = typeof(EntityMetadata).Assembly;
    private static readonly Assembly ModelAssembly = typeof(WireTypeAttribute).Assembly;

    /// <summary>Every model enum with a <see cref="WireTypeAttribute"/> and the public SDK enum of its wire name (null when there is none).</summary>
    internal static IEnumerable<(Type Model, Type? Sdk)> Pairs()
    {
        var sdkEnums = SdkAssembly.GetTypes().Where(t => t.IsPublic && t.IsEnum).ToLookup(t => t.Name, StringComparer.Ordinal);
        foreach (var model in ModelAssembly.GetTypes().Where(t => t.IsPublic && t.IsEnum).OrderBy(t => t.Name, StringComparer.Ordinal))
            if (model.GetCustomAttribute<WireTypeAttribute>() is { } wire)
                yield return (model, sdkEnums[wire.Name].SingleOrDefault());
    }

    /// <summary>The values printed: each defined value, 0, -1 and each OR of two defined values, in ascending order.</summary>
    internal static IEnumerable<long> Values(Type model)
    {
        var defined = Enum.GetValues(model).Cast<object>().Select(v => Convert.ToInt64(v, CultureInfo.InvariantCulture)).Distinct().ToList();
        var all = new SortedSet<long>(defined) { 0, -1 };
        foreach (var a in defined)
            foreach (var b in defined)
                all.Add(a | b);
        return all;
    }

    [Fact]
    public void Enums_print_alike()
    {
        var pairs = Pairs().ToList();
        pairs.Should().NotBeEmpty();
        var problems = new List<string>();
        foreach (var (model, sdk) in pairs)
        {
            if (sdk is null)
            {
                problems.Add($"{model.Name}: no public SDK enum named {model.GetCustomAttribute<WireTypeAttribute>()!.Name}");
                continue;
            }
            foreach (var value in Values(model))
            {
                var own = Enum.ToObject(model, value).ToString();
                var theirs = Enum.ToObject(sdk, value).ToString();
                if (!string.Equals(own, theirs, StringComparison.Ordinal))
                    problems.Add(string.Create(CultureInfo.InvariantCulture, $"{model.Name} / {sdk.Name} {value}: model \"{own}\", SDK \"{theirs}\""));
            }
        }
        problems.Should().BeEmpty();
    }
}
