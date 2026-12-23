using System.Runtime.Serialization;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Query;
using Xrmd.Model.Serialization;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Tests.Sdk;
using Xrmd.Pipeline.Webhooks;
using MR = Xrmd.Model.Records;

namespace Xrmd.Pipeline.Tests.Sandbox;

/// <summary>
/// The model chain edge (S.2i3c2, Decision 3), member by member against today's SDK edge: each value the model edge builds is the
/// one the SDK edge's result reads into the model as, and the members with nothing to do answer the model reading.
/// </summary>
public sealed class ModelChainEdgeTests : IDisposable
{
    private readonly WebhookSender _sender = new(new PipelineOptions { WebhookTimeout = TimeSpan.FromSeconds(10) },
        NullLogger<WebhookSender>.Instance);
    private readonly SdkChainEdge _sdk;
    private readonly ModelChainEdge _model = new();

    public ModelChainEdgeTests() => _sdk = new SdkChainEdge(_sender);

    public void Dispose() => _sender.Dispose();

    private static InvocationContext Invocation() =>
        new(new Caller(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), 1, null, null, Guid.NewGuid());

    private static void Same(object? expected, object? actual) => DeepEqual.AssertStrict(expected, actual);

    // ---- the answers of stage 30 ----------------------------------------------------------------------------------------

    [Fact]
    public void Shells_read_in_as_the_sdk_shells()
    {
        var sdkChain = _sdk.NewChain();
        var chain = _model.NewChain();
        var id = Guid.NewGuid();

        Same(_sdk.ReadIn(sdkChain, _sdk.CustomActionResponse(sdkChain, "new_twinAction")), _model.CustomActionResponse(chain, "new_twinAction"));
        Same(_sdk.ReadIn(sdkChain, _sdk.ExecuteWorkflowResponse(sdkChain, id)), _model.ExecuteWorkflowResponse(chain, id));
        foreach (var created in new[] { true, false })
            Same(_sdk.ReadIn(sdkChain, _sdk.UpsertResponse(sdkChain, created, "account", id)), _model.UpsertResponse(chain, created, "account", id));
        Same(_sdk.ReadIn(sdkChain, _sdk.SetStateResponse(sdkChain)), _model.SetStateResponse(chain));

        foreach (var answer in new[]
                 {
                     _model.CustomActionResponse(chain, "a"), _model.ExecuteWorkflowResponse(chain, id),
                     _model.UpsertResponse(chain, true, "account", id), _model.SetStateResponse(chain),
                 })
        {
            _model.IsUnread(chain, answer).Should().BeFalse();
            _model.ReadIn(chain, answer).Should().BeSameAs(answer);
            _model.ReadAnswer(new Request { Name = "x" }, answer).Should().BeSameAs(answer);
        }
    }

    [Theory]
    [InlineData("CreateMultiple")]
    [InlineData("createmultiple")]
    [InlineData("UpdateMultiple")]
    [InlineData("UpsertMultiple")]
    [InlineData("DeleteMultiple")]
    public void Bulk_responses_read_in_as_the_sdk_ones(string message)
    {
        var sdkChain = (SdkMirror)_sdk.NewChain();
        var chain = _model.NewChain();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var (sdkSingles, singles) = Singles(sdkChain, chain, message, ids);

        var sdkAnswer = _sdk.ReadIn(sdkChain, _sdk.BulkResponse(sdkChain, message, sdkSingles));
        var answer = _model.BulkResponse(chain, message, singles);

        answer.Name.Should().Be(sdkAnswer.Name);
        answer.Results.Keys.Should().Equal(sdkAnswer.Results.Keys);
        if (sdkAnswer.Results.TryGetValue("Results", out var upserts))
        {
            // The SDK mirror reads the array in as it is (each element an SDK response): the model array holds each element read in.
            var expected = ((Array)upserts!).Cast<OrganizationResponse>().Select(e => new SdkMirror().In(e)).ToArray();
            var actual = answer.Results["Results"].Should().BeOfType<Response[]>().Subject;
            Same(expected, actual);
            actual[0].Should().BeSameAs(singles[0], "the inner run's own answer");
        }
        else
        {
            Same(sdkAnswer, answer);
        }
    }

    [Theory]
    [InlineData("CreateMultiple")]
    [InlineData("UpdateMultiple")]
    [InlineData("UpsertMultiple")]
    [InlineData("DeleteMultiple")]
    public void A_bulk_target_that_did_not_run_answers_as_on_the_sdk_edge(string message)
    {
        var sdkChain = (SdkMirror)_sdk.NewChain();
        var chain = _model.NewChain();
        var (sdkSingles, singles) = Singles(sdkChain, chain, message, [Guid.NewGuid()]);
        Response?[] sdkWithNull = [.. sdkSingles, null];
        Response?[] withNull = [.. singles, null];

        Exception? sdkFault = null, fault = null;
        Response? sdkAnswer = null, answer = null;
        try { sdkAnswer = _sdk.ReadIn(sdkChain, _sdk.BulkResponse(sdkChain, message, sdkWithNull)); } catch (Exception ex) { sdkFault = ex; }
        try { answer = _model.BulkResponse(chain, message, withNull); } catch (Exception ex) { fault = ex; }

        (fault?.GetType()).Should().Be(sdkFault?.GetType());
        if (sdkFault is not null) return;
        if (sdkAnswer!.Results.TryGetValue("Results", out var upserts))
            Same(((Array)upserts!).Cast<OrganizationResponse>().Select(e => new SdkMirror().In(e)).ToArray(), answer!.Results["Results"]);
        else
            Same(sdkAnswer, answer);
    }

