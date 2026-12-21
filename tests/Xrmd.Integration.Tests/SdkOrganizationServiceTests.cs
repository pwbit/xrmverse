using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Core;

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
}
