using System.Globalization;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core;
using Xrmd.Security;
using Xrmd.Solution;
using static Xrmd.Integration.Tests.WebApiRecordProbeTests;
using ModelRequest = Xrmd.Model.Messages.Request;
using ModelResponse = Xrmd.Model.Messages.Response;
using Probe = Xrmd.Integration.Tests.WebApiComponentProbeTests;

namespace Xrmd.Integration.Tests;

/// <summary>
/// The model entry <see cref="MetadataOperations.ExecuteAsync(ModelRequest, Caller, DataSession?, CancellationToken)"/>
/// and the SDK member <see cref="MetadataOperationsSdk.ExecuteAsync(MetadataOperations, OrganizationRequest, Caller, DataSession?, CancellationToken)"/> answer,
/// refuse and leave the <c>solutioncomponent</c> rows alike for PublishXml, PublishAllXml, AddSolutionComponent and
/// RemoveSolutionComponent, on the components of <see cref="WebApiComponentProbeTests"/> (its table <c>new_f6c5bcomp</c> kept, its global
/// choice, web resource and process made per test), each input on fresh solutions (S.2f6c5b1, Decision 3). The test's own ids are
/// <c>d0d0d0d0-0000-4000-8000-000f6c5b{n:D4}</c>, 7000 to 7099.
/// </summary>
[Collection("xrmd")]
public sealed class MetadataWriteTwinTests(XrmdFixture fx)
{
    private const string Solution = Probe.Solution, Other = Probe.Other, Managed = Probe.Managed;

    private const int TableType = ComponentType.Entity, ColumnType = ComponentType.Attribute, ChoiceType = ComponentType.OptionSet,
        WebResource = ComponentType.WebResource, ProcessType = ComponentType.Workflow, Relationship = ComponentType.Relationship,
        EntityRelationship = ComponentType.EntityRelationship;

    private const string ParameterXml = "<importexportxml><entities><entity>" + Probe.Table + "</entity></entities></importexportxml>";

    private static OrganizationRequest Plain(string name, params (string Key, object? Value)[] parameters)
    {
        var request = new OrganizationRequest(name);
        foreach (var (key, value) in parameters) request[key] = value;
        return request;
    }

    private static OrganizationRequest Add(Guid id, int type, string solution = Solution, params (string Key, object? Value)[] more) =>
        Plain("AddSolutionComponent", [("ComponentId", id), ("ComponentType", type), ("SolutionUniqueName", solution), .. more]);

    private static OrganizationRequest Remove(Guid id, int type, string solution = Solution) =>
        Plain("RemoveSolutionComponent", ("ComponentId", id), ("ComponentType", type), ("SolutionUniqueName", solution));

    /// <summary>An input: the request, and what the solutions hold before the call (added through the SDK member as the administrator).</summary>
    private sealed record Input(string Label, Func<Probe.World, OrganizationRequest> Request, Func<Probe.World, OrganizationRequest[]>? Before = null);