    /// <summary>The inner answers of <paramref name="message"/> on each edge, as the inner runs give them.</summary>
    private (Response?[] Sdk, Response?[] Model) Singles(SdkMirror sdkChain, IChainMirror chain, string message, Guid[] ids)
    {
        var sdk = new List<Response?>();
        var model = new List<Response?>();
        foreach (var id in ids)
        {
            switch (message.ToLowerInvariant())
            {
                case "createmultiple":
                    sdk.Add(sdkChain.Shell(new CreateResponse { ResponseName = "Create", Results = { ["id"] = id } }));
                    model.Add(new Response { Name = "Create", Results = { ["id"] = id } });
                    break;
                case "upsertmultiple":
                    sdk.Add(_sdk.UpsertResponse(sdkChain, true, "account", id));
                    model.Add(_model.UpsertResponse(chain, true, "account", id));
                    // A single that is no Upsert answer is copied into one.
                    sdk.Add(sdkChain.Shell(new CreateResponse { ResponseName = "Create", Results = { ["id"] = id } }));
                    model.Add(new Response { Name = "Create", Results = { ["id"] = id } });
                    break;
                case "updatemultiple":
                    sdk.Add(sdkChain.Shell(new UpdateResponse { ResponseName = "Update" }));
                    model.Add(new Response { Name = "Update" });
                    break;
                default:
                    sdk.Add(sdkChain.Shell(new DeleteResponse { ResponseName = "Delete" }));
                    model.Add(new Response { Name = "Delete" });
                    break;
            }
        }
        return ([.. sdk], [.. model]);
    }

    // ---- SetState -------------------------------------------------------------------------------------------------------

    private static Request SetState(object? moniker, object? state, object? status)
    {
        var request = new Request { Name = "SetState", RequestId = Guid.NewGuid() };
        if (moniker is not null) request.Parameters["EntityMoniker"] = moniker;
        if (state is not null) request.Parameters["State"] = state;
        if (status is not null) request.Parameters["Status"] = status;
        return request;
    }

