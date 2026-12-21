using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Model.Records;
using Xrmd.Pipeline.Bulk;
using Xrmd.Pipeline.Merge;
using Xrmd.Pipeline.Registration;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline;

/// <summary>The images of the <see cref="PipelineExecutor"/>'s steps, read and projected through the chain's edge (S.2i3b2a, Decision 6).</summary>
public sealed partial class PipelineExecutor
{
    /// <summary>
    /// The pre images of an execution, read before stage 20: the record's, and for a bulk execution (#76, ruling B6) one per target
    /// (none is registered on CreateMultiple), whose ids are read on the model request (S.2e3c3a, Decision 8).
    /// </summary>
    private async Task<StepImages> PreImagesAsync(Run run, IReadOnlyList<StageStep>[] stages, CancellationToken ct)
    {
        Record? pre = null;
        if (PreImageMessages.Contains(run.Message) && run.EntityName is not null)
            pre = await ReadImageAsync(run.EntityName, run.EntityId, stages, pre: true, run, ct);
        Record?[]? preList = null;
        if (run.BulkTable is { } bulkTable)
        {
            // The model request is current: the views of stage 10 were read back into it when they returned.
            preList = await ReadImagesAsync(bulkTable.LogicalName!, BulkTargets.TargetIds(run.Request, bulkTable, null), stages, pre: true, run, ct);
        }
        return new StepImages(pre, null, preList, null);
    }

    /// <summary>
    /// <paramref name="images"/> with the post images, read after stage 30: the record's, and for a bulk execution one per target (a
    /// CreateMultiple's records by the Ids of its response, read through the chain's edge), on the model: the ids are read on the model
    /// request, which <see cref="ReleaseCore"/> read back after stage 30 (S.2e3c3a, Decision 8; S.2i3b2b1, Decision 4).
    /// </summary>
    private async Task<StepImages> PostImagesAsync(Run run, StepImages images, IReadOnlyList<StageStep>[] stages, CancellationToken ct)
    {
        Record? post = null;
        if (PostImageMessages.Contains(run.Message) && run.EntityName is not null)
            post = await ReadImageAsync(run.EntityName, run.EntityId, stages, pre: false, run, ct);
        var postList = run.BulkTable is { } bulkTable
            ? await ReadImagesAsync(bulkTable.LogicalName!, BulkTargets.TargetIds(run.Request, bulkTable, edge.CreatedIds(run.Mirror, run.Response)), stages,
                pre: false, run, ct)
            : null;
        return images with { Post = post, PostList = postList };
    }

    /// <summary>
    /// Reads the record once with the union of the attributes the steps' pre (type 0/2) or post (type 1/2) images ask
    /// for; null when no step wants such an image or the record does not exist. The SDK boundary converts the image once, into the
    /// chain's mirror (<see cref="ImageAsync"/>), so the record's SDK twin is the one <c>Entity</c> <see cref="AddImages"/> projects from.
    /// </summary>
    private async Task<Record?> ReadImageAsync(string entityName, Guid id, IReadOnlyList<StageStep>[] stages, bool pre, Run run,
        CancellationToken ct)
    {
        var images = stages.SelectMany(s => s).SelectMany(s => s.Step.Images).Where(i => Wants(i, pre)).ToList();
        if (images.Count == 0 || id == Guid.Empty) return null;
        var attributes = images.Any(i => i.Attributes is null)
            ? null
            : images.SelectMany(i => i.Attributes!).Distinct(StringComparer.Ordinal).ToArray();
        return await ImageAsync(entityName, id, attributes, run.Mirror, run.Session, ct);
    }

    /// <summary>
    /// The record <paramref name="entityName"/> <paramref name="id"/> as an image (S.2e3a): read by the core and converted once into
    /// <paramref name="chain"/> by the chain's edge (S.2i3b2a, Decision 5: <see cref="IChainEdge.ImageAsync"/>, the SDK boundary of
    /// S.2e3c3b1, Decision 6), so its SDK twin there is the boundary's own <c>Entity</c>.
    /// </summary>
    private Task<Record?> ImageAsync(string entityName, Guid id, string[]? attributes, IChainMirror chain, DataSession session,
        CancellationToken ct) =>
        edge.ImageAsync(chain, core, new RecordReference { LogicalName = entityName, Id = id }, attributes, session, ct);

