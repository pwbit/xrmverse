using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Model.Metadata;
using Xrmd.TestSupport;

namespace Xrmd.Solution.Tests;

/// <summary>The RichText format of a memo column through a solution (design 2026-12-22).</summary>
public class RichTextSolutionTests
{
    private static SolutionPackage Read(Action<XElement>? change = null)
    {
        var (solution, customizations, files) = SolutionZip.Read(SolutionFixtureZip.Build());
        var attribute = customizations.Descendants("attribute").Single(a => a.Element("LogicalName")?.Value == "xv_description");
        change?.Invoke(attribute);
        return CustomizationsReader.Read(solution, customizations, files);
    }

    private static MemoColumn Description(SolutionPackage package) =>
        package.Entities.Single(e => e.LogicalName == "xv_project").Attributes!.OfType<MemoColumn>().Single(a => a.LogicalName == "xv_description");

    private static SolutionPackage RoundTrip(SolutionPackage package)
    {
        var (solution, customizations) = CustomizationsWriter.Write(package);
        var (s, c, f) = SolutionZip.Read(SolutionZip.Write(solution, customizations, CustomizationsWriter.Files(package)));
        return CustomizationsReader.Read(s, c, f);
    }

    [Fact]
    public void Import_MemoRichText_RoundTripsFormat()
    {
        var imported = Read(a => a.SetElementValue("Format", "richtext"));

        Description(imported).Format.Should().Be(TextDisplayFormat.RichText);
        Description(RoundTrip(imported)).Format.Should().Be(TextDisplayFormat.RichText);
    }

    /// <summary>A column made through the API may state the FormatName only: the export keeps it as the Format.</summary>
    [Fact]
    public void Export_MemoRichText_ByFormatNameOnly_KeepsTheFormat()
    {
        var package = Read();
        var column = Description(package);
        column.Format = null;
        column.FormatName = new MemoFormatId { Value = "RichText" };

        Description(RoundTrip(package)).Format.Should().Be(TextDisplayFormat.RichText);
    }
}
