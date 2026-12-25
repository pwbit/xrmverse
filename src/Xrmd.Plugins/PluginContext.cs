namespace Xrmd.Plugins;

/// <summary>
/// What a plug-in is given for one execution. The server lends it for the duration of <see cref="IXrmPlugin.ExecuteAsync"/>:
/// changes to <see cref="Target"/>, <see cref="Input"/>, <see cref="Output"/> and <see cref="Shared"/> are read back when the
/// plug-in returns; the images are copies.
/// </summary>
public sealed class PluginContext
{
    /// <summary>The name of the message being run, such as <c>Create</c>, <c>Update</c> or a custom API's name.</summary>
    public required string Message { get; init; }

    /// <summary>The stage the step is registered on.</summary>
    public required PipelineStage Stage { get; init; }

    /// <summary>True when the step runs asynchronously, after the operation has completed.</summary>
    public required bool IsAsynchronous { get; init; }

    /// <summary>The logical name of the table the message runs on, or null for a message bound to no table.</summary>
    public required string? TableName { get; init; }

    /// <summary>The id of the record the message runs on, when there is one.</summary>
    public required Guid? RecordId { get; init; }

    /// <summary>The record sent with the message (<c>Input["Target"]</c>) when it is a record, the same object as in <see cref="Input"/>.</summary>
    public required Record? Target { get; init; }

    /// <summary>The reference sent with the message (<c>Input["Target"]</c>) when it is a reference, such as on a delete.</summary>
    public required RecordRef? TargetRef { get; init; }

    /// <summary>The images taken before the operation, by the alias they are registered with.</summary>
    public required IReadOnlyDictionary<string, Record> PreImages { get; init; }

    /// <summary>The images taken after the operation, by the alias they are registered with.</summary>
    public required IReadOnlyDictionary<string, Record> PostImages { get; init; }

    /// <summary>The input parameters of the message.</summary>
    public required ParameterBag Input { get; init; }

    /// <summary>The output parameters of the message; a step on or after the main operation may set them.</summary>
    public required ParameterBag Output { get; init; }

    /// <summary>Values shared with the other steps of the same operation.</summary>
    public required ParameterBag Shared { get; init; }

    /// <summary>The user the operation runs for and the organization it runs in.</summary>
    public required CallerInfo Caller { get; init; }

    /// <summary>How deep the operation is nested: 1 for a request from a client, one more for each call made from a step.</summary>
    public required int Depth { get; init; }

    /// <summary>The id shared by a request and every operation it causes.</summary>
    public required Guid CorrelationId { get; init; }

    /// <summary>The configuration text stored with the step registration, or null.</summary>
    public required string? Configuration { get; init; }

    /// <summary>The secure configuration text stored with the step registration, or null.</summary>
    public required string? SecureConfiguration { get; init; }

    /// <summary>Runs messages as the calling user, in the operation's transaction.</summary>
    public required IRecordService Records { get; init; }

    /// <summary>Runs messages as SYSTEM, in the operation's transaction.</summary>
    public required IRecordService RecordsAsSystem { get; init; }

    /// <summary>The step's trace log.</summary>
    public required IPluginLog Log { get; init; }
}
