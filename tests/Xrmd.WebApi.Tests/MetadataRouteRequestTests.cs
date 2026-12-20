using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Model.Metadata;

namespace Xrmd.WebApi.Tests;

/// <summary>
/// S.2f6d2, Decision 5: the requests <c>POST RelationshipDefinitions</c> and <c>POST CreateCustomerRelationships</c> build on the model
/// (<c>MetadataController.RelationshipRequest</c>, <c>MetadataController.CustomerRelationshipsRequest</c>) are the requests the S.2f6d1
/// edge read in from the SDK requests the routes built before (<c>MetadataOperations.ModelRequestOf</c> of
/// <see cref="MetadataRoutesAsBefore"/>'s request): the same name, the same keys in the same order and, per key, the same value
/// (<see cref="MetadataJson"/> text and runtime type; a <see cref="OneToManyRelationship"/> array item by item, nulls kept), with and
/// without the <c>MSCRM.SolutionUniqueName</c> header; a body refused before is refused with the same fault. The members are internal,
/// so they are called by reflection.
/// </summary>
public class MetadataRouteRequestTests
{
    private const string Solution = "f6d2solution";

    private static object? Call(MethodInfo method, params object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, parameters)
        ?? throw new InvalidOperationException($"{type.Name}.{name} not found.");

    private static Type BodiesType => typeof(ODataJson).Assembly.GetType("Xrmd.WebApi.MetadataBodies")
                                      ?? throw new InvalidOperationException("Xrmd.WebApi.MetadataBodies not found.");

