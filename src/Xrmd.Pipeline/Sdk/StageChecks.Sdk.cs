using Microsoft.Xrm.Sdk;
using Xrmd.Abstractions;
using Xrmd.Abstractions.Sdk;
using Xrmd.Metadata;
using Xrmd.Model.Records;

// S.2e3c2b Decision 3: the SDK twins of the stage-20 checks, for the tests still on the SDK: those of the endpoint rules and of the
// secret table's interleaving. Each twin keeps the old name and signature, reads its arguments in with a mirror of its own
// (new SdkMirror()), calls the model member and writes back into the caller's objects what the model member changed. S.2e3c2b also
// removed the twins only the pipeline called (the custom API authoring, the event handler association rule and the endpoint
// validation): the pipeline runs the model members on its model request. The solution import no longer calls a twin: it runs the
// registration check's model member on its model rows (S.2g2a, Decision 6).

namespace Xrmd.Pipeline.Webhooks
{
    public static partial class ServiceEndpointRules
    {
        /// <summary>
        /// The SDK twin of <see cref="EndpointProblem(Record, bool)"/> (<c>ServiceEndpointRulesTests</c>): <paramref name="record"/> read in,
        /// the model member's answer.
        /// </summary>
        public static string? EndpointProblem(Entity record, bool allowAnyPort)
        {
            ArgumentNullException.ThrowIfNull(record);
            return EndpointProblem((Record)new SdkMirror().In(record)!, allowAnyPort);
        }
    }

    public sealed partial class WebhookSecrets
    {
        /// <summary>
        /// The SDK twin of <see cref="TakeAsync(Record, DataSession, CancellationToken)"/>
        /// (<c>UpsertInterleavingTests</c>). When the model member took the value (a non-null answer, ruling P6), its changes (no
        /// <c>authvalue</c>, the id, <c>isauthvalueset</c>) are written into <paramref name="target"/>; a refusal changes nothing in it.
        /// </summary>
        /// <exception cref="Core.Errors.XrmdFaultException">As the model member.</exception>
        public async Task<Guid?> TakeAsync(Entity target, DataSession s, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (!target.Attributes.ContainsKey(ServiceEndpointSchema.AuthValue)) return null;
            var mirror = new SdkMirror();
            var record = (Record)mirror.In(target)!;
            var id = await TakeAsync(record, s, ct);
            if (id is not null) mirror.Out(record);
            return id;
        }
    }
}
