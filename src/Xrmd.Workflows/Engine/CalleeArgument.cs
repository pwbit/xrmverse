namespace Xrmd.Workflows.Engine;

/// <summary>
/// An input or output of what a step calls (a message of a perform action step, a custom workflow activity): its name, the full name
/// of its CLR type (<c>System.Int32</c>, <c>Microsoft.Xrm.Sdk.EntityReference</c>, ...) and its direction.
/// </summary>
public sealed record CalleeArgument(string Name, string ClrType, bool IsInput);
