using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Security;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelRecordReference = Xrmd.Model.Records.RecordReference;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The synchronous SDK service of a request scope (S.2i3b3a, Decision 4): <see cref="IOrganizationService"/> resolves to an
/// <see cref="SdkOrganizationService"/> over the scope's own <see cref="OrganizationService"/>.
/// </summary>
[Collection("xrmd")]
public sealed class SdkOrganizationServiceTests(XrmdFixture fx) : IAsyncLifetime
{
    private const string Pipe = TestEntities.Pipe;
    private static readonly Guid Row = new("00000000-0000-4000-8000-000005d50001");

    public async Task InitializeAsync()
    {
        await TestEntities.EnsurePipeAsync(fx.App.Services.GetRequiredService<IMetadataStore>());
        await CleanAsync();
    }

    public async Task DisposeAsync() => await CleanAsync();

    private Task CleanAsync() =>
        TestSql.ExecAsync(fx.ConnectionString, $"DELETE FROM data.{Pipe} WHERE {Pipe}id = @id", ("@id", Row));

    [Fact]
    public async Task The_scope_resolves_the_sdk_service_over_its_organization_service()
    {
        var accessor = fx.App.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", fx.AdminObjectId.ToString())], "test")),
        };
        try
        {
            await using var scope = fx.App.Services.CreateAsyncScope();
            var sync = scope.ServiceProvider.GetRequiredService<IOrganizationService>();
            sync.Should().BeOfType<SdkOrganizationService>();

            var syncAnswer = sync.Execute(new WhoAmIRequest()).Should().BeOfType<WhoAmIResponse>().Subject;
            var asyncAnswer = (WhoAmIResponse)await scope.ServiceProvider.GetRequiredService<OrganizationService>()
                .ExecuteAsync(new WhoAmIRequest());
            syncAnswer.UserId.Should().Be(asyncAnswer.UserId);

            sync.Create(new Entity(Pipe, Row) { ["pb_name"] = "s2i3b3a sync" }).Should().Be(Row);
            sync.Retrieve(Pipe, Row, new ColumnSet("pb_name"))["pb_name"].Should().Be("s2i3b3a sync");
        }
        finally
        {
            accessor.HttpContext = null;
        }

        var unbound = () => new SdkOrganizationService(null!);
        unbound.Should().ThrowExactly<ArgumentNullException>().Which.ParamName.Should().Be("service");
    }

    /// <summary>
    /// The synchronous service of a scope runs on that scope's own organization service: two scopes whose HTTP contexts carry
    /// different users each answer WhoAmI with their own user, and the first scope's service still answers with its user once the
    /// HTTP context names the other one.
    /// </summary>
    [Fact]
    public async Task The_sdk_service_of_a_scope_runs_as_that_scopes_caller()
    {
        var adminUser = (await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId)).UserId;
        var (other, otherObjectId) = await AuthoringTestHelper.UserWithRoleAndObjectIdAsync(fx, StandardRoles.BasicUser);
        var otherUser = other.UserId;
        var accessor = fx.App.Services.GetRequiredService<IHttpContextAccessor>();
        try
        {
            accessor.HttpContext = ContextOf(fx.AdminObjectId);
            await using var first = fx.App.Services.CreateAsyncScope();
            var firstSync = first.ServiceProvider.GetRequiredService<IOrganizationService>();
            UserOf(firstSync).Should().Be(adminUser);

            accessor.HttpContext = ContextOf(otherObjectId);
            await using var second = fx.App.Services.CreateAsyncScope();
            var secondSync = second.ServiceProvider.GetRequiredService<IOrganizationService>();
            UserOf(secondSync).Should().Be(otherUser);

            UserOf(firstSync).Should().Be(adminUser, "the first scope's service runs as the first scope's caller");
            otherUser.Should().NotBe(adminUser);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>
    /// An ExecuteWorkflow of a background on-demand workflow through the model door
    /// (<see cref="OrganizationService.ExecuteAsync(ModelRequest, CancellationToken)"/>): the pipeline answers with an unread shell of
    /// the request's mirror, and the door's answer is read in: it is paired with the typed SDK response, no longer unread, and holds the
    /// queued job's id as a model value.
    /// </summary>
    [Fact]
    public async Task The_door_reads_an_unread_answer_in()
    {
        var admin = TestServices.NewOrganizationService(fx.App.Services, fx.AdminObjectId);
        var adminUser = (await TestServices.CallerAsync(fx.App.Services, fx.AdminObjectId)).UserId;
        await fx.App.Services.GetRequiredService<Xrmd.Metadata.SdkMessageCatalog>().EnsureAsync(default);
        var name = "s2i3b3b door " + Guid.NewGuid().ToString("N")[..8];
        var xaml = WorkflowTestHelper.Remove(WorkflowTestHelper.Replace(
            WorkflowTestHelper.Without(WorkflowFixtures.Xaml("realtime-create-update"), "UpdateStep2"),
            "\"Call the new customer\"", $"\"{name}\""), "<mxswa:SetEntityProperty Attribute=\"regardingobjectid\"[^>]*/>");
        var definition = WorkflowTestHelper.Realtime(name, xaml, "account") with
        {
            Mode = 0, OnDemand = true, OwnerId = new ModelRecordReference { LogicalName = "systemuser", Id = adminUser },
        };
        Guid? account = null;
        Guid? job = null;
        try
        {
            await WorkflowTestHelper.ActivateAsync(fx, admin, definition);
            account = await admin.CreateAsync(new Entity("account") { ["name"] = name });
            var request = new ModelRequest
            {
                Name = "ExecuteWorkflow", Parameters = { ["WorkflowId"] = definition.Id, ["EntityId"] = account },
            };

            var answer = await admin.ExecuteAsync(request);

            var mirror = SdkMirror.For(request);
            mirror.Should().NotBeNull("the door's request runs on a chain of its own");
            mirror!.IsUnread(answer).Should().BeFalse();
            mirror.TryGetSdk(answer, out var twin).Should().BeTrue();
            twin.Should().BeOfType<ExecuteWorkflowResponse>();
            answer.Name.Should().Be("ExecuteWorkflow");
            job = answer.Results["Id"].Should().BeOfType<Guid>().Subject;
            job.Should().Be(((ExecuteWorkflowResponse)twin!).Id).And.NotBe(Guid.Empty);
            Convert.ToInt64(await TestSql.ScalarAsync(fx.ConnectionString,
                "SELECT COUNT(*) FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", job))).Should().Be(1);
        }
        finally
        {
            if (job is { } jobId)
                await TestSql.ExecAsync(fx.ConnectionString, "DELETE FROM data.asyncoperation WHERE asyncoperationid = @id", ("@id", jobId));
            if (account is { } accountId) await admin.DeleteAsync("account", accountId);
            await WorkflowTestHelper.ClearAsync(fx);
        }
    }

    private static DefaultHttpContext ContextOf(Guid objectId) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", objectId.ToString())], "test")),
    };

    private static Guid UserOf(IOrganizationService service) =>
        service.Execute(new WhoAmIRequest()).Should().BeOfType<WhoAmIResponse>().Subject.UserId;
}
