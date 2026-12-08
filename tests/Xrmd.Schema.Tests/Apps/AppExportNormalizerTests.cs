using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Schema.Apps;
using Xrmd.Solution.SourceLayout;

namespace Xrmd.Schema.Tests.Apps;

public class AppExportNormalizerTests
{
    private static SourceFiles Files(params (string Path, string Xml)[] files)
    {
        var result = new SourceFiles();
        foreach (var (path, xml) in files) result.Add(path, Encoding.UTF8.GetBytes(xml));
        return result;
    }

    private static ResolvedApp Resolved(params string[] existing) => new(
        new AppDefinition(new AppSolution("S", "S", "1.0.0.0", new AppPublisher("p", "P", "ac", 12000)), new SchemaDocument(), new Dictionary<string, AppTableUi>(), [],
            new AppModule("ac_S", "S", [], [])),
        existing.ToDictionary(n => n, n => new OrgTable(n, "Account", "Account", "Accounts", null, "UserOwned", "accountid", "name", "accounts", false,
            new Dictionary<string, OrgColumn>(), [], []), StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(), new Dictionary<string, Guid>(), new Dictionary<(string Table, string View), OrgViewUse>());

    private static string Text(SourceFiles files, string path) => Encoding.UTF8.GetString(files[path]);

    [Fact]
    public void Role_privileges_are_sorted_on_both_sides()
    {
        const string Role = "<Role id=\"{1}\" name=\"R\"><RolePrivileges><RolePrivilege name=\"prvReadac_a\" level=\"Global\"/><RolePrivilege name=\"prvReadAccount\" level=\"Global\"/></RolePrivileges></Role>";
        var files = Files(("Roles/R.xml", Role));
        var expected = new[] { "prvReadAccount", "prvReadac_a" };
        foreach (var normalized in new[] { AppExportNormalizer.Export(files, files, Resolved()), AppExportNormalizer.Built(files) })
            XElement.Parse(Text(normalized, "Roles/R.xml")).Descendants("RolePrivilege").Select(p => (string)p.Attribute("name")!).Should().Equal(expected);
    }

    [Fact]
    public void Missing_dependencies_of_the_export_are_dropped()
    {
        var export = Files(("Other/Solution.xml", "<ImportExportXml><SolutionManifest><MissingDependencies><MissingDependency/></MissingDependencies></SolutionManifest></ImportExportXml>"));
        var normalized = AppExportNormalizer.Export(export, new SourceFiles(), Resolved());
        XElement.Parse(Text(normalized, "Other/Solution.xml")).Descendants("MissingDependency").Should().BeEmpty();
        XElement.Parse(Text(normalized, "Other/Solution.xml")).Descendants("MissingDependencies").Should().ContainSingle();
    }

    [Fact]
    public void Existing_table_is_reduced_to_the_shell_and_its_ribbon_dropped()
    {
        const string Exported = """
            <Entity><Name LocalizedName="Account" OriginalName="Account">Account</Name><EntityInfo><entity Name="Account">
            <LocalizedNames><LocalizedName description="Account" languagecode="1033"/></LocalizedNames><LocalizedCollectionNames><LocalizedCollectionName description="Accounts" languagecode="1033"/></LocalizedCollectionNames>
            <Descriptions><Description description="d" languagecode="1033"/></Descriptions>
            <attributes><attribute PhysicalName="accountid"/><attribute PhysicalName="ac_segment"/></attributes>
            <EntitySetName>accounts</EntitySetName><OwnershipTypeMask>UserOwned</OwnershipTypeMask><IsAuditEnabled>1</IsAuditEnabled>
            </entity></EntityInfo><FormXml/><SavedQueries/><RibbonDiffXml/></Entity>
            """;
        const string Built = """
            <Entity><Name>Account</Name><EntityInfo><entity Name="Account"><LocalizedNames/><LocalizedCollectionNames/><Descriptions/>
            <attributes><attribute PhysicalName="ac_segment"/></attributes><OwnershipTypeMask>UserOwned</OwnershipTypeMask></entity></EntityInfo><FormXml/><SavedQueries/></Entity>
            """;
        var export = Files(("Entities/Account/Entity.xml", Exported), ("Entities/Account/RibbonDiff.xml", "<RibbonDiffXml/>"), ("Entities/ac_other/Entity.xml", Exported));
        var built = Files(("Entities/Account/Entity.xml", Built));

        var normalized = AppExportNormalizer.Export(export, built, Resolved("account"));

        normalized.ContainsKey("Entities/Account/RibbonDiff.xml").Should().BeFalse();
        normalized["Entities/ac_other/Entity.xml"].Should().Equal(export["Entities/ac_other/Entity.xml"], "a table the definition creates is compared as it is");
        SourceComparer.Compare(normalized, built).Items.Select(i => i.Path).Should().Equal("Entities/ac_other/Entity.xml");
    }

    [Fact]
    public void Custom_column_with_the_prefix_the_build_lacks_stays_in_the_export()
    {
        const string Exported = """
            <Entity><Name>Account</Name><EntityInfo><entity Name="Account"><attributes>
            <attribute PhysicalName="accountid"/><attribute PhysicalName="ac_segment"><IsCustomField>1</IsCustomField></attribute>
            <attribute PhysicalName="ot_flag"><IsCustomField>1</IsCustomField></attribute><attribute PhysicalName="ac_name"/>
            </attributes></entity></EntityInfo></Entity>
            """;
        const string Built = "<Entity><Name>Account</Name><EntityInfo><entity Name=\"Account\"><attributes/></entity></EntityInfo></Entity>";
        var normalized = AppExportNormalizer.Export(Files(("Entities/Account/Entity.xml", Exported)), Files(("Entities/Account/Entity.xml", Built)), Resolved("account"));
        XElement.Parse(Text(normalized, "Entities/Account/Entity.xml")).Descendants("attribute").Select(a => (string)a.Attribute("PhysicalName")!)
            .Should().Equal("ac_segment");
        SourceComparer.Compare(normalized, Files(("Entities/Account/Entity.xml", Built))).Items.Should().ContainSingle();
    }
}
