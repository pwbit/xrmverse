using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Core;
using Xrmd.Metadata;
using Xrmd.Security;
using static Xrmd.Integration.Tests.SecurityTestHelper;
using static Xrmd.Integration.Tests.TestHelpers;

namespace Xrmd.Integration.Tests;

/// <summary>Every write of a RichText memo (<c>email.description</c>) is sanitized before plug-ins see it; other memos are not.</summary>
[Collection("xrmd")]
public sealed class RichTextWriteTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string Body = "<p>hello</p><script>alert(1)</script>";
    private const string Clean = "<p>hello</p>";

    private OrganizationService Admin => ServiceFor(fx, fx.AdminObjectId);

    public async Task InitializeAsync()
    {
        await fx.App.Services.GetRequiredService<SdkMessageCatalog>().EnsureAsync(default);
        await PluginTestHelper.ClearAsync(fx);
    }

    public Task DisposeAsync() => PluginTestHelper.ClearAsync(fx);

    /// <summary>A PreOperation step on <c>email</c> that copies the body it receives into <c>subject</c>.</summary>
    private async Task CopyBodyToSubjectAsync(string message)
    {
        var assembly = await PluginTestHelper.EnsureAssemblyAsync(Admin, PluginTestHelper.TestPluginBytes);
        var type = await PluginTestHelper.RegisterTypeAsync(Admin, assembly, "Xrmd.TestPlugins.CopyAttributePlugin");
        await PluginTestHelper.RegisterStepAsync(Admin, type, message, "email", 20, config: "description=subject");
    }

    private async Task<(string? Subject, string? Description)> EmailAsync(Guid id)
    {
        var email = await Admin.RetrieveAsync("email", id, new ColumnSet("subject", "description"));
        return (email.GetAttributeValue<string>("subject"), email.GetAttributeValue<string>("description"));
    }

    [Fact]
    public async Task Create_SanitizesRichTextColumn()
    {
        await CopyBodyToSubjectAsync("Create");

        var id = await Admin.CreateAsync(new Entity("email") { ["description"] = Body });

        (await EmailAsync(id)).Should().Be((Clean, Clean));
    }

    [Fact]
    public async Task Update_SanitizesRichTextColumn()
    {
        var id = await Admin.CreateAsync(new Entity("email") { ["subject"] = "s" });
        await CopyBodyToSubjectAsync("Update");

        await Admin.UpdateAsync(new Entity("email", id) { ["description"] = Body });

        (await EmailAsync(id)).Should().Be((Clean, Clean));
    }

    [Fact]
    public async Task Create_ChecksTheLengthOfTheSanitizedValue()
    {
        var column = $"new_rich{Guid.NewGuid():N}"[..20];
        await Admin.ExecuteAsync(new CreateAttributeRequest
        {
            EntityName = "task",
            Attribute = new MemoAttributeMetadata { LogicalName = column, SchemaName = column, MaxLength = 20, FormatName = MemoFormatName.RichText },
        });
        const string unclosed = "<p>aaaaaaaaaaaaaaaa"; // 19 characters, 23 once the tag is closed

        var create = () => Admin.CreateAsync(new Entity("task") { ["subject"] = "s", [column] = unclosed });

        (await create.Should().ThrowAsync<Exception>()).WithMessage("*MaxLength is 20*");
        // And the other way round: a value over the length that sanitizing brings within it is stored.
        var id = await Admin.CreateAsync(new Entity("task") { ["subject"] = "s", [column] = "<p>a</p><script>alert(1)</script>" });
        (await Admin.RetrieveAsync("task", id, new ColumnSet(column))).GetAttributeValue<string>(column).Should().Be("<p>a</p>");
    }

    [Fact]
    public async Task Create_LeavesTextAreaMemoAlone()
    {
        var id = await Admin.CreateAsync(new Entity("task") { ["subject"] = "Rich text", ["description"] = Body });

        var task = await Admin.RetrieveAsync("task", id, new ColumnSet("description"));

        task.GetAttributeValue<string>("description").Should().Be(Body);
    }
}