    /// <summary>The Update a model SetState request runs as on <paramref name="edge"/>, crossed in.</summary>
    private static Request UpdateOf(IChainEdge edge, Request setState)
    {
        var (chain, entry) = edge.ModelEntry(setState, Invocation());
        return edge.CrossIn(chain, edge.SetStateUpdate(entry));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-1)]
    public void SetState_update_is_the_sdk_one_read_in(int status)
    {
        var id = Guid.NewGuid();
        Request Make() => SetState(new MR.RecordReference { LogicalName = "account", Id = id, Name = "n" }, new MR.ChoiceValue(1),
            new MR.ChoiceValue(status));
        var sdkRequest = Make();
        var request = Make();
        request.RequestId = sdkRequest.RequestId;

        var sdkUpdate = UpdateOf(_sdk, sdkRequest);
        var update = UpdateOf(_model, request);

        Same(sdkUpdate, update);
        AuditActionHint.Of(update).Should().Be(Xrmd.Audit.AuditActions.SetState).And.Be(AuditActionHint.Of(sdkUpdate));
        var target = (MR.Record)update["Target"]!;
        target["statecode"].Should().BeSameAs(request["State"]);
        ((MR.Record)sdkUpdate["Target"]!)["statecode"].Should().BeSameAs(sdkRequest["State"], "the SDK edge keeps the instance too");
        if (status != -1) target["statuscode"].Should().BeSameAs(request["Status"]);
        target.Contains("statuscode").Should().Be(status != -1);
    }

    public static IEnumerable<object?[]> SetStateRefusals()
    {
        var moniker = new MR.RecordReference { LogicalName = "account", Id = Guid.NewGuid() };
        var choice = new MR.ChoiceValue(1);
        yield return [null, choice, choice];
        yield return [new MR.Record("account", Guid.NewGuid()), choice, choice];
        yield return [moniker, null, choice];
        yield return [moniker, 1, choice];
        yield return [moniker, choice, null];
        yield return [moniker, choice, "2"];
    }

    [Theory]
    [MemberData(nameof(SetStateRefusals))]
    public void SetState_refusals_are_the_sdk_ones(object? moniker, object? state, object? status)
    {
        var sdkFault = ((Action)(() => UpdateOf(_sdk, SetState(moniker, state, status)))).Should().ThrowExactly<XrmdFaultException>().Which;
        var fault = ((Action)(() => UpdateOf(_model, SetState(moniker, state, status)))).Should().ThrowExactly<XrmdFaultException>().Which;

        fault.Message.Should().Be(sdkFault.Message);
        fault.ErrorCode.Should().Be(sdkFault.ErrorCode);
        fault.HttpStatus.Should().Be(400).And.Be(sdkFault.HttpStatus);
    }

    // ---- custom API completion ------------------------------------------------------------------------------------------

    /// <summary>A value of each custom API type, and one of another type.</summary>
    public static IEnumerable<object?[]> CustomApiValues()
    {
        var id = Guid.NewGuid();
        yield return [CustomApiType.Boolean, true, "true"];
        yield return [CustomApiType.DateTime, new DateTime(2026, 12, 22, 1, 2, 3, DateTimeKind.Utc), "2026-12-22"];
        yield return [CustomApiType.Decimal, 1.5m, 1.5d];
        yield return [CustomApiType.Entity, new MR.Record("account", id) { ["name"] = "n" }, new MR.RecordReference { LogicalName = "account", Id = id }];
        yield return [CustomApiType.EntityCollection, new MR.RecordCollection { EntityName = "account", Records = { new MR.Record("account", id) } },
            new MR.Record("account", id)];
        yield return [CustomApiType.EntityReference, new MR.RecordReference { LogicalName = "account", Id = id }, new MR.Record("account", id)];
        yield return [CustomApiType.Float, 1.5d, 1.5m];
        yield return [CustomApiType.Integer, 3, new MR.ChoiceValue(3)];
        yield return [CustomApiType.Money, new MR.MoneyValue(2m), 2m];
        yield return [CustomApiType.Picklist, new MR.ChoiceValue(1), 1];
        yield return [CustomApiType.String, "s", 1];
        yield return [CustomApiType.StringArray, new[] { "a", "b" }, new[] { 1, 2 }];
        yield return [CustomApiType.Guid, id, id.ToString()];
    }

    private static CustomApiDefinition Api(CustomApiType type) =>
        new(Guid.NewGuid(), "new_twinApi", 0, null, false, false, 0, null, null, [],
            [new CustomApiField("P", type, null, false), new CustomApiField("Q", CustomApiType.String, null, false),
                new CustomApiField("R", type, null, true)]);

    private (ParameterBag Bag, SortedSet<string> Dropped) Complete(IChainEdge edge, CustomApiDefinition api, Func<ParameterBag> outputs)
    {
        var bag = outputs();
        var dropped = new SortedSet<string>(StringComparer.Ordinal);
        edge.CompleteCustomApi(edge.NewChain(), api, bag, dropped);
        return (bag, dropped);
    }

    [Theory]
    [MemberData(nameof(CustomApiValues))]
    public void Custom_api_completion_is_the_sdk_one(CustomApiType type, object right, object wrong)
    {
        var api = Api(type);
        // Undeclared keys before and after a declared one, two declared ones missing: the order is the SDK edge's.
        ParameterBag Outputs() => new() { ["A"] = "undeclared", ["P"] = right, ["B"] = 7 };
        var (sdkBag, sdkDropped) = Complete(_sdk, api, Outputs);
        var (bag, dropped) = Complete(_model, api, Outputs);

        bag.Keys.Should().Equal(sdkBag.Keys);
        Same(sdkBag, bag);
        bag["P"].Should().BeSameAs(right).And.BeSameAs(sdkBag["P"]);
        dropped.Should().Equal(sdkDropped).And.Equal("A", "B");

        // Nothing given: every declared property at its default.
        var (sdkEmpty, _) = Complete(_sdk, api, () => []);
        var (empty, _) = Complete(_model, api, () => []);
        empty.Keys.Should().Equal(sdkEmpty.Keys);
        Same(sdkEmpty, empty);

        // A value of another type, and null: today's fault, naming the same type.
        foreach (var value in new[] { wrong, null })
        {
            Exception? sdkFault = null, fault = null;
            try { Complete(_sdk, api, () => new ParameterBag { ["P"] = value }); } catch (Exception ex) { sdkFault = ex; }
            try { Complete(_model, api, () => new ParameterBag { ["P"] = value }); } catch (Exception ex) { fault = ex; }
            (fault?.GetType()).Should().Be(sdkFault?.GetType());
            fault?.Message.Should().Be(sdkFault!.Message);
            if (fault is XrmdFaultException f) f.HttpStatus.Should().Be(((XrmdFaultException)sdkFault!).HttpStatus);
            if (value is not null) fault.Should().BeOfType<XrmdFaultException>();
        }
    }

    // ---- ids, core, images -----------------------------------------------------------------------------------------------

    /// <summary>A core that answers <see cref="Answer"/> and reads <see cref="Image"/>; it records the request and the call it got.</summary>
    private sealed class FakeCore : IPipelineCore
    {
        public Response Answer { get; set; } = new() { Name = "Create" };
        public Func<MR.Record?> Image { get; set; } = () => null;
        public (Request Request, CoreCall Call)? Got { get; private set; }

        public Task<Response> ExecuteCoreAsync(Request request, CoreCall call, CancellationToken ct)
        {
            Got = (request, call);
            return Task.FromResult(Answer);
        }

        public bool IsCoreMessage(string messageName) => false;
        public IReadOnlyCollection<string> WrittenEntities(Request request) => [];
        public bool IsNonPipelineMessage(string messageName) => false;
        public Task<Response> ExecuteNonPipelineAsync(Request request, Caller caller, DataSession session, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> LockExistsAsync(MR.RecordReference target, DataSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<MR.Record?> RetrieveImageAsync(MR.RecordReference target, string[]? attributes, DataSession session, CancellationToken ct) =>
            Task.FromResult(Image());
        public Task<Caller> ResolveUserAsync(Guid systemUserId, DataSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> SystemUserIdAsync(DataSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<(Guid Id, string Name)> OrganizationAsync(DataSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PluginTraceLogSettingAsync(DataSession session, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Ids_are_read_on_the_model_answer()
    {
        var id = Guid.NewGuid();
        foreach (var answer in new Func<Response>[]
                 {
                     () => new Response { Name = "Create", Results = { ["id"] = id } },
                     () => new Response { Name = "Create" },
                     () => new Response { Name = "Create", Results = { ["id"] = id.ToString() } },
                     () => new Response { Name = "Upsert", Results = { ["Target"] = new MR.RecordReference { LogicalName = "account", Id = id } } },
                     () => new Response { Name = "CreateMultiple", Results = { ["Ids"] = new[] { id } } },
                     () => new Response { Name = "CreateMultiple", Results = { ["Ids"] = "x" } },
                 })
        {
            var sdkChain = _sdk.NewChain();
            var chain = _model.NewChain();
            var request = new Request { Name = "Create" };
            var call = new CoreCall(new Caller(Guid.NewGuid(), Guid.NewGuid()), null!);
            var sdkCore = new FakeCore { Answer = answer() };
            var core = new FakeCore { Answer = answer() };
            var sdkAnswer = await _sdk.CoreAsync(sdkChain, sdkCore, request, call, CancellationToken.None);
            var modelAnswer = await _model.CoreAsync(chain, core, request, call, CancellationToken.None);

            modelAnswer.Should().BeSameAs(core.Answer);
            core.Got!.Value.Request.Should().BeSameAs(request);
            core.Got!.Value.Call.Should().BeSameAs(call);
            _model.CreatedId(chain, modelAnswer).Should().Be(_sdk.CreatedId(sdkChain, sdkAnswer));
            _model.UpsertedId(chain, modelAnswer).Should().Be(_sdk.UpsertedId(sdkChain, sdkAnswer));
            Same(_sdk.CreatedIds(sdkChain, sdkAnswer), _model.CreatedIds(chain, modelAnswer));
        }

        var upsertSdkChain = _sdk.NewChain();
        var upsertChain = _model.NewChain();
        _model.UpsertedId(upsertChain, _model.UpsertResponse(upsertChain, false, "account", id))
            .Should().Be(_sdk.UpsertedId(upsertSdkChain, _sdk.UpsertResponse(upsertSdkChain, false, "account", id))).And.Be(id);
        var bulkSdkChain = (SdkMirror)_sdk.NewChain();
        var bulkChain = _model.NewChain();
        _model.CreatedIds(bulkChain, _model.BulkResponse(bulkChain, "CreateMultiple", [new Response { Name = "Create", Results = { ["id"] = id } }]))
            .Should().Equal(_sdk.CreatedIds(bulkSdkChain, _sdk.BulkResponse(bulkSdkChain, "CreateMultiple",
                [bulkSdkChain.Shell(new CreateResponse { ResponseName = "Create", Results = { ["id"] = id } })]))!);
        _model.CreatedIds(bulkChain, null).Should().BeNull();
        _sdk.CreatedIds(bulkSdkChain, null).Should().BeNull();
    }

    private static MR.Record ImageRecord(Guid id) => new("account", id)
    {
        Attributes =
        {
            ["name"] = "Twin", ["statecode"] = new MR.ChoiceValue(0), ["revenue"] = new MR.MoneyValue(12.5m),
            ["primarycontactid"] = new MR.RecordReference { LogicalName = "contact", Id = Guid.NewGuid(), Name = "Ann" },
        },
        FormattedValues = { ["statecode"] = "Active", ["revenue"] = "$12.50", ["other"] = "x" },
        RowVersion = "42",
        KeyAttributes = { ["accountnumber"] = "A-1" },
    };

    public static IEnumerable<object?[]> Projections() =>
    [
        [null], [new[] { "name", "statecode" }], [new[] { "revenue", "missing" }], [Array.Empty<string>()],
    ];

    [Theory]
    [MemberData(nameof(Projections))]
    public async Task Images_project_as_the_sdk_edge(string[]? attributes)
    {
        var record = ImageRecord(Guid.NewGuid());
        var core = new FakeCore { Image = () => record };
        var sdkChain = _sdk.NewChain();
        var chain = _model.NewChain();
        var reference = new MR.RecordReference { LogicalName = "account", Id = record.Id };

        var sdkImage = await _sdk.ImageAsync(sdkChain, core, reference, attributes, null!, CancellationToken.None);
        var image = await _model.ImageAsync(chain, core, reference, attributes, null!, CancellationToken.None);

        image.Should().BeSameAs(record).And.BeSameAs(sdkImage);
        _model.HasTwin(chain, image!).Should().BeTrue().And.Be(_sdk.HasTwin(sdkChain, sdkImage!));
        _model.HasTwin(_model.NewChain(), image!).Should().BeFalse("an image belongs to the chain that read it");
        _model.HasTwin(chain, ImageRecord(record.Id)).Should().BeFalse().And.Be(_sdk.HasTwin(sdkChain, ImageRecord(record.Id)));

        var sdkProjection = _sdk.ProjectImage(sdkChain, sdkImage!, attributes);
        var projection = _model.ProjectImage(chain, image!, attributes);

        Same(sdkProjection, projection);
        projection.Should().NotBeSameAs(image);
        foreach (var (name, value) in projection.Attributes)
        {
            value.Should().BeSameAs(record[name]);
            sdkProjection[name].Should().BeSameAs(record[name], "the SDK edge's projection reads in the image's own instances");
        }
        _model.IsPlainTwin(chain, projection).Should().BeTrue().And.Be(_sdk.IsPlainTwin(sdkChain, sdkProjection));
    }

    [Fact]
    public async Task A_missing_image_is_null_as_on_the_sdk_edge()
    {
        var core = new FakeCore();
        var reference = new MR.RecordReference { LogicalName = "account", Id = Guid.NewGuid() };
        (await _model.ImageAsync(_model.NewChain(), core, reference, null, null!, CancellationToken.None)).Should().BeNull();
        (await _sdk.ImageAsync(_sdk.NewChain(), core, reference, null, null!, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Project_image_refuses_a_record_the_chain_did_not_read()
    {
        var record = ImageRecord(Guid.NewGuid());
        var chain = _model.NewChain();
        await _model.ImageAsync(chain, new FakeCore { Image = () => record }, new MR.RecordReference { LogicalName = "account", Id = record.Id },
            null, null!, CancellationToken.None);

        foreach (var other in new[] { ImageRecord(record.Id), new MR.Record("account", Guid.NewGuid()) })
            _model.Invoking(e => e.ProjectImage(chain, other, null)).Should().Throw<InvalidOperationException>()
                .WithMessage("The image was not read through the chain's edge (a server bug).");
        _model.Invoking(e => e.ProjectImage(_model.NewChain(), record, null)).Should().Throw<InvalidOperationException>()
            .WithMessage("The image was not read through the chain's edge (a server bug).");
    }

    /// <summary>
    /// A webhook step's images: the pre and post images projected on each edge give the same webhook body (the model branch of the
    /// executor, which both edges take for such a context).
    /// </summary>
    [Fact]
    public async Task A_webhook_step_with_images_posts_the_sdk_edge_body()
    {
        var id = Guid.NewGuid();
        var record = ImageRecord(id);
        async Task<(StepContext Context, IChainMirror Chain)> ContextOn(IChainEdge edge)
        {
            var chain = edge.NewChain();
            var core = new FakeCore { Image = () => record };
            var image = (await edge.ImageAsync(chain, core, new MR.RecordReference { LogicalName = "account", Id = id }, null, null!,
                CancellationToken.None))!;
            var context = new StepContext
            {
                MessageName = "Update", PrimaryEntityName = "account", PrimaryEntityId = id, Stage = 40, Mode = 0, Depth = 1,
                OrganizationName = "Twin", CorrelationId = id,
            };
            context.InputParameters["Target"] = new MR.Record("account", id) { ["name"] = "Twin" };
            if (edge.HasTwin(chain, image))
            {
                context.PreEntityImages["pre"] = edge.ProjectImage(chain, image, ["name", "revenue"]);
                context.PostEntityImages["post"] = edge.ProjectImage(chain, image, null);
            }
            return (context, chain);
        }

        var (sdkContext, sdkChain) = await ContextOn(_sdk);
        var (context, chain) = await ContextOn(_model);
        var sdkRemote = sdkContext.ToRemote();
        var remote = context.ToRemote();

        ModelSet.CanCarry(remote, value => _model.IsPlainTwin(chain, value)).Should().BeTrue();
        ModelSet.CanCarry(sdkRemote, value => _sdk.IsPlainTwin(sdkChain, value)).Should().BeTrue();
        context.PreEntityImages.Should().ContainKey("pre");
        context.PostEntityImages.Should().ContainKey("post");
        var (sdkBody, sdkTrimmed) = WebhookBody.Build(sdkRemote);
        var (body, trimmed) = WebhookBody.Build(remote);
        System.Text.Encoding.UTF8.GetString(body).Should().Be(System.Text.Encoding.UTF8.GetString(sdkBody));
        body.Should().Equal(sdkBody);
        trimmed.Should().Be(sdkTrimmed);
    }

    // ---- job data ----------------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> JobQueries()
    {
        foreach (var row in AsyncQueryDefinitionTests.Queries()) yield return [row[0], ((QueryBase)row[1]).ToModel()];
        var deep = new QueryExpression("contact");
        var filter = deep.Criteria;
        for (var i = 0; i < 16; i++)
        {
            var inner = new FilterExpression(LogicalOperator.Or);
            filter.AddFilter(inner);
            filter = inner;
        }
        filter.AddCondition("lastname", ConditionOperator.Equal, "a");
        yield return ["QueryExpression nested deeper than the own reader reads", deep.ToModel()];
        var typed = new QueryExpression("contact");
        typed.Criteria.AddCondition("parentcustomerid", ConditionOperator.In, new EntityReference[] { new("account", Guid.NewGuid()) });
        yield return ["QueryExpression with a typed array value", typed.ToModel()];
        // The two queries the Web API's BulkDetectDuplicates reads.
        yield return ["Web API QueryExpression", new RecordQuery { EntityName = "contact" }];
        yield return ["Web API FetchExpression", new FetchQuery { Text = "<fetch><entity name='contact'><filter><condition attribute='lastname' operator='eq' value='&amp;&lt;' /></filter></entity></fetch>" }];
    }

    [Theory]
    [MemberData(nameof(JobQueries))]
    public void Job_query_is_the_sdk_bytes_or_refused(string label, QueryDefinition query)
    {
        var request = new Request { Name = "BulkDetectDuplicates", Parameters = { ["Query"] = query } };
        var carried = SdkRemoteContext.ModelCanCarry(query.ToSdk());

        ModelSet.CanCarry(query).Should().Be(carried, label);
        if (carried)
        {
            _model.SerializeJobQuery(request, query).Should().Be(_sdk.SerializeJobQuery(request, query), label);
        }
        else
        {
            ((Action)(() => _model.SerializeJobQuery(request, query))).Should().ThrowExactly<SerializationException>()
                .WithMessage("The query holds a value outside the model set.");
        }
        if (label.StartsWith("Web API", StringComparison.Ordinal)) carried.Should().BeTrue("the model edge always writes it");
    }

    // ---- the inner and nested entries -----------------------------------------------------------------------------------

    /// <summary>
    /// The pipeline's inner runs: a bulk target (a record of the crossed-out bulk request) with a carried parameter, and an Upsert's
    /// copy of its Target. On both edges the inner crossing gives a new request and a new bag with the inner request's instances.
    /// </summary>
    [Fact]
    public void Inner_entry_gives_a_fresh_request_of_the_same_values()
    {
        foreach (var edge in new IChainEdge[] { _sdk, _model })
        {
            var reference = new MR.RecordReference { LogicalName = "contact", Id = Guid.NewGuid() };
            var choice = new MR.ChoiceValue(3);
            var first = new MR.Record("account", Guid.NewGuid()) { ["name"] = "a", ["c"] = choice, ["r"] = reference };
            var second = new MR.Record("account", Guid.NewGuid()) { ["name"] = "b", ["c"] = choice, ["r"] = reference };
            var targets = new MR.RecordCollection { EntityName = "account", Records = { first, second } };
            var bulk = new Request { Name = "UpdateMultiple", Parameters = { ["Targets"] = targets, ["tag"] = "t" } };
            var (chain, _) = edge.ModelEntry(bulk, Invocation());

            foreach (var target in new[] { first, second })
            {
                var inner = new Request { Name = "Update", RequestId = Guid.NewGuid(), Parameters = { ["Target"] = target, ["tag"] = "t" } };
                var crossed = edge.CrossIn(chain, edge.InnerEntry(chain, inner, null));
                crossed.Should().NotBeSameAs(inner);
                crossed.Parameters.Should().NotBeSameAs(inner.Parameters);
                crossed.Name.Should().Be("Update");
                crossed.RequestId.Should().Be(inner.RequestId);
                crossed.Parameters.Keys.Should().Equal("Target", "tag");
                crossed["Target"].Should().BeSameAs(target, edge.GetType().Name);
                target["r"].Should().BeSameAs(reference, edge.GetType().Name);
                target["c"].Should().Be(choice, "an equal immutable value");
            }

            var upsert = new Request { Name = "Upsert", Parameters = { ["Target"] = first } };
            var (upsertChain, _) = edge.ModelEntry(upsert, Invocation());
            var copy = new MR.Record { LogicalName = first.LogicalName, Id = first.Id, RowVersion = first.RowVersion };
            foreach (var (name, value) in first.Attributes) copy.Attributes[name] = value;
            var create = new Request { Name = "Create", Parameters = { ["Target"] = copy, ["SuppressDuplicateDetection"] = true } };
            var crossedCreate = edge.CrossIn(upsertChain, edge.InnerEntry(upsertChain, create, first));
            crossedCreate["Target"].Should().BeSameAs(copy, edge.GetType().Name);
            crossedCreate["SuppressDuplicateDetection"].Should().Be(true);
            foreach (var name in copy.Attributes.Keys) copy[name].Should().Be(first[name], edge.GetType().Name);
            copy["r"].Should().BeSameAs(reference);

            ((Action)(() => edge.InnerEntry(chain, new Request { Name = "Delete" }, null))).Should().ThrowExactly<InvalidOperationException>()
                .WithMessage("'Delete' is not the message of an inner execution.");
        }
    }

    [Fact]
    public void Nested_entry_crosses_in_as_the_request()
    {
        var chain = _model.NewChain();
        var nested = new Request { Name = "Delete", Parameters = { ["Target"] = new MR.RecordReference { LogicalName = "account", Id = Guid.NewGuid() } } };
        var entry = _model.NestedEntry(chain, nested);
        entry.Name.Should().Be("Delete");
        _model.CrossIn(chain, entry).Should().BeSameAs(nested);
        _model.Bind(chain, entry, nested);
    }

    // ---- the chains ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_chain_of_another_edge_is_refused()
    {
        var other = new SdkMirror();
        var context = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 40 };
        var record = new MR.Record("account", Guid.NewGuid());
        var request = new Request { Name = "Update" };
        var response = new Response { Name = "Create" };
        var api = Api(CustomApiType.String);
        var actions = new (string Member, Action Call)[]
        {
            ("HasTwin", () => _model.HasTwin(other, record)),
            ("WriteOut", () => _model.WriteOut(other, record)),
            ("IsPlainTwin", () => _model.IsPlainTwin(other, record)),
            ("TypeName", () => _model.TypeName(other, 1)),
            ("SyncHeld", () => _model.SyncHeld(other, context)),
            ("ProjectImage", () => _model.ProjectImage(other, record, null)),
            ("HoldLevel", () => _model.HoldLevel(other, request)),
            ("ReleaseLevel", () => _model.ReleaseLevel(other, request, true)),
            ("CustomActionResponse", () => _model.CustomActionResponse(other, "a")),
            ("ExecuteWorkflowResponse", () => _model.ExecuteWorkflowResponse(other, Guid.NewGuid())),
            ("UpsertResponse", () => _model.UpsertResponse(other, true, "account", Guid.NewGuid())),
            ("BulkResponse", () => _model.BulkResponse(other, "UpdateMultiple", [])),
            ("IsUnread", () => _model.IsUnread(other, response)),
            ("ReadIn", () => _model.ReadIn(other, response)),
            ("CompleteCustomApi", () => _model.CompleteCustomApi(other, api, [], new SortedSet<string>())),
            ("KeepResultInstances", () => _model.KeepResultInstances(other, response, [], key => key)),
            ("CreatedId", () => _model.CreatedId(other, response)),
            ("UpsertedId", () => _model.UpsertedId(other, response)),
            ("CreatedIds", () => _model.CreatedIds(other, response)),
            ("EnterParent", () => _model.EnterParent(other, context)),
            ("LeaveParent", () => _model.LeaveParent(other, context)),
            ("CrossIn", () => _model.CrossIn(other, _model.NestedEntry(_model.NewChain(), request))),
            ("Bind", () => _model.Bind(other, _model.NestedEntry(_model.NewChain(), request), request)),
            ("SetStateResponse", () => _model.SetStateResponse(other)),
            ("NestedEntry", () => _model.NestedEntry(other, request)),
            ("InnerEntry", () => _model.InnerEntry(other, new Request { Name = "Create" }, null)),
            ("SerializeStep", () => _model.SerializeStep(other, context)),
            ("DeserializeStep", () => _model.DeserializeStep(other, "<x/>")),
            ("ModelEntry", () => _model.ModelEntry(new Request { Name = "Create" }, Invocation() with { Mirror = other })),
        };
        foreach (var (member, call) in actions) call.Should().ThrowExactly<InvalidCastException>(member);
        await ((Func<Task>)(() => _model.ImageAsync(other, new FakeCore(), new MR.RecordReference { LogicalName = "account" }, null, null!,
            CancellationToken.None))).Should().ThrowExactlyAsync<InvalidCastException>();
        await ((Func<Task>)(() => _model.CoreAsync(other, new FakeCore(), request, null!, CancellationToken.None)))
            .Should().ThrowExactlyAsync<InvalidCastException>();
        await ((Func<Task>)(() => _model.SendWebhookAsync(other,
                new WebhookEndpoint(Guid.NewGuid(), "hook", new Uri("https://localhost/hook"), 0, null), context, "org", CancellationToken.None)))
            .Should().ThrowExactlyAsync<InvalidCastException>();

        // An SDK entry, and the other way round: the SDK edge refuses a chain and an entry of the model edge.
        var sdkEntry = new SdkEntry(new WhoAmIRequest(), null);
        var chain = _model.NewChain();
        ((Action)(() => _model.CrossIn(chain, sdkEntry))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => _model.Bind(chain, sdkEntry, request))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => _model.SetStateUpdate(sdkEntry))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => _sdk.HasTwin(chain, record))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => _sdk.CrossIn(_sdk.NewChain(), _model.NestedEntry(chain, request)))).Should().ThrowExactly<InvalidCastException>();
        ((Action)(() => _sdk.ModelEntry(new Request { Name = "Create" }, Invocation() with { Mirror = chain })))
            .Should().ThrowExactly<InvalidCastException>();
    }

    [Fact]
    public void Model_entry_registers_one_chain()
    {
        // The invocation's chain.
        var given = _model.NewChain();
        var request = new Request { Name = "Create" };
        var (chain, entry) = _model.ModelEntry(request, Invocation() with { Mirror = given });
        chain.Should().BeSameAs(given);
        entry.Name.Should().Be("Create");
        _model.CrossIn(chain, entry).Should().BeSameAs(request);

        // The request chain's, made once.
        var requests = new ModelRequestChain();
        var (first, _) = _model.ModelEntry(new Request { Name = "Create" }, Invocation() with { Chain = requests });
        var (second, _) = _model.ModelEntry(new Request { Name = "AddToQueue" }, Invocation() with { Chain = requests });
        second.Should().BeSameAs(first);
        requests.Handle.Should().BeSameAs(first);

        // The one the request is registered with, else a new one.
        var (again, _) = _model.ModelEntry(request, Invocation());
        again.Should().BeSameAs(given);
        var (fresh, _) = _model.ModelEntry(new Request { Name = "Create" }, Invocation());
        fresh.Should().NotBeSameAs(given).And.BeOfType<ModelChain>();

        // A request registered with another chain: today's text, at the entry and at the binding.
        var sdkRequest = new Request { Name = "Create" };
        _sdk.ModelEntry(sdkRequest, Invocation());
        var sdkFault = ((Action)(() => _sdk.ModelEntry(sdkRequest, Invocation() with { Mirror = new SdkMirror() })))
            .Should().ThrowExactly<InvalidOperationException>().Which;
        ((Action)(() => _model.ModelEntry(request, Invocation() with { Mirror = _model.NewChain() })))
            .Should().ThrowExactly<InvalidOperationException>().WithMessage(sdkFault.Message);
        ((Action)(() => _model.Bind(_model.NewChain(), entry, request)))
            .Should().ThrowExactly<InvalidOperationException>().WithMessage("The request 'Create' is already registered with another mirror.");
        _model.Bind(given, entry, request);
    }

    [Fact]
    public void Plain_members_answer_the_model_reading()
    {
        var chain = _model.NewChain();
        chain.Should().BeOfType<ModelChain>().And.NotBeSameAs(_model.NewChain());
        var record = new MR.Record("account", Guid.NewGuid()) { ["name"] = "n" };
        var request = new Request { Name = "Update", Parameters = { ["Target"] = record } };
        var context = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 20 };
        context.InputParameters["Target"] = record;

        _model.HasTwin(chain, record).Should().BeFalse();
        _model.HasTwin(chain, request.Parameters).Should().BeFalse();
        _model.WriteOut(chain, record);
        _model.IsPlainTwin(chain, record).Should().BeTrue();
        _model.SyncHeld(chain, context);
        _model.HoldLevel(chain, request).Should().BeTrue();
        _model.HoldLevel(chain, request).Should().BeTrue();
        _model.ReleaseLevel(chain, request, owned: true);
        _model.EnterParent(chain, context).Should().BeFalse();
        _model.LeaveParent(chain, context);
        var response = new Response { Name = "Create", Results = { ["id"] = Guid.NewGuid() } };
        _model.KeepResultInstances(chain, response, new ParameterBag { ["id"] = Guid.NewGuid() }, key => key);
        context.InputParameters["Target"].Should().BeSameAs(record);
        record.Attributes.Keys.Should().Equal("name");
        request.Parameters.Keys.Should().Equal("Target");

        // The type a refusal names: the SDK edge's name for a model value of the caller.
        var sdkChain = _sdk.NewChain();
        foreach (var value in new object[] { record, new MR.RecordReference(), new MR.ChoiceValue(1), new MR.MoneyValue(1m), 1, "s", new[] { 1 } })
            _model.TypeName(chain, value).Should().Be(_sdk.TypeName(sdkChain, value));

        var twins = _model.BulkTwins([record, null, new MR.RecordReference()]);
        twins.Chain.Handle.Should().BeOfType<ModelChain>();
        twins.Chain.Should().NotBeSameAs(_model.BulkTwins([record]).Chain);
        twins.ReadIn(0);
        twins.WriteOut(1);
        twins.ReadAllIn();
        record.Attributes.Keys.Should().Equal("name");
    }

    // ---- the fallbacks -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Fallbacks_refuse()
    {
        var chain = _model.NewChain();
        var context = new StepContext { MessageName = "Update", PrimaryEntityName = "account", Stage = 40 };
        ((Action)(() => _model.SerializeStep(chain, context))).Should().ThrowExactly<SerializationException>()
            .WithMessage("The context holds a value outside the model set.");
        ((Action)(() => _model.DeserializeStep(chain, "<x/>"))).Should().ThrowExactly<SerializationException>()
            .WithMessage("The asyncoperation data is not a context the own reader reads.");
        ((Action)(() => _model.DeserializeJobQuery("<x/>"))).Should().ThrowExactly<SerializationException>()
            .WithMessage("The asyncoperation data is not a query the own reader reads.");
        var managed = new QueryExpression("contact");
        managed.Criteria.AddCondition("lastname", ConditionOperator.Equal, new BooleanManagedProperty(true));
        ((Action)(() => _model.SerializeJobQuery(new Request { Name = "BulkDetectDuplicates" }, managed.ToModel())))
            .Should().ThrowExactly<SerializationException>().WithMessage("The query holds a value outside the model set.");
        await ((Func<Task>)(() => _model.SendWebhookAsync(chain,
                new WebhookEndpoint(Guid.NewGuid(), "hook", new Uri("https://localhost/hook"), 0, null), context, "org", CancellationToken.None)))
            .Should().ThrowExactlyAsync<SerializationException>().WithMessage("The context holds a value outside the model set.");
    }

    [Fact]
    public void Helpers_answer_null()
    {
        foreach (var value in new object[] { new ParameterBag(), new ParameterCollection(), new object(), new MR.RecordChanges(), "x" })
        {
            _model.EmptyArguments(value).Should().BeNull();
            _model.CopyChanges(value).Should().BeNull();
        }
    }
}
