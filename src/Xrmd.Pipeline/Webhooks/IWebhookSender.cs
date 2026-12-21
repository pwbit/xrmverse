using Xrmd.Model.Messages;

namespace Xrmd.Pipeline.Webhooks;

/// <summary>Delivers a model execution context to a webhook endpoint for the pipeline (S.2i3b2a, Decision 4).</summary>
public interface IWebhookSender
{
    /// <summary>Posts <paramref name="context"/> to <paramref name="endpoint"/>; returns when the receiver answered 2xx.</summary>
    /// <param name="organizationName">The <c>x-ms-dynamics-organization</c> header.</param>
    Task SendAsync(WebhookEndpoint endpoint, RemoteContext context, string organizationName, CancellationToken ct);
}