    /// <summary>
    /// A stored row the internal checks of stage 20 and the owner lookup of the real-time workflows read (S.2e3c2b, Decision 2): read by
    /// the core on the model with no mirror named, so nothing is converted.
    /// </summary>
    private Task<Record?> StoredImageAsync(string entityName, Guid id, string[]? attributes, DataSession session, CancellationToken ct) =>
        core.RetrieveImageAsync(new RecordReference { LogicalName = entityName, Id = id }, attributes, session, ct);

    /// <summary>
    /// The image of each record of <paramref name="ids"/>, in order, for the image collections of a bulk execution (#76, ruling
    /// B6): one read per record (<see cref="ReadImageAsync"/>; none when no step wants such an image).
    /// </summary>
    private async Task<Record?[]> ReadImagesAsync(string entityName, Guid[] ids, IReadOnlyList<StageStep>[] stages, bool pre, Run run,
        CancellationToken ct)
    {
        var images = new Record?[ids.Length];
        for (var i = 0; i < ids.Length; i++) images[i] = await ReadImageAsync(entityName, ids[i], stages, pre, run, ct);
        return images;
    }

    /// <summary>
    /// Gives <paramref name="context"/> the images of <paramref name="entry"/>'s step (post images only when <paramref name="post"/>).
    /// A bulk execution's step and a step merged into a single-record execution (#76, ruling B6) get them only in
    /// <c>PreEntityImagesCollection</c>/<c>PostEntityImagesCollection</c>, one collection per target (one for a merged step);
    /// any other step in <c>PreEntityImages</c>/<c>PostEntityImages</c>. Each image is projected from the record the core read (its
    /// SDK twin, so the values stay the instances every step's image shares), then crosses into the model; a record with no twin in
    /// <paramref name="chain"/> gives no image. The projection is the chain's edge's (S.2i3b2a, Decision 5:
    /// <see cref="IChainEdge.ProjectImage"/>).
    /// </summary>
    private void AddImages(StepContext context, StageStep entry, StepImages images, bool post, IChainMirror chain)
    {
        var step = entry.Step;
        var preImage = images.Pre is { } p && edge.HasTwin(chain, p) ? p : null;
        var postImage = post && images.Post is { } q && edge.HasTwin(chain, q) ? q : null;
        if (images.PreList is not null || entry.MultipleView)
        {
            context.PreEntityImagesCollection =
                [.. (images.PreList?.Select(r => r is not null && edge.HasTwin(chain, r) ? r : null) ?? [preImage])
                    .Select(e => ImageCollection(step, e, pre: true, chain))];
            if (post)
                context.PostEntityImagesCollection =
                    [.. (images.PostList?.Select(r => r is not null && edge.HasTwin(chain, r) ? r : null) ?? [postImage])
                        .Select(e => ImageCollection(step, e, pre: false, chain))];
            return;
        }
        foreach (var image in step.Images)
        {
            if (preImage is not null && Wants(image, pre: true))
                context.PreEntityImages[image.Alias] = edge.ProjectImage(chain, preImage, image.Attributes);
            if (postImage is not null && Wants(image, pre: false))
                context.PostEntityImages[image.Alias] = edge.ProjectImage(chain, postImage, image.Attributes);
        }
    }

    /// <summary>The pre or post images <paramref name="step"/> asks for, taken from <paramref name="record"/> (empty when null).</summary>
    private IDictionary<string, Record> ImageCollection(PluginStep step, Record? record, bool pre, IChainMirror chain)
    {
        var collection = new Dictionary<string, Record>(StringComparer.Ordinal);
        if (record is null) return collection;
        foreach (var image in step.Images)
            if (Wants(image, pre)) collection[image.Alias] = edge.ProjectImage(chain, record, image.Attributes);
        return collection;
    }
}
