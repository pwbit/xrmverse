using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.OData.Edm;
using Xrmd.Core;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Native;

namespace Xrmd.WebApi;

/// <summary>
/// S.4c, Decision 5: the bound function <c>GET pluginassemblies({id})/Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKind()</c>
/// (also written without the parentheses), our own extension. It retrieves the assembly's row and version as the caller, through the
/// organization service's model door (a missing row answers as that Retrieve does), and answers the kind the pipeline routes steps by
/// (<see cref="PluginAssemblyKinds"/>, read from the assembly's metadata only). It answers 200 with
/// <c>xrmverse_RetrievePluginAssemblyKindResponse</c>: <c>Kind</c>, one of <c>Native</c>, <c>MicrosoftSdk</c> and <c>Unknown</c>. Not a
/// core message: it has no SDK request, and nothing coming from Dataverse calls it.
/// </summary>
public static class PluginAssemblyKindFunction
{
    private const string Ns = ODataEdmModelBuilder.Namespace;

    /// <summary>The function's name (our own, <c>xrmverse_</c> prefix).</summary>
    public const string Function = "xrmverse_RetrievePluginAssemblyKind";

    /// <summary>The name of the function's response type.</summary>
    internal const string ResponseType = "xrmverse_RetrievePluginAssemblyKindResponse";

    private const string Table = "pluginassembly", SetName = "pluginassemblies";

    /// <summary>The operation names (reserved as entity set names, see <see cref="ActionController.OperationNames"/>).</summary>
    public static IReadOnlyList<string> OperationNames { get; } = [Function];

    /// <summary>
    /// The message the function sends through the organization service's model door: a message the door takes. A model request of this
    /// file is only ever made by <see cref="DoorRequest"/>.
    /// </summary>
    private enum DoorMessage { Retrieve }

    /// <summary>The model request <paramref name="message"/> with <paramref name="parameters"/>, in their order.</summary>
    private static Request DoorRequest(DoorMessage message, ParameterBag parameters) => new Request { Name = message.ToString(), Parameters = parameters };

    public static IEndpointRouteBuilder MapPluginAssemblyKindFunction(this IEndpointRouteBuilder parent)
    {
        var routes = parent.MapGroup("").RequireOrganizationMember();
        // Literal routes: they rank above the custom API bound route (an operation segment) and the file route.
        routes.MapGet("/{segment}/" + Ns + "." + Function + "()", KindAsync);
        routes.MapGet("/{segment}/" + Ns + "." + Function, KindAsync);
        return parent;
    }

    private static async Task<IResult> KindAsync(HttpContext context, OrganizationService service, [FromServices] PluginAssemblyKinds kinds,
        string segment)
    {
        var id = ParseAssembly(segment);
        var row = (Record)(await service.ExecuteAsync(ToRetrieve(id), context.RequestAborted)).Results["Entity"]!;
        var version = row.Attributes.TryGetValue(TypeMapping.VersionNumber, out var value) && value is not null
            ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
            : 0;
        var kind = await kinds.KindAsync(id, version, context.RequestAborted);
        return ODataJson.Result(context, new JsonObject
        {
            ["@odata.context"] = $"{MetadataController.ServiceRoot(context.Request)}$metadata#{Ns}.{ResponseType}",
            ["Kind"] = kind.ToString(),
        });
    }

    /// <summary>The Retrieve of the assembly's version, the column the pipeline reads it from: <c>Target</c>, then <c>ColumnSet</c>.</summary>
    private static Request ToRetrieve(Guid id) => DoorRequest(DoorMessage.Retrieve, new ParameterBag
    {
        ["Target"] = new RecordReference { LogicalName = Table, Id = id },
        ["ColumnSet"] = new ColumnSelection { Columns = [TypeMapping.VersionNumber] },
    });

    /// <summary>The id of the bound segment <c>pluginassemblies(&lt;id&gt;)</c>.</summary>
    /// <exception cref="XrmdFaultException">400 for any other segment.</exception>
    private static Guid ParseAssembly(string segment) =>
        ODataJson.TrySplitKeySegment(segment, out var setName, out var key) && setName == SetName
                                                                            && Guid.TryParseExact(key, "D", out var id) && id != Guid.Empty
            ? id
            : throw XrmdFaultException.InvalidArgument(
                $"The bound function {Function} requires a plug-in assembly: '{SetName}(<id>)'.");

    // ---- $metadata --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Declares the function, bound to <c>pluginassembly</c> (binding parameter <c>entity</c>, as <c>RetrieveUserPrivileges</c>), and its
    /// response type <c>xrmverse_RetrievePluginAssemblyKindResponse</c> with <c>Kind</c> (<c>Edm.String</c>). Nothing is declared when
    /// the model has no <c>pluginassembly</c>.
    /// </summary>
    internal static void AddOperations(EdmModel model, IReadOnlyDictionary<string, EdmEntityType> entityTypes)
    {
        if (!entityTypes.TryGetValue(Table, out var assembly)) return;
        var response = new EdmComplexType(Ns, ResponseType);
        response.AddStructuralProperty("Kind", EdmPrimitiveTypeKind.String, isNullable: false);
        model.AddElement(response);
        var function = new EdmFunction(Ns, Function, new EdmComplexTypeReference(response, false), isBound: true,
            entitySetPathExpression: null, isComposable: false);
        function.AddParameter("entity", new EdmEntityTypeReference(assembly, false));
        model.AddElement(function);
    }
}
