using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xrmd.Cli.Commands;
using Xrmd.Cli.Server;

namespace Xrmd.Cli.Tests;

/// <summary>Issue #559: the generated SA password always fits the connection string of an org service.</summary>
public class SaPasswordTests
{
    [Fact]
    public void Generated_password_never_starts_with_equals_and_keeps_sql_server_complexity()
    {
        // A leading '=' came about in roughly 2% of the passwords, so 5,000 draws would hit it almost surely.
        for (var i = 0; i < 5000; i++)
        {
            var password = ServerCommands.GeneratePassword();
            password.Should().HaveLength(24);
            password[0].Should().NotBe('=', password);
            password.Should().MatchRegex("[A-Z]").And.MatchRegex("[a-z]").And.MatchRegex("[0-9]").And.MatchRegex(@"[!%^*\-_+=]");
        }
    }

    [Theory]
    [InlineData("Ab1=cdefghijklmnopqrstuv")]
    [InlineData("Ab1!cdefghij==klmnopqrs=")]
    public void Connection_string_of_the_org_template_reads_back_the_password(string password)
    {
        var template = ComposeRenderer.ReadTemplate("compose-org.yml");
        var connection = Regex.Match(template, "ConnectionStrings__Org: \"(?<cs>[^\"]+)\"").Groups["cs"].Value;
        connection.Should().Contain("Password=${SA_PASSWORD}");

        var builder = new SqlConnectionStringBuilder(connection.Replace("${SA_PASSWORD}", password).Replace("{{ORG}}", "acme"));
        builder.Password.Should().Be(password);
        builder.InitialCatalog.Should().Be("acme");
    }

    [Fact]
    public void Generated_password_reads_back_from_the_org_connection_string()
    {
        var template = ComposeRenderer.ReadTemplate("compose-org.yml");
        var connection = Regex.Match(template, "ConnectionStrings__Org: \"(?<cs>[^\"]+)\"").Groups["cs"].Value.Replace("{{ORG}}", "acme");
        for (var i = 0; i < 2000; i++)
        {
            var password = ServerCommands.GeneratePassword();
            new SqlConnectionStringBuilder(connection.Replace("${SA_PASSWORD}", password)).Password.Should().Be(password);
        }
    }
}
