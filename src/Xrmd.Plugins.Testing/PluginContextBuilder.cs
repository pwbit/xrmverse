namespace Xrmd.Plugins.Testing;

/// <summary>
/// Builds the <see cref="PluginContext"/> of one step for a unit test, as the server lends it (S.4c, Decision 4): by default
/// synchronous, at depth 1, run by <see cref="DefaultCaller"/>, with no configuration, and with <see cref="Records"/> as both
/// record services. Each method returns the builder. <see cref="Build"/> may be called again: each context is new and shares
/// the builder's bags, images, services and log.
/// </summary>
public sealed class PluginContextBuilder
{
    private const string TargetKey = "Target";

    private static readonly Guid DefaultCorrelationId = new("00000000-0000-0000-0000-000000000004");

    private readonly string message;
    private readonly PipelineStage stage;
    private readonly ParameterBag input = new();
    private readonly ParameterBag output = new();
    private readonly ParameterBag shared = new();
    private readonly Dictionary<string, Record> preImages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Record> postImages = new(StringComparer.Ordinal);
    private string? tableName;
    private Guid? recordId;
    private bool asynchronous;
    private CallerInfo caller = DefaultCaller;
    private int depth = 1;
    private string? configuration;
    private IRecordService? recordsAsCaller;
    private IRecordService? recordsAsSystem;

    /// <summary>Starts a context for a step of <paramref name="message"/> on <paramref name="stage"/>.</summary>
    /// <param name="message">The name of the message, such as <c>Create</c> or a custom API's name.</param>
    /// <param name="stage">The stage of the step.</param>
    public PluginContextBuilder(string message, PipelineStage stage)
    {
        ArgumentNullException.ThrowIfNull(message);
        this.message = message;
        this.stage = stage;
    }

    /// <summary>
    /// The caller of a context unless <see cref="Caller"/> sets another: user and initiating user
    /// <c>00000000-0000-0000-0000-000000000001</c>, business unit <c>…0002</c>, organization <c>…0003</c> named <c>test</c>.
    /// </summary>
    public static CallerInfo DefaultCaller { get; } = new(
        UserId: new Guid("00000000-0000-0000-0000-000000000001"),
        InitiatingUserId: new Guid("00000000-0000-0000-0000-000000000001"),
        BusinessUnitId: new Guid("00000000-0000-0000-0000-000000000002"),
        OrganizationId: new Guid("00000000-0000-0000-0000-000000000003"),
        OrganizationName: "test");

    /// <summary>The record service of this builder: the context's two services unless others are set.</summary>
    public InMemoryRecordService Records { get; } = new();

    /// <summary>The log of the contexts this builder builds.</summary>
    public TestPluginLog Log { get; } = new();

    /// <summary>
    /// Sends <paramref name="target"/> with the message: <c>Input["Target"]</c> is that same object, the table is its table and the
    /// record id its id (none when the id is empty).
    /// </summary>
    /// <param name="target">The record.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Target(Record target)
    {
        ArgumentNullException.ThrowIfNull(target);
        input[TargetKey] = target;
        return Table(target.TableName, target.Id);
    }

    /// <summary>
    /// Sends the reference <paramref name="target"/> with the message, as a delete does: <c>Input["Target"]</c> is that same object,
    /// the table is its table and the record id its id (none when the id is empty).
    /// </summary>
    /// <param name="target">The reference.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder TargetRef(RecordRef target)
    {
        ArgumentNullException.ThrowIfNull(target);
        input[TargetKey] = target;
        return Table(target.TableName, target.Id);
    }

    /// <summary>Sets the table the message runs on and the id of its record (none when null or empty).</summary>
    /// <param name="tableName">The logical name of the table.</param>
    /// <param name="recordId">The id of the record, if any.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Table(string tableName, Guid? recordId = null)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        this.tableName = tableName;
        this.recordId = recordId == Guid.Empty ? null : recordId;
        return this;
    }

    /// <summary>Adds the image taken before the operation under the alias <paramref name="name"/>.</summary>
    /// <param name="name">The alias of the image.</param>
    /// <param name="image">The image.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder PreImage(string name, Record image)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(image);
        preImages[name] = image;
        return this;
    }

    /// <summary>Adds the image taken after the operation under the alias <paramref name="name"/>.</summary>
    /// <param name="name">The alias of the image.</param>
    /// <param name="image">The image.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder PostImage(string name, Record image)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(image);
        postImages[name] = image;
        return this;
    }

    /// <summary>Sets an input parameter.</summary>
    /// <param name="key">The name of the parameter.</param>
    /// <param name="value">Its value.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Input(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        input[key] = value;
        return this;
    }

    /// <summary>Sets an output parameter.</summary>
    /// <param name="key">The name of the parameter.</param>
    /// <param name="value">Its value.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Output(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        output[key] = value;
        return this;
    }

    /// <summary>Sets a value shared with the other steps of the operation.</summary>
    /// <param name="key">The name of the value.</param>
    /// <param name="value">The value.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Shared(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        shared[key] = value;
        return this;
    }

    /// <summary>Makes the step asynchronous, or synchronous again.</summary>
    /// <param name="value">True for an asynchronous step.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Asynchronous(bool value = true)
    {
        asynchronous = value;
        return this;
    }

    /// <summary>Sets the user the operation runs for and the organization it runs in.</summary>
    /// <param name="caller">The caller.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Caller(CallerInfo caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        this.caller = caller;
        return this;
    }

    /// <summary>Sets how deep the operation is nested: 1 for a request from a client.</summary>
    /// <param name="depth">The depth.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Depth(int depth)
    {
        this.depth = depth;
        return this;
    }

    /// <summary>Sets the configuration text of the step. The secure configuration is always null, as on the server.</summary>
    /// <param name="configuration">The text, or null.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder Configuration(string? configuration)
    {
        this.configuration = configuration;
        return this;
    }

    /// <summary>Sets the service of <see cref="PluginContext.Records"/> in place of <see cref="Records"/>.</summary>
    /// <param name="service">The service.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder RecordsAsCaller(IRecordService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        recordsAsCaller = service;
        return this;
    }

    /// <summary>Sets the service of <see cref="PluginContext.RecordsAsSystem"/> in place of <see cref="Records"/>.</summary>
    /// <param name="service">The service.</param>
    /// <returns>This builder.</returns>
    public PluginContextBuilder RecordsAsSystem(IRecordService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        recordsAsSystem = service;
        return this;
    }

    /// <summary>
    /// Builds a new context over this builder's bags: the Target is <c>Input["Target"]</c> when it is a record, the target reference
    /// when it is a reference.
    /// </summary>
    /// <returns>The context.</returns>
    public PluginContext Build()
    {
        var target = input.GetValueOrDefault(TargetKey);
        return new PluginContext
        {
            Message = message,
            Stage = stage,
            IsAsynchronous = asynchronous,
            TableName = tableName,
            RecordId = recordId,
            Target = target as Record,
            TargetRef = target as RecordRef,
            PreImages = new Dictionary<string, Record>(preImages, StringComparer.Ordinal),
            PostImages = new Dictionary<string, Record>(postImages, StringComparer.Ordinal),
            Input = input,
            Output = output,
            Shared = shared,
            Caller = caller,
            Depth = depth,
            CorrelationId = DefaultCorrelationId,
            Configuration = configuration,
            SecureConfiguration = null,
            Records = recordsAsCaller ?? Records,
            RecordsAsSystem = recordsAsSystem ?? Records,
            Log = Log,
        };
    }
}
