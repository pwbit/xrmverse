using Xrmd.Abstractions;
using Xrmd.Abstractions.Storage;
using Xrmd.Core.EnvironmentVariables;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Security;

namespace Xrmd.Core;

/// <summary>
/// X.18: <c>RetrieveEnvironmentVariableSecretValue</c>, the one way to read the plain value of a secret environment variable kept by
/// xrmverse (type Secret, secret store 1). It is a message answered outside the pipeline, so no plug-in step, webhook or audit row ever
/// sees its answer; the response is the only place the plain value appears.
/// </summary>
public sealed partial class CoreOperations
{
    /// <summary>The message name (Dataverse's).</summary>
    public const string RetrieveEnvironmentVariableSecretValue = "RetrieveEnvironmentVariableSecretValue";

    /// <summary>The request parameter: the schema name of the definition.</summary>
    public const string EnvironmentVariableNameParameter = "EnvironmentVariableName";

    /// <summary>The response property: the plain value, null when the variable has no value row.</summary>
    public const string EnvironmentVariableSecretValueProperty = "EnvironmentVariableSecretValue";

    /// <summary>T-Forbidden: the caller is neither a System Administrator nor a holder of the privilege.</summary>
    internal const string ReadEnvironmentVariableSecretDenied =
        "Reading the value of a secret environment variable requires the System Administrator role or the prvXrmvReadEnvironmentVariableSecret privilege.";

    /// <summary>
    /// RetrieveEnvironmentVariableSecretValue in <paramref name="session"/>, its checks in this order: the name parameter (400), the
    /// caller (System Administrator, or every principal of the call holding <see cref="PrivilegeNames.ReadEnvironmentVariableSecret"/>;
    /// else T-Forbidden, 403), the definition by schema name, compared without regard to case (T-NotFound, 404; T-NotSecret and
    /// T-KeyVault, 400), then the read of the stored value (T-Decrypt, 500, when the key is missing or changed). A definition without a
    /// value row answers null.
    /// </summary>
    /// <exception cref="XrmdFaultException">As above.</exception>
    public async Task<Response> RetrieveEnvironmentVariableSecretValueAsync(Request request, Caller caller, DataSession session,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(session);
        var name = request.Parameters.TryGetValue(EnvironmentVariableNameParameter, out var given) && given is string { Length: > 0 } text
            ? text
            : throw XrmdFaultException.InvalidArgument(
                $"Required parameter '{EnvironmentVariableNameParameter}' of request '{request.Name}' is missing.");

        var securityGuard = guard ?? throw new InvalidOperationException(
            $"{RetrieveEnvironmentVariableSecretValue} needs the security guard: build the core with one.");
        if (!await securityGuard.IsAdministratorAsync(caller, ct)
            && !await securityGuard.HoldsPrivilegeAsync(caller, PrivilegeNames.ReadEnvironmentVariableSecret, ct))
            throw new XrmdFaultException(ErrorCodes.PrivilegeDenied, ReadEnvironmentVariableSecretDenied, 403);

        var definition = await EnvironmentVariableSecrets.FindByNameAsync(session, name, ct)
            ?? throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, $"Environment variable '{name}' was not found.", 404);
        var schemaName = definition.Name;
        if (!definition.IsSecret)
            throw XrmdFaultException.InvalidArgument($"Environment variable '{schemaName}' is not a secret: read its value row instead.");
        if (definition.Store != 1)
            throw XrmdFaultException.InvalidArgument(
                $"Environment variable '{schemaName}' keeps its secret in Azure Key Vault, which xrmverse does not support.");

        string? value = null;
        if (definition.ValueId is { } valueId)
            value = await EnvironmentVariableSecrets.ReadAsync(session, secrets?.Protector,
                await EnvironmentVariableSecrets.OrganizationIdAsync(session, ct), valueId, schemaName, ct);
        return new Response
        {
            Name = RetrieveEnvironmentVariableSecretValue,
            Results = { [EnvironmentVariableSecretValueProperty] = value },
        };
    }
}
