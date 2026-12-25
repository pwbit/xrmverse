using FluentAssertions;
using Xrmd.Core.Errors;
using Xrmd.Abstractions.Sdk;

namespace Xrmd.Core.Tests.Sdk;

/// <summary>S.2a: the <c>Sdk:Mode</c> setting, its refusal texts and the error code of a refused feature.</summary>
public class SdkModeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("standard")]
    [InlineData("STANDARD")]
    public void TryParse_standard_or_absent(string? value)
    {
        SdkModes.TryParse(value, out var mode).Should().BeTrue();
        mode.Should().Be(SdkMode.Standard);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("None")]
    public void TryParse_none(string value)
    {
        SdkModes.TryParse(value, out var mode).Should().BeTrue();
        mode.Should().Be(SdkMode.None);
    }

    [Fact]
    public void TryParse_rejects_unknown_value() => SdkModes.TryParse("off", out _).Should().BeFalse();

    [Fact]
    public void ToSetting_gives_the_lowercase_value()
    {
        SdkModes.ToSetting(SdkMode.None).Should().Be("none");
        SdkModes.ToSetting(SdkMode.Standard).Should().Be("standard");
    }

    [Fact]
    public void InvalidMessage_names_the_value() =>
        SdkModes.InvalidMessage("off").Should().Be("Sdk:Mode 'off' is not valid: use 'standard' or 'none'.");

    [Fact]
    public void AssemblyNames_are_the_four_in_order() =>
        SdkModes.AssemblyNames.Should().Equal(
            "Microsoft.Xrm.Sdk", "Microsoft.Crm.Sdk.Proxy", "Microsoft.PowerPlatform.Dataverse.Client", "Microsoft.Xrm.Sdk.Workflow");

    [Fact]
    public void Kind_names()
    {
        // S.2m2, Decision 6: the words every text uses for the two kinds (S.2m1, Decision 10).
        SdkModes.KindName(SdkMode.Standard).Should().Be("the Microsoft SDK");
        SdkModes.KindName(SdkMode.None).Should().Be("the xrmverse SDK");
    }

    [Fact]
    public void SdkModeInfo_reports_sdk_free()
    {
        new SdkModeInfo(SdkMode.None).IsSdkFree.Should().BeTrue();
        new SdkModeInfo(SdkMode.Standard).IsSdkFree.Should().BeFalse();
    }

    [Fact]
    public void Refusals_carry_the_docs_link()
    {
        const string link = "https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk";
        SdkFreeMessages.DocsLink.Should().Be(link);
        SdkFreeMessages.PluginAssembly.Should().Contain(link);
        SdkFreeMessages.MigrationFormat(1).Should().Contain(link);
        SdkFreeMessages.MigrationContent(["plug-in assembly 'A'"]).Should().Contain(link);
    }

    [Fact]
    public void Texts_name_the_organization_on_the_xrmverse_sdk()
    {
        // (S.2m1, Decision 8): the texts name the kind of organization, never an "SDK-free" server.
        const string link = "https://xrmverse.com/docs/microsoft-sdk#organizations-on-the-xrmverse-sdk";
        SdkFreeMessages.PluginAssembly.Should().Be(
            "Plug-in assemblies built on the Microsoft SDK cannot be registered in an organization that uses the xrmverse SDK; " +
            "use native plug-ins (Xrmd.Plugins), webhooks or service endpoints instead. See " + link);
        SdkFreeMessages.MigrationFormat(2).Should().Be(
            "A migration package of format 2 cannot be imported into an organization that uses the xrmverse SDK: " +
            "export the environment again with this xrmd, which writes format 3. See " + link);
        SdkFreeMessages.MigrationContent(["plug-in assembly 'A'", "custom workflow activity 'B'"]).Should().Be(
            "The migration would bring Microsoft SDK plug-in assemblies or custom workflow activities, which an organization that uses " +
            "the xrmverse SDK does not run: plug-in assembly 'A', custom workflow activity 'B'. See " + link);
        SdkFreeMessages.NotUsed.Should().Be("Not used (this organization uses the xrmverse SDK).");
        foreach (var text in new[] { SdkFreeMessages.DocsLink, SdkFreeMessages.PluginAssembly, SdkFreeMessages.MigrationFormat(1),
                     SdkFreeMessages.MigrationContent(["x"]), SdkFreeMessages.NotUsed })
            text.Should().NotContain("SDK-free");
    }

    [Fact]
    public void Migration_content_lists_twenty_names_then_counts_the_others()
    {
        // (S.2h2b2, Decision 7): at most 20 names, then "and N more".
        var names = Enumerable.Range(1, 23).Select(i => $"plug-in type 'T{i}'").ToList();
        var text = SdkFreeMessages.MigrationContent(names);
        text.Should().Contain("plug-in type 'T20' and 3 more. See ");
        text.Should().NotContain("'T21'");
        SdkFreeMessages.MigrationContent(names.Take(20).ToList()).Should().Contain("plug-in type 'T20'. See ").And.NotContain("more");
    }

    [Fact]
    public void FeatureNotAvailable_code() =>
        ErrorCodes.FeatureNotAvailable.Should().Be(unchecked((int)0x80090900));
}
