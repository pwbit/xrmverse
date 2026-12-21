using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Security;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// <see cref="CustomApiRequests"/> (S.2i3b1, Decision 5): the request rules of a custom API on the model request give the texts
/// <see cref="CustomApiValidator"/> gives on the SDK request.
/// </summary>
public class CustomApiRequestsTests
{
    private static CustomApiDefinition Api() =>
        new(Guid.NewGuid(), "xt_Model", 1, "account", false, false, 2, null, null,
            [new CustomApiField("p", CustomApiType.Integer, "", true), new CustomApiField("r", CustomApiType.String, null, false)], []);

    private static Request ModelRequest(params (string Name, object? Value)[] parameters)
    {
        var request = new Request { Name = "xt_Model" };
        foreach (var (name, value) in parameters) request.Parameters[name] = value;
        return request;
    }

    private static OrganizationRequest SdkRequest(params (string Name, object? Value)[] parameters)
    {
        var request = new OrganizationRequest("xt_Model");
        foreach (var (name, value) in parameters) request.Parameters[name] = value;
        return request;
    }

    private static XrmdFaultException Refused(Action act) => act.Should().Throw<XrmdFaultException>().Which;

    [Fact]
    public void A_model_value_of_another_type_is_refused_with_its_sdk_name()
    {
        var api = Api();
        var id = Guid.NewGuid();
        var target = Guid.NewGuid();

        var model = Refused(() => CustomApiRequests.Validate(api, ModelRequest(
            ("Target", new RecordReference { LogicalName = "account", Id = target }), ("r", "x"),
            ("p", new RecordReference { LogicalName = "account", Id = id })), value => SdkTypeNames.Of(value.GetType())));
        var sdk = Refused(() => CustomApiValidator.Validate(api, SdkRequest(
            ("Target", new EntityReference("account", target)), ("r", "x"), ("p", new EntityReference("account", id)))));

        model.Message.Should().Be(sdk.Message).And.Contain("not EntityReference");
        model.HttpStatus.Should().Be(sdk.HttpStatus);
        model.ErrorCode.Should().Be(sdk.ErrorCode);
    }

    [Fact]
    public void The_first_unknown_parameter_in_request_order_is_named()
    {
        var target = new RecordReference { LogicalName = "account", Id = Guid.NewGuid() };

        var fault = Refused(() => CustomApiRequests.Validate(Api(), ModelRequest(("Target", target), ("r", "x"), ("zz", 1), ("aa", 2)),
            value => SdkTypeNames.Of(value.GetType())));

        fault.Message.Should().Contain("'zz'").And.NotContain("'aa'");
    }

    [Fact]
    public void A_target_record_is_not_a_reference()
    {
        var api = Api();

        var model = Refused(() => CustomApiRequests.Validate(api, ModelRequest(("Target", new Record("account")), ("r", "x")),
            value => SdkTypeNames.Of(value.GetType())));
        var sdk = Refused(() => CustomApiValidator.Validate(api, SdkRequest(("Target", new Entity("account")), ("r", "x"))));

        model.Message.Should().Be(sdk.Message).And.Contain("EntityReference to a 'account' record");
    }

    private sealed class EarlyAccount() : Entity("account");

    private sealed class EarlyParameters : ParameterCollection;

    public static TheoryData<string> EarlyBoundKinds => ["record", "parameters"];

    private static object EarlyBound(string kind) => kind switch
    {
        "record" => new EarlyAccount(),
        _ => new EarlyParameters(),
    };

    [Theory]
    [MemberData(nameof(EarlyBoundKinds))]
    public void An_early_bound_value_sent_through_the_sdk_entry_is_refused_with_its_own_type_name(string kind)
    {
        var api = Api();
        var value = EarlyBound(kind);
        var request = SdkRequest(("Target", new EntityReference("account", Guid.NewGuid())), ("r", "x"), ("p", value));
        var mirror = new SdkMirror();
        var model = mirror.In(request)!;

        var sdk = Refused(() => CustomApiValidator.Validate(api, request));
        var entry = Refused(() => CustomApiRequests.ValidateValues(api.BoundEntity, api.RequestParameters, [.. model.Parameters],
            problem => XrmdFaultException.CustomApiInvalidArgument(api.UniqueName, problem),
            CustomApiValueRules.Model with { TypeName = value => SdkChainEdge.TwinTypeName(mirror, value) }));

        entry.Message.Should().Be(sdk.Message).And.Contain($"not {value.GetType().Name}.");
        entry.HttpStatus.Should().Be(sdk.HttpStatus);
        entry.ErrorCode.Should().Be(sdk.ErrorCode);
    }

    [Fact]
    public void A_value_with_no_twin_is_named_as_on_the_model_entry()
    {
        var api = Api();
        var request = SdkRequest(("Target", new EntityReference("account", Guid.NewGuid())), ("r", "x"), ("p", "text"));
        var mirror = new SdkMirror();
        var model = mirror.In(request)!;

        var sdk = Refused(() => CustomApiValidator.Validate(api, request));
        var entry = Refused(() => CustomApiRequests.ValidateValues(api.BoundEntity, api.RequestParameters, [.. model.Parameters],
            problem => XrmdFaultException.CustomApiInvalidArgument(api.UniqueName, problem),
            CustomApiValueRules.Model with { TypeName = value => SdkChainEdge.TwinTypeName(mirror, value) }));

        entry.Message.Should().Be(sdk.Message).And.Contain("not String.");
    }

    [Fact]
    public void A_valid_model_request_passes()
    {
        var target = new RecordReference { LogicalName = "account", Id = Guid.NewGuid() };

        var act = () => CustomApiRequests.Validate(Api(), ModelRequest(("Target", target), ("r", "x"), ("p", 1), ("tag", "t")),
            value => SdkTypeNames.Of(value.GetType()));

        act.Should().NotThrow();
    }
}