    /// <summary>Every accepted input of the <c>organization service</c> section of <c>webapi-component-golden/answers.txt</c>, over the probe's component kinds (S.2f6c5b1, Decision 3).</summary>
    private static IEnumerable<Input> Inputs()
    {
        OrganizationRequest[] HeldWebResource(Probe.World w) => [Add(w.WebResourceId, WebResource)];
        yield return new("PublishXml, the typed request", _ => new PublishXmlRequest { ParameterXml = ParameterXml });
        yield return new("PublishAllXml, the typed request", _ => new PublishAllXmlRequest());
        yield return new("PublishXml, a plain request", _ => Plain("PublishXml", ("ParameterXml", ParameterXml)));
        yield return new("PublishXml, a plain request without ParameterXml", _ => Plain("PublishXml"));
        yield return new("PublishXml, ParameterXml empty", _ => Plain("PublishXml", ("ParameterXml", "")));
        yield return new("PublishXml, ParameterXml an Int32", _ => Plain("PublishXml", ("ParameterXml", 1)));
        yield return new("PublishAllXml, a plain request", _ => Plain("PublishAllXml"));
        yield return new("PublishAllXml, an unknown parameter", _ => Plain("PublishAllXml", ("Foo", 1)));
        yield return new("AddSolutionComponent, the typed request", w => new AddSolutionComponentRequest
            { ComponentId = w.WebResourceId, ComponentType = WebResource, SolutionUniqueName = Solution });
        yield return new("AddSolutionComponent, the typed request again", w => new AddSolutionComponentRequest
            { ComponentId = w.WebResourceId, ComponentType = WebResource, SolutionUniqueName = Solution }, HeldWebResource);
        yield return new("RemoveSolutionComponent, the typed request", w => new RemoveSolutionComponentRequest
            { ComponentId = w.WebResourceId, ComponentType = WebResource, SolutionUniqueName = Solution }, HeldWebResource);
        yield return new("AddSolutionComponent, the typed request of the process authoring", w => new AddSolutionComponentRequest
            { ComponentType = ProcessType, ComponentId = w.ProcessId, SolutionUniqueName = Solution, AddRequiredComponents = false });
        yield return new("RemoveSolutionComponent, a plain request of the process", w => Remove(w.ProcessId, ProcessType),
            w => [Add(w.ProcessId, ProcessType)]);
        yield return new("AddSolutionComponent, a plain request with every parameter", w => Add(w.WebResourceId, WebResource, Solution,
            ("AddRequiredComponents", true), ("DoNotIncludeSubcomponents", true), ("IncludedComponentSettingsValues", Array.Empty<string>())));
        yield return new("AddSolutionComponent, the typed request with every property", w => new AddSolutionComponentRequest
        {
            ComponentId = w.WebResourceId, ComponentType = WebResource, SolutionUniqueName = Solution, AddRequiredComponents = false,
            DoNotIncludeSubcomponents = true, IncludedComponentSettingsValues = [],
        });
        yield return new("AddSolutionComponent, IncludedComponentSettingsValues null", w => Add(w.WebResourceId, WebResource, Solution,
            ("IncludedComponentSettingsValues", null)));
        yield return new("AddSolutionComponent, IncludedComponentSettingsValues an empty List<string>", w => Add(w.WebResourceId, WebResource, Solution,
            ("IncludedComponentSettingsValues", new List<string>())));
        yield return new("AddSolutionComponent, AddRequiredComponents a string", w => Add(w.TableId, TableType, Solution, ("AddRequiredComponents", "true")));
        yield return new("AddSolutionComponent, DoNotIncludeSubcomponents an Int32", w => Add(w.TableId, TableType, Solution, ("DoNotIncludeSubcomponents", 1)));
        yield return new("AddSolutionComponent, an optional parameter in another casing", w => Add(w.TableId, TableType, Solution, ("addrequiredcomponents", true)));
        yield return new("AddSolutionComponent, an unknown parameter", w => Add(w.WebResourceId, WebResource, Solution, ("Foo", 1)));
        yield return new("AddSolutionComponent, the parameters in another order", w => Plain("AddSolutionComponent",
            ("SolutionUniqueName", Solution), ("ComponentType", WebResource), ("ComponentId", w.WebResourceId)));
        yield return new("AddSolutionComponent, the table", w => Add(w.TableId, TableType));
        yield return new("AddSolutionComponent, the table with AddRequiredComponents", w => Add(w.TableId, TableType, Solution, ("AddRequiredComponents", true)));
        yield return new("AddSolutionComponent, the table with DoNotIncludeSubcomponents", w => Add(w.TableId, TableType, Solution, ("DoNotIncludeSubcomponents", true)));
        yield return new("AddSolutionComponent, the table with both", w => Add(w.TableId, TableType, Solution,
            ("AddRequiredComponents", true), ("DoNotIncludeSubcomponents", true)));
        yield return new("AddSolutionComponent, the table again without DoNotIncludeSubcomponents", w => Add(w.TableId, TableType),
            w => [Add(w.TableId, TableType, Solution, ("DoNotIncludeSubcomponents", true))]);
        yield return new("RemoveSolutionComponent, the table added with its columns", w => Remove(w.TableId, TableType),
            w => [Add(w.TableId, TableType, Solution, ("AddRequiredComponents", true))]);
        yield return new("RemoveSolutionComponent, a column the table brought", w => Remove(w.TextId, ColumnType),
            w => [Add(w.TableId, TableType, Solution, ("AddRequiredComponents", true))]);
        yield return new("AddSolutionComponent, a column", w => Add(w.TextId, ColumnType));
        yield return new("AddSolutionComponent, the choice with AddRequiredComponents", w => Add(w.ChoiceId, ChoiceType, Solution, ("AddRequiredComponents", true)));
        yield return new("AddSolutionComponent, the web resource into the other solution", w => Add(w.WebResourceId, WebResource, Other), HeldWebResource);
        yield return new("AddSolutionComponent, ComponentType 3 (a relationship)", w => new AddSolutionComponentRequest
            { ComponentId = w.RelationshipId, ComponentType = Relationship, SolutionUniqueName = Solution });
        yield return new("RemoveSolutionComponent, ComponentType 3 (a relationship added as 10)", w => new RemoveSolutionComponentRequest
            { ComponentId = w.RelationshipId, ComponentType = Relationship, SolutionUniqueName = Solution }, w => [Add(w.RelationshipId, EntityRelationship)]);
        foreach (var name in new[] { "publishxml", "PUBLISHALLXML", "publishallxml" })
            yield return new(name + ", the name in another casing", _ => name == "publishxml" ? Plain(name, ("ParameterXml", ParameterXml)) : Plain(name));
        foreach (var name in new[] { "addSolutionComponent", "addsolutioncomponent" })
            yield return new(name + ", the name in another casing", w => Plain(name, ("ComponentId", w.WebResourceId), ("ComponentType", WebResource),
                ("SolutionUniqueName", Solution)));
        foreach (var name in new[] { "removesolutioncomponent", "REMOVESOLUTIONCOMPONENT" })
            yield return new(name + ", the name in another casing", w => Plain(name, ("ComponentId", w.WebResourceId), ("ComponentType", WebResource),
                ("SolutionUniqueName", Solution)), HeldWebResource);
    }