    private static HttpRequest HttpRequestOf(string text)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return context.Request;
    }

    /// <summary>The model request the S.2f6d1 edge reads in from <paramref name="sdk"/>.</summary>
    private static Request ModelRequestOf(OrganizationRequest sdk) =>
        (Request)Call(Method(typeof(MetadataOperationsSdk), "ModelRequestOf", typeof(OrganizationRequest)), sdk)!;

    // ==== the routes on the model ==============================================================================================

    /// <summary>The route's read of a relationship body (<c>MetadataBodies.ReadAsync</c>, the route's strip), then its request.</summary>
    private static (Request Request, string IdName) RouteRelationshipRequest(string body)
    {
        JsonObject? lookupJson = null;
        Action<JsonObject> strip = json =>
        {
            lookupJson = json["Lookup"] as JsonObject;
            json.Remove("Lookup");
            json.Remove(nameof(RelationshipDefinition.MetadataId));
        };
        var read = (Task<RelationshipDefinition>)Call(Method(BodiesType, "ReadAsync", typeof(HttpRequest), typeof(Action<JsonObject>))
            .MakeGenericMethod(typeof(RelationshipDefinition)), HttpRequestOf(body), strip)!;
        var relationship = read.GetAwaiter().GetResult();
        return ((Request, string))Call(Method(typeof(MetadataController), "RelationshipRequest", typeof(RelationshipDefinition), typeof(JsonObject)),
            relationship, lookupJson)!;
    }

    /// <summary>The route's read of a <c>CreateCustomerRelationships</c> body (<c>ODataJson.ReadBodyAsync</c>), then its request.</summary>
    private static Request RouteCustomerRequest(string text)
    {
        var read = (Task<JsonObject>)Call(Method(typeof(ODataJson), "ReadBodyAsync", typeof(HttpRequest), typeof(bool)), HttpRequestOf(text), false)!;
        return (Request)Call(Method(typeof(MetadataController), "CustomerRelationshipsRequest", typeof(JsonObject)), read.GetAwaiter().GetResult())!;
    }

    // ==== comparing ============================================================================================================

    /// <summary>A parameter value as text: its runtime type and its <see cref="MetadataJson"/> text (an array item by item).</summary>
    private static string Text(object? value) => value switch
    {
        null => "null",
        TableDefinition t => $"{t.GetType().Name} {MetadataJson.Serialize(t)}",
        ColumnDefinition c => $"{c.GetType().Name} {MetadataJson.SerializeColumn(c)}",
        ChoiceSetBase c => $"{c.GetType().Name} {MetadataJson.SerializeChoiceSet(c)}",
        RelationshipDefinition r => $"{r.GetType().Name} {MetadataJson.SerializeRelationship(r)}",
        Array items => $"{items.GetType().Name} [{string.Join(", ", items.Cast<object?>().Select(Text))}]",
        _ => $"{value.GetType().Name} {Convert.ToString(value, CultureInfo.InvariantCulture)}",
    };

    private static string Text(Request request) =>
        $"{request.Name}\n" + string.Join("\n", request.Parameters.Select(p => $"  {p.Key} = {Text(p.Value)}"));

    private static string FaultText(Exception e) => e is XrmdFaultException f
        ? $"{nameof(XrmdFaultException)} {f.ErrorCode:X8} {f.HttpStatus} {f.Message}"
        : $"{e.GetType().FullName} {e.Message}";

    private static (T? Value, Exception? Fault) Run<T>(Func<T> build)
    {
        try
        {
            return (build(), null);
        }
        catch (Exception e)
        {
            return (default, e);
        }
    }

    /// <summary>One body: today's request and id name, the route's, each as text, without and then with the header.</summary>
    private sealed record Case(string Name, Func<(OrganizationRequest Request, string IdName)> Sdk, Func<(Request Request, string IdName)> Model);

    private static IEnumerable<Case> Cases()
    {
        foreach (var (label, body) in MetadataRoutesAsBefore.Bodies(typeof(RelationshipMetadataBase)))
            yield return new Case($"POST RelationshipDefinitions: {label}",
                () => MetadataRoutesAsBefore.RelationshipRequest(body), () => RouteRelationshipRequest(body));
        foreach (var (label, body) in MetadataRoutesAsBefore.Bodies(typeof(CreateCustomerRelationshipsRequest)))
            yield return new Case($"POST CreateCustomerRelationships: {label}",
                () => (MetadataRoutesAsBefore.CustomerRelationshipsRequest(body), ""), () => (RouteCustomerRequest(body), ""));
    }

    [Fact]
    public void Route_requests_are_the_edge_requests()
    {
        var differences = new List<string>();
        int accepted = 0, refused = 0, bodySolutions = 0;
        foreach (var c in Cases())
        {
            var (sdk, sdkFault) = Run(c.Sdk);
            var (model, modelFault) = Run(c.Model);
            if (sdkFault is not null || modelFault is not null)
            {
                if (sdkFault is null || modelFault is null)
                {
                    differences.Add($"{c.Name}: {(sdkFault is null ? "accepted" : FaultText(sdkFault))} today, "
                                    + $"{(modelFault is null ? "accepted" : FaultText(modelFault))} on the model");
                    continue;
                }
                refused++;
                if (FaultText(sdkFault) != FaultText(modelFault))
                    differences.Add($"{c.Name}:\n  SDK   {FaultText(sdkFault)}\n  model {FaultText(modelFault)}");
                continue;
            }

            accepted++;
            if (sdk.Request.Parameters.ContainsKey("SolutionUniqueName")) bodySolutions++;
            if (sdk.IdName != model.IdName) differences.Add($"{c.Name}: id {sdk.IdName} / {model.IdName}");
            var (expected, actual) = (Text(ModelRequestOf(sdk.Request)), Text(model.Request));
            if (expected != actual) differences.Add($"{c.Name}:\n  SDK   {expected}\n  model {actual}");

            // The header, set last through the indexer as the route sets it: a key the body gave keeps its place.
            MetadataRoutesAsBefore.SetSolutionHeader(sdk.Request, Solution);
            model.Request["SolutionUniqueName"] = Solution;
            (expected, actual) = (Text(ModelRequestOf(sdk.Request)), Text(model.Request));
            if (expected != actual) differences.Add($"{c.Name}, with the header:\n  SDK   {expected}\n  model {actual}");
        }

        accepted.Should().BeGreaterThan(0);
        refused.Should().BeGreaterThan(0);
        bodySolutions.Should().BeGreaterThan(0, "a body that gives SolutionUniqueName is among the cases");
        differences.Should().BeEmpty("every route request must be the edge's request; all differences:\n{0}", string.Join("\n", differences));
    }
}
