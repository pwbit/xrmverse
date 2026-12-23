using System.Runtime.Serialization;
using Xrmd.Model.Messages;
using Xrmd.Model.Serialization;

namespace Xrmd.Pipeline.Webhooks;

/// <summary>
/// The body of a webhook request for a model context (S.2i3c2, Decision 4): the JSON of <see cref="ContextJson"/>, the bytes the
/// SDK serializer writes for the same context. A body over the limit (256 KB in Dataverse) is written again without the parent
/// context, the input parameters and the images.
/// </summary>
public static class WebhookBody
{
    /// <summary>The largest body sent whole (Dataverse: 256 KB); a larger one is trimmed.</summary>
    public const int SizeLimit = 262144;

    /// <summary>
    /// The body to send: the JSON of <paramref name="context"/>, or, when it exceeds <paramref name="limit"/> bytes, the JSON of
    /// <see cref="ContextJson.Trim"/> of it (<c>Trimmed</c> true, sent with <c>x-ms-dynamics-msg-size-exceeded: true</c>).
    /// <paramref name="context"/> is not changed.
    /// </summary>
    /// <exception cref="SerializationException">A value of <paramref name="context"/> is outside the model set
    /// (<see cref="ModelSet.CanCarry(RemoteContext)"/>).</exception>
    public static (byte[] Body, bool Trimmed) Build(RemoteContext context, int limit = SizeLimit)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!ModelSet.CanCarry(context)) throw new SerializationException("The context holds a value outside the model set.");
        return Write(context, limit);
    }

    /// <summary>
    /// <see cref="Build"/> without its model set check, for a caller that has made its own (S.2i3c2, Decision 4): one check per body.
    /// </summary>
    internal static (byte[] Body, bool Trimmed) Write(RemoteContext context, int limit)
    {
        var body = ContextJson.Write(context);
        return body.Length <= limit ? (body, false) : (ContextJson.Write(ContextJson.Trim(context)), true);
    }
}