    /// <summary>
    /// For each input, on fresh solutions each time: the SDK member (given a copy of the request) and the model entry (given the request
    /// read in, <see cref="SdkMirror.In(OrganizationRequest)"/>) give the same answer (the model entry's name, keys, values and CLR types
    /// against <see cref="SdkMessages.ToModel(OrganizationResponse)"/> of the SDK answer) and leave the same <c>solutioncomponent</c> rows;
    /// without a session, then in a caller's session committed and in one rolled back (S.2f6c5b1, Decision 3).
    /// </summary>
    [Fact]
    public async Task Component_twins_agree()
    {
        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 7000, 7099);
        await world.ForgetRangeAsync();
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var caller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        var count = 0;
        try
        {
            var baseline = await OrganizationComponentDoorTests.ArrangeComponentsAsync(kit, world);
            var solutions = new[] { world.Take(Solution), world.Take(Other), world.Take(Managed) };
            var memberOid = await world.UserAsync("member", "f6c5b twin member", Probe.MemberPrivileges);
            var member = await TestServices.CallerAsync(kit.Services, memberOid);
            var inputs = Inputs().ToList();
            foreach (var (who, by) in new[] { (caller, ""), (member, ", a member with the privileges") })
                foreach (var mode in new[] { "no session", "a caller's session committed", "a caller's session rolled back" })
                    foreach (var input in inputs)
                    {
                        if (who == member && mode != "no session") continue;
                        var label = input.Label + by + ", " + mode;
                        var sdk = await RunAsync(kit, world, solutions, baseline, input, mode, async (request, session) =>
                        {
                            var response = await metadata.ExecuteAsync(request, who, session, CancellationToken.None);
                            return Answer(response.ToModel());
                        });
                        var model = await RunAsync(kit, world, solutions, baseline, input, mode, async (request, session) =>
                            Answer(await metadata.ExecuteAsync(new SdkMirror().In(request)!, who, session, CancellationToken.None)));
                        model.Should().Be(sdk, label);
                        sdk.Should().NotStartWith("fault", label);
                        count++;
                    }
        }
        finally
        {
            await world.ForgetAsync();
        }
        count.Should().Be(Inputs().Count() * 4, "every input ran");
    }

    /// <summary>
    /// A null request or caller, a missing parameter, a value of the wrong CLR type, an empty <c>SolutionUniqueName</c>, a non-empty
    /// <c>IncludedComponentSettingsValues</c>, an unknown solution and component, the managed solution, a removal from <c>Default</c>, an
    /// unsupported type, a member without the privileges and a session without a transaction: the SDK member and the model entry throw the
    /// same exception type, code, status and text and leave the same rows. The model entry refuses a name it does not take with its own
    /// <see cref="NotSupportedException"/> (a read, <c>WhoAmI</c>); <see cref="MetadataOperations.IsModelMessage"/> takes the four names in
    /// any casing, as it takes every write message (S.2f6c5b1, Decision 3; S.2f6d1, Decision 3).
    /// </summary>
    [Fact]
    public async Task Component_twins_refuse_alike()
    {
        MetadataOperations.IsModelMessage("PublishXml").Should().BeTrue();
        foreach (var name in Probe.Messages.Concat(["publishxml", "PUBLISHALLXML", "addSolutionComponent", "REMOVESOLUTIONCOMPONENT", "removesolutioncomponent"]))
            MetadataOperations.IsModelMessage(name).Should().BeTrue(name);
        foreach (var name in new[] { "RetrieveEntity", "RetrieveAllEntities", "WhoAmI", null, "", "AddSolutionComponents" })
            MetadataOperations.IsModelMessage(name).Should().BeFalse(name ?? "null");

        await using var kit = await Probe.StartAsync(fx);
        var world = new Probe.World(kit, 7000, 7099);
        await world.ForgetRangeAsync();
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var caller = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        try
        {
            var baseline = await OrganizationComponentDoorTests.ArrangeComponentsAsync(kit, world);
            var solutions = new[] { world.Take(Solution), world.Take(Other), world.Take(Managed) };
            var readerOid = await world.UserAsync("member without the privileges", "f6c5b twin reader", Probe.ReaderPrivileges);
            var reader = await TestServices.CallerAsync(kit.Services, readerOid);

            foreach (var name in new[] { "RetrieveEntity", "RetrieveOptionSet", "RetrieveAllEntities", "WhoAmI" })
            {
                var call = () => metadata.ExecuteAsync(new ModelRequest { Name = name }, caller, null, CancellationToken.None);
                (await call.Should().ThrowExactlyAsync<NotSupportedException>(name)).Which.Message.Should().Be(
                    $"Request '{name}' is not a metadata message the model entry takes yet: use the SDK member (S.2f6c5b1, Decision 3).");
            }
            var nulls = new[]
            {
                await FaultOfAsync(() => metadata.ExecuteAsync((OrganizationRequest)null!, caller, null, CancellationToken.None)),
                await FaultOfAsync(() => metadata.ExecuteAsync((ModelRequest)null!, caller, null, CancellationToken.None)),
                await FaultOfAsync(() => metadata.ExecuteAsync(new PublishAllXmlRequest(), null!, null, CancellationToken.None)),
                await FaultOfAsync(() => metadata.ExecuteAsync(new ModelRequest { Name = "PublishAllXml" }, null!, null, CancellationToken.None)),
            };
            nulls.Should().OnlyContain(n => n.StartsWith(nameof(ArgumentNullException), StringComparison.Ordinal));
            nulls[0].Should().Be(nulls[1]);
            nulls[2].Should().Be(nulls[3]);

            var cases = new List<(string Label, Func<Probe.World, OrganizationRequest> Request, Caller Who)>();
            void Case(string label, Func<Probe.World, OrganizationRequest> request, Caller? who = null) => cases.Add((label, request, who ?? caller));
            foreach (var message in new[] { "AddSolutionComponent", "RemoveSolutionComponent" })
            {
                (string Name, Func<Probe.World, object?> Valid, object? Other, string OtherText)[] parameters =
                [
                    ("ComponentId", w => w.WebResourceId, "d0d0d0d0-0000-4000-8000-000f6c5b7099", "a string"),
                    ("ComponentType", _ => WebResource, (long)WebResource, "an Int64"),
                    ("SolutionUniqueName", _ => Solution, 1, "an Int32"),
                ];
                foreach (var p in parameters)
                {
                    Case($"{message}, {p.Name} missing", w => Plain(message, [.. parameters.Where(q => q != p).Select(q => (q.Name, q.Valid(w)))]));
                    Case($"{message}, {p.Name} null", w => Plain(message, [.. parameters.Select(q => (q.Name, q == p ? null : q.Valid(w)))]));
                    Case($"{message}, {p.Name} {p.OtherText}", w => Plain(message, [.. parameters.Select(q => (q.Name, q == p ? p.Other : q.Valid(w)))]));
                    Case($"{message}, {p.Name} in another casing", w => Plain(message,
                        [.. parameters.Select(q => (q == p ? q.Name.ToLowerInvariant() : q.Name, q.Valid(w)))]));
                }
                Case(message + ", no parameter", _ => Plain(message));
                Case(message + ", SolutionUniqueName empty", w => Plain(message, ("ComponentId", w.WebResourceId), ("ComponentType", WebResource), ("SolutionUniqueName", "")));
                Case(message + ", an unknown solution", w => Plain(message, ("ComponentId", w.WebResourceId), ("ComponentType", WebResource), ("SolutionUniqueName", "f6c5bnosuch")));
                Case(message + ", the managed solution", w => Plain(message, ("ComponentId", w.WebResourceId), ("ComponentType", WebResource), ("SolutionUniqueName", Managed)));
                Case(message + ", an unknown component", w => Plain(message, ("ComponentId", w.UnknownId), ("ComponentType", WebResource), ("SolutionUniqueName", Solution)));
                Case(message + ", an unsupported type", w => Plain(message, ("ComponentId", w.WebResourceId), ("ComponentType", 300), ("SolutionUniqueName", Solution)));
                Case(message + ", a member without the privileges", w => Plain(message, ("ComponentId", w.WebResourceId), ("ComponentType", WebResource),
                    ("SolutionUniqueName", Solution)), reader);
            }
            Case("AddSolutionComponent, IncludedComponentSettingsValues not empty", w => new AddSolutionComponentRequest
                { ComponentId = w.WebResourceId, ComponentType = WebResource, SolutionUniqueName = Solution, IncludedComponentSettingsValues = ["x"] });
            Case("AddSolutionComponent, IncludedComponentSettingsValues a List<string> not empty", w => Add(w.WebResourceId, WebResource, Solution,
                ("IncludedComponentSettingsValues", new List<string> { "x" })));
            Case("AddSolutionComponent, an unknown id of a table", w => Add(w.UnknownId, TableType));
            Case("AddSolutionComponent, the web resource as a table", w => Add(w.WebResourceId, TableType));
            Case("AddSolutionComponent, the process activation", w => Add(w.ActivationId, ProcessType));
            Case("AddSolutionComponent, a column with AddRequiredComponents", w => Add(w.TextId, ColumnType, Solution, ("AddRequiredComponents", true)));
            Case("AddSolutionComponent, the process with AddRequiredComponents", w => Add(w.ProcessId, ProcessType, Solution, ("AddRequiredComponents", true)));
            Case("RemoveSolutionComponent, Default", w => Remove(w.WebResourceId, WebResource, "Default"));
            Case("RemoveSolutionComponent, a component the solution does not hold", w => Remove(w.ChoiceId, ChoiceType));
            Case("PublishXml, a member without the privileges", _ => new PublishXmlRequest { ParameterXml = ParameterXml }, reader);
            Case("PublishAllXml, a member without the privileges", _ => new PublishAllXmlRequest(), reader);

            foreach (var (label, request, who) in cases)
            {
                var input = new Input(label, request);
                var sdk = await RunAsync(kit, world, solutions, baseline, input, "no session", async (r, s) =>
                    Answer((await metadata.ExecuteAsync(r, who, s, CancellationToken.None)).ToModel()));
                var model = await RunAsync(kit, world, solutions, baseline, input, "no session", async (r, s) =>
                    Answer(await metadata.ExecuteAsync(new SdkMirror().In(r)!, who, s, CancellationToken.None)));
                sdk.Should().StartWith("fault", label);
                model.Should().Be(sdk, label);
            }
            foreach (var message in Probe.Messages)
            {
                var input = new Input(message + ", a session without a transaction", w => message switch
                {
                    "PublishXml" => new PublishXmlRequest { ParameterXml = ParameterXml },
                    "PublishAllXml" => new PublishAllXmlRequest(),
                    "AddSolutionComponent" => Add(w.WebResourceId, WebResource),
                    _ => Remove(w.WebResourceId, WebResource),
                }, message == "RemoveSolutionComponent" ? w => [Add(w.WebResourceId, WebResource)] : null);
                var sdk = await RunAsync(kit, world, solutions, baseline, input, "a session without a transaction", async (r, s) =>
                    Answer((await metadata.ExecuteAsync(r, caller, s, CancellationToken.None)).ToModel()));
                var model = await RunAsync(kit, world, solutions, baseline, input, "a session without a transaction", async (r, s) =>
                    Answer(await metadata.ExecuteAsync(new SdkMirror().In(r)!, caller, s, CancellationToken.None)));
                sdk.Should().StartWith("fault: InvalidOperationException", input.Label);
                model.Should().Be(sdk, input.Label);
            }
        }
        finally
        {
            await world.ForgetAsync();
        }
    }

    // ==== a run ======================================================================================================================

    /// <summary>
    /// One run of <paramref name="input"/> on fresh solutions: the solutions made, what they hold before the call added as the
    /// administrator, then the call (with no session, in a caller's session committed or rolled back, or in a session without a
    /// transaction), then the answer or the fault and the <c>solutioncomponent</c> rows, normalised; the solutions and every row the run
    /// left removed after it.
    /// </summary>
    private async Task<string> RunAsync(CoreScenarioKit kit, Probe.World world, Guid[] solutions, HashSet<Guid> baseline, Input input, string mode,
        Func<OrganizationRequest, DataSession?, Task<string>> call)
    {
        var metadata = kit.Services.GetRequiredService<MetadataOperations>();
        var admin = await TestServices.CallerAsync(kit.Services, fx.AdminObjectId);
        await OrganizationComponentDoorTests.SolutionsAsync(kit, world, solutions);
        try
        {
            foreach (var before in input.Before?.Invoke(world) ?? [])
                await metadata.ExecuteAsync(before, admin, null, CancellationToken.None);
            var request = input.Request(world);
            string answer;
            if (mode == "no session")
                answer = await OutcomeAsync(() => call(request, null));
            else
            {
                await using var conn = await TestProvider.OpenAsync(kit.ConnectionString);
                if (mode == "a session without a transaction")
                    answer = await OutcomeAsync(() => call(request, new DataSession(conn, null)));
                else
                {
                    await using var tx = await conn.BeginTransactionAsync();
                    var session = new DataSession(conn, tx);
                    answer = await OutcomeAsync(() => call(request, session));
                    if (mode == "a caller's session committed" && !answer.StartsWith("fault", StringComparison.Ordinal))
                    {
                        await tx.CommitAsync();
                        session.Committed();
                    }
                    else
                    {
                        await tx.RollbackAsync();
                        session.RolledBack();
                    }
                }
            }
            return kit.Normalize(answer + "\n" + await world.RowsAsync());
        }
        finally
        {
            await OrganizationComponentDoorTests.DropSolutionsAsync(kit, world, solutions, baseline);
        }
    }

    /// <summary>The model answer: its name, then each result in order with its CLR type and value.</summary>
    private static string Answer(ModelResponse response) =>
        "answer " + (response.Name ?? "(null)") + string.Concat(response.Results.Select(r =>
            "; " + r.Key + "=" + (r.Value is null ? "null" : r.Value.GetType().Name + ":" + Convert.ToString(r.Value, CultureInfo.InvariantCulture))));

    private static async Task<string> FaultOfAsync<T>(Func<Task<T>> call)
    {
        try
        {
            await call();
            return "no fault";
        }
        catch (Exception ex)
        {
            return FaultText(Unwrap(ex));
        }
    }

    private static async Task<string> OutcomeAsync(Func<Task<string>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex)
        {
            return "fault: " + FaultText(Unwrap(ex));
        }
    }
}
