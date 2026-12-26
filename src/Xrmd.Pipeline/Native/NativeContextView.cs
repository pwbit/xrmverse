using System.Runtime.CompilerServices;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Registration;
using Xrmd.Plugins;
using ApiBag = Xrmd.Plugins.ParameterBag;
using ApiRecord = Xrmd.Plugins.Record;
using ModelBag = Xrmd.Model.Messages.ParameterBag;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The <see cref="PluginContext"/> a native plug-in is lent for a step (S.4a, Decision 10), built from the model
/// <see cref="StepContext"/>, and its read-back. Values the API has no type for are hidden from the view and kept in the model.
/// </summary>
public static class NativeContextView
{
    private const string TargetKey = "Target";

    /// <summary>The links of each lent view, released with it.</summary>
    private static readonly ConditionalWeakTable<PluginContext, NativeLinks> Lends = new();

    /// <summary>
    /// The view of <paramref name="context"/> for <paramref name="step"/>: the bags' values that have an API value (converted), the
    /// Target the same object as <c>Input["Target"]</c>, copies of the images, the caller, the depth, the correlation id and the step's
    /// configurations.
    /// </summary>
    public static PluginContext Lend(StepContext context, PluginStep step, IRecordService records, IRecordService system, IPluginLog log)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(log);
        var links = new NativeLinks();
        var input = ToApi(context.InputParameters, links);
        var target = input.GetValueOrDefault(TargetKey);
        var table = context.PrimaryEntityName;
        var view = new PluginContext
        {
            Message = context.MessageName ?? "",
            Stage = (PipelineStage)context.Stage,
            IsAsynchronous = context.Mode == 1,
            TableName = string.IsNullOrEmpty(table) || table == "none" ? null : table,
            RecordId = context.PrimaryEntityId == Guid.Empty ? null : context.PrimaryEntityId,
            Target = target as ApiRecord,
            TargetRef = target as RecordRef,
            PreImages = Images(context.PreEntityImages),
            PostImages = Images(context.PostEntityImages),
            Input = input,
            Output = ToApi(context.OutputParameters, links),
            Shared = ToApi(context.SharedVariables, links),
            Caller = new CallerInfo(context.UserId, context.InitiatingUserId, context.BusinessUnitId, context.OrganizationId,
                context.OrganizationName ?? ""),
            Depth = context.Depth,
            CorrelationId = context.CorrelationId,
            Configuration = step.UnsecureConfiguration,
            SecureConfiguration = step.SecureConfiguration,
            Records = records,
            RecordsAsSystem = system,
            Log = log,
        };
        Lends.AddOrUpdate(view, links);
        return view;
    }

    /// <summary>
    /// Reads <paramref name="view"/> back into <paramref name="context"/> (S.4a, Decision 10): for <c>Input</c>, <c>Output</c>,
    /// <c>Shared</c> and the Target's columns, a key the view holds is written (converted), a key whose model value has no API value
    /// is kept unless the view sets it, and any other key the view no longer holds is removed. The Target is written in place, also
    /// when the plug-in replaced <c>Input["Target"]</c> with a new record. The images are not read back.
    /// </summary>
    /// <exception cref="PluginException">The view holds a value that is not an API value; the text names its key.</exception>
    public static void Return(PluginContext view, StepContext context)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(context);
        var links = Lends.GetValue(view, static _ => new NativeLinks());
        ToModel(view.Input, context.InputParameters, links, input: true);
        ToModel(view.Output, context.OutputParameters, links, input: false);
        ToModel(view.Shared, context.SharedVariables, links, input: false);
    }

    /// <summary>
    /// Writes <paramref name="context"/> into the objects of <paramref name="view"/> (S.4a, Decision 10), after a nested call: the
    /// bags are the same objects, and so is each record the plug-in was lent whose model record is still in place.
    /// </summary>
    public static void Refresh(PluginContext view, StepContext context)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(context);
        var links = Lends.GetValue(view, static _ => new NativeLinks());
        Refresh(view.Input, context.InputParameters, links);
        Refresh(view.Output, context.OutputParameters, links);
        Refresh(view.Shared, context.SharedVariables, links);
    }

    private static ApiBag ToApi(ModelBag model, NativeLinks links)
    {
        var bag = new ApiBag();
        foreach (var (key, value) in model)
            if (NativeValues.TryToApi(value, links, out var api)) bag[key] = api;
        return bag;
    }

    private static Dictionary<string, ApiRecord> Images(IDictionary<string, ModelRecord> images)
    {
        // Copies with no links: a change to an image is never read back.
        var result = new Dictionary<string, ApiRecord>(StringComparer.Ordinal);
        foreach (var (alias, image) in images)
            if (image is not null && NativeValues.TryToApi(image, null, out var api)) result[alias] = (ApiRecord)api!;
        return result;
    }

    private static void ToModel(ApiBag view, ModelBag model, NativeLinks links, bool input)
    {
        foreach (var key in model.Keys.ToList())
        {
            var current = model[key];
            if (view.TryGetValue(key, out var value))
            {
                // A Target replaced by another record (a new one, or one the plug-in made and a call linked to another model record)
                // is written into the model Target, in place, and linked to it, so that a refresh after a call writes into the record
                // the plug-in holds; the model Target is never replaced by another model object (S.4b, Decision 3g).
                if (input && key == TargetKey && value is ApiRecord record && current is ModelRecord target
                    && !ReferenceEquals(links.Linked(record), target))
                {
                    NativeValues.WriteRecord(record, target, links);
                    links.Link(record, target);
                }
                else model[key] = NativeValues.ToModel(value, key, links, current, null);
            }
            else if (NativeValues.HasApiValue(current)) model.Remove(key);
        }

        foreach (var (key, value) in view)
            if (!model.ContainsKey(key)) model[key] = NativeValues.ToModel(value, key, links, null, null);
    }

    private static void Refresh(ApiBag view, ModelBag model, NativeLinks links)
    {
        foreach (var key in view.Keys.ToList())
            if (!model.TryGetValue(key, out var value) || !NativeValues.HasApiValue(value)) view.Remove(key);
        foreach (var (key, value) in model)
            if (NativeValues.TryToApi(value, links, out var api)) view[key] = api;
    }
}
