using Xrmd.Model.Messages;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline;

/// <summary>
/// The response of the <see cref="PipelineExecutor"/> after stage 30, on the model, read and written through the chain's edge
/// (S.2i3b2b1, Decision 6).
/// </summary>
public sealed partial class PipelineExecutor
{
    /// <summary>
    /// After stage 30: the response's results become the <c>OutputParameters</c> (Retrieve/RetrieveMultiple keys mapped), unless
    /// nobody reads them (Decision 3: no step at 40, no workflow, no custom API, and nothing in <c>OutputParameters</c> yet), then the
    /// response stays unconverted. A custom API's outputs are brought to its declaration; the id of a Create or Upsert becomes the
    /// primary entity id. On the model (S.2i3b2b1, Decision 4): the reads and writes of the SDK response go through the chain's edge.
    /// </summary>
    private void ResponseToContext(Run run, SortedSet<string> dropped)
    {
        var response = run.Response!;
        var context = run.Context;
        if (run.Observed || context.OutputParameters.Count > 0)
        {
            // S.2e3b (Decision 7): a CRUD response is the core's model response, already written into its typed twin (an ordinary twin,
            // current): it is not read back. Any other core response is an unread shell, read in here.
            run.ModelResponse = run.CoreResponse is { } answered && ReferenceEquals(answered, response) && !edge.IsUnread(run.Mirror, answered)
                ? answered
                : edge.ReadIn(run.Mirror, response);
            foreach (var (key, value) in run.ModelResponse.Results)
                context.OutputParameters[run.MapsOutput ? PluginOutputKeys.GetValueOrDefault(key, key) : key] = value;
            if (run.Api is not null) CompleteCustomApi(run, dropped);
        }
        if (string.Equals(run.Message, "Create", StringComparison.OrdinalIgnoreCase) && edge.CreatedId(run.Mirror, response) is { } created)
            context.PrimaryEntityId = run.EntityId = created;
        if (run.UpsertTable is not null && edge.UpsertedId(run.Mirror, response) is { } upserted)
            context.PrimaryEntityId = run.EntityId = upserted;
    }

    /// <summary>
    /// The custom API's outputs brought to its declared response properties, on the model: the edge writes them into the response
    /// (<see cref="IChainEdge.CompleteCustomApi"/>, S.2i3b2b1, Decision 4).
    /// </summary>
    private void CompleteCustomApi(Run run, SortedSet<string> dropped) =>
        edge.CompleteCustomApi(run.Mirror, run.Api!, run.Context.OutputParameters, dropped);

    /// <summary>
    /// The response: the model answer of stage 30, its results refilled from the final <c>OutputParameters</c> and written out into its
    /// twin, today's SDK object; untouched when nothing read it after stage 30. On the model (S.2i3b2b1, Decision 4).
    /// </summary>
    /// <remarks>
    /// As with the SDK pipeline, each result is the instance the steps' <c>OutputParameters</c> hold: before the write, a result slot
    /// gets the SDK value of the same key in the steps' collection when it is the twin of the model value, so the write keeps it (an
    /// immutable value written into a slot that did not hold its twin would be a new instance), through the chain's edge
    /// (<see cref="IChainEdge.KeepResultInstances"/>). One lookup per key.
    /// </remarks>
    private Response FinishResponse(Run run)
    {
        if (run.ModelResponse is not { } model) return run.Response!;
        Func<string, string> resultKey = key => run.MapsOutput ? ResponseKeys.GetValueOrDefault(key, key) : key;
        edge.KeepResultInstances(run.Mirror, run.Response!, run.Context.OutputParameters, resultKey);
        model.Results.Clear();
        foreach (var (key, value) in run.Context.OutputParameters) model.Results[resultKey(key)] = value;
        edge.WriteOut(run.Mirror, model);
        return model;
    }
}
