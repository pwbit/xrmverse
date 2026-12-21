using Xrmd.Abstractions;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.CustomApis;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Workflows;
using TableDefinition = Xrmd.Model.Metadata.TableDefinition;

namespace Xrmd.Pipeline;

/// <summary>The state of one execution of the <see cref="PipelineExecutor"/>, on the model (S.2i3b2b1, Decision 6).</summary>
public sealed partial class PipelineExecutor
{
    /// <summary>
    /// One execution of a message on the model (S.2i3b2b1, Decision 5): its model request and the chain's handle, who runs it, what it
    /// runs on, its model context and its answer.
    /// </summary>
    private sealed class Run
    {
        public required Request Request { get; init; }
        public required InvocationContext Invocation { get; init; }
        public required DataSession Session { get; init; }
        public required IChainMirror Mirror { get; init; }
        public required StepContext Context { get; init; }
        public required string Message { get; init; }
        public required string? EntityName { get; init; }
        public required Guid EntityId { get; set; }
        public required bool CustomAction { get; init; }
        public CustomApiDefinition? Api { get; init; }
        public ActionDefinition? Action { get; init; }

        /// <summary>The table of an Upsert on a standard table (#76, ruling B10): no event, its stage 30 runs an inner Create or Update.</summary>
        public TableDefinition? UpsertTable { get; init; }

        /// <summary>The table of a bulk message on a standard table (#76, rulings B1 and B4).</summary>
        public TableDefinition? BulkTable { get; init; }

        public bool StandardTable { get; init; }
        public bool BulkInner { get; init; }
        public bool MapsOutput { get; init; }
        public bool IsEvent => UpsertTable is null;

        /// <summary>True when something reads the response after stage 30 (Decision 3).</summary>
        public bool Observed { get; set; }

        /// <summary>
        /// The answer of stage 30 (S.2i3b2b1, Decision 3): the model handle of today's SDK response, its twin in <see cref="Mirror"/>;
        /// an unread shell until something reads it (<see cref="IChainEdge.ReadIn"/>).
        /// </summary>
        public Response? Response { get; set; }

        /// <summary>
        /// <see cref="Response"/> once read (<see cref="ResponseToContext"/>); null on the fast path (the response is never converted).
        /// </summary>
        public Response? ModelResponse { get; set; }

        /// <summary>
        /// S.2e3b (Decision 8), S.2e3c2b (Decision 8): true when stage 30 is the core's dispatch of a message it answers on the model
        /// request (<see cref="IPipelineCore.IsCoreMessage"/>: every core message since S.2f4, when the file messages left the bridge):
        /// no window is held at the core for it. Not for a custom action or API, an Upsert or bulk message on a standard table, or
        /// <c>ExecuteWorkflow</c>, whose stage 30 is not the core's dispatch (pre-flight ruling P3); of these, the custom actions and
        /// APIs still hold the window (until S.2i); the XAML actions and <c>ExecuteWorkflow</c> do not (<see cref="HooksOnModel"/>).
        /// </summary>
        public required bool CoreOnModel { get; init; }

        /// <summary>
        /// (S.2h1d, Decision 6): true when stage 30 is a hook of the workflows on the model request (a XAML action or
        /// <c>ExecuteWorkflow</c>): no window is held at the core for it, as for <see cref="CoreOnModel"/>.
        /// </summary>
        public bool HooksOnModel => Action is not null || string.Equals(Message, ExecuteWorkflowMessage, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// S.2e3c3a (Decision 7): true when stage 30 merges inner executions on the model request (a standard-table Upsert or bulk
        /// message): no window is held at the core for it, but its level is still held (<see cref="IChainEdge.HoldLevel"/>) and its
        /// twin still read back once after stage 30 (<see cref="ReleaseCore"/>).
        /// </summary>
        public required bool MergeOnModel { get; init; }

        /// <summary>The model response the core answered with (<see cref="CoreOperationAsync"/>); null for any other stage 30.</summary>
        public Response? CoreResponse { get; set; }

        /// <summary>
        /// True from <see cref="HoldAtCoreAsync"/> to <see cref="ReleaseCore"/> for an execution whose SDK request the core holds, or that
        /// is registered for a merge run (<see cref="Run.MergeOnModel"/>, S.2e3c3a: no window is held, but <see cref="ReleaseCore"/> still
        /// reads the SDK request back once).
        /// </summary>
        public bool HeldAtCore { get; set; }

        /// <summary>
        /// True when this execution registered its level (<see cref="IChainEdge.HoldLevel"/>), not one sharing its caller's held level.
        /// </summary>
        public bool OwnsAtCore { get; set; }

        public Guid? ApiMessage { get; set; }
        public Guid? WebhookSecret { get; set; }
    }
}
