using System.Xml.Linq;
using FluentAssertions;
using Xrmd.Core.Errors;

namespace Xrmd.Solution.Tests;

/// <summary>The parse of the <c>AppModule</c> of a real export (plan 3.5 UI-1a, task 2). No database access.</summary>
public partial class AppModuleImportTests
{
    [Fact]
    public void Parse_reads_behavior_and_ignores_empty_elements()
    {
        var app = XElement.Parse("""
            <AppModule><UniqueName>x_app</UniqueName><Url></Url><IsDefault>1</IsDefault><IsFeatured>0</IsFeatured><AppModuleVersion>1.2</AppModuleVersion>
              <AppModuleComponents><AppModuleComponent type="1" schemaName="account" behavior="2" /></AppModuleComponents></AppModule>
            """);

        var definition = AppModuleXml.Parse(app);

        definition.Columns.Should().Contain("isdefault", true).And.Contain("isfeatured", false).And.Contain("appmoduleversion", "1.2");
        definition.Columns.Keys.Should().NotContain("url");
        definition.Components.Single().Behavior.Should().Be(2);
    }

    [Fact]
    public void Parse_refuses_an_unreadable_value()
    {
        var act = () => AppModuleXml.Parse(XElement.Parse("<AppModule><ClientType>web</ClientType></AppModule>"));
        act.Should().Throw<XrmdFaultException>().WithMessage("*ClientType*");
    }

    [Fact]
    public void Parse_refuses_an_unreadable_role_id()
    {
        var act = () => AppModuleXml.Parse(XElement.Parse("<AppModule><AppModuleRoleMaps><Role id=\"not-a-guid\" /></AppModuleRoleMaps></AppModule>"));
        act.Should().Throw<XrmdFaultException>().WithMessage("*not-a-guid*");
    }

    /// <summary>#129: the <c>appsettings</c> block of an app, as an export of a real environment writes it.</summary>
    [Fact]
    public void Parse_reads_the_app_settings_in_file_order()
    {
        var app = XElement.Parse("""
            <AppModule><UniqueName>x_app</UniqueName><LocalizedNames><LocalizedName description="App" languagecode="1033" /></LocalizedNames>
              <appsettings>
                <appsetting settingdefinitionid.uniquename="AppChannel"><iscustomizable>1</iscustomizable><value>1</value></appsetting>
                <appsetting settingdefinitionid.uniquename="AsyncOnLoad"><iscustomizable>1</iscustomizable><value>true</value></appsetting>
                <appsetting settingdefinitionid.uniquename="AsyncOnSave"><iscustomizable>1</iscustomizable><value>true</value></appsetting>
              </appsettings>
            </AppModule>
            """);

        AppModuleXml.Parse(app).Settings.Should().Equal(
            new AppSettingRef("AppChannel", "1"), new AppSettingRef("AsyncOnLoad", "true"), new AppSettingRef("AsyncOnSave", "true"));
    }

    [Fact]
    public void Parse_refuses_an_app_setting_without_its_definition()
    {
        var act = () => AppModuleXml.Parse(XElement.Parse("<AppModule><appsettings><appsetting><value>true</value></appsetting></appsettings></AppModule>"));
        act.Should().Throw<XrmdFaultException>().Where(e => e.ErrorCode == ErrorCodes.InvalidArgument && e.HttpStatus == 400).WithMessage("*settingdefinitionid.uniquename*");
    }

    [Fact]
    public void Parse_refuses_a_setting_given_twice()
    {
        var act = () => AppModuleXml.Parse(XElement.Parse("""
            <AppModule><appsettings>
              <appsetting settingdefinitionid.uniquename="AsyncOnLoad"><value>true</value></appsetting>
              <appsetting settingdefinitionid.uniquename="asynconload"><value>false</value></appsetting>
            </appsettings></AppModule>
            """));
        act.Should().Throw<XrmdFaultException>().Where(e => e.ErrorCode == ErrorCodes.InvalidArgument && e.HttpStatus == 400).WithMessage("*asynconload*");
    }
}
