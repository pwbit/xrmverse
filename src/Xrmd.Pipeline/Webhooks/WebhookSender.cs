using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Xrmd.Core.Errors;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Webhooks;

/// <summary>
/// Delivers an execution context to a webhook endpoint (plan 3.2): the <see cref="WebhookPayload"/> body posted by
/// <see cref="WebhookPost"/> (S.2i3c2, Decision 4), which holds the headers, the endpoint's authentication, the extra attempt on 502,
/// 503 or 504, the timeout per attempt and the faults: a failure is a <see cref="PluginExecutionException"/> with the fault 500
/// <see cref="ErrorCodes.WebhooksNonSuccessHttpResponse"/> or <see cref="ErrorCodes.WebhooksPostRequestFailed"/>, retryable or final as
/// <see cref="WebhookPost"/> says. Faults and log lines name the endpoint and <c>scheme://host/path</c> of its url only, never its query,
/// headers or auth value.
/// </summary>
public sealed class WebhookSender : IWebhookSender, IDisposable
{
    // (S.2i3c2, Decision 4) The HTTP delivery, shared with the model webhook sender; its log lines go to this sender's logger.
    private readonly WebhookPost _post;

    /// <summary>A sender with its own <see cref="SocketsHttpHandler"/> (no redirects, connections renewed every 5 minutes).</summary>
    public WebhookSender(PipelineOptions options, ILogger<WebhookSender> logger)
        : this(options, logger, WebhookPost.NewHandler())
    {
    }

    /// <summary>A sender over <paramref name="handler"/> (tests).</summary>
    /// <exception cref="InvalidOperationException"><see cref="PipelineOptions.WebhookTimeout"/> is out of range
    /// (<see cref="PipelineOptions.IsValidWebhookTimeout"/>).</exception>
    internal WebhookSender(PipelineOptions options, ILogger<WebhookSender> logger, HttpMessageHandler handler) =>
        _post = new WebhookPost(options, logger, handler);

    /// <summary>Posts <paramref name="context"/> to <paramref name="endpoint"/>; returns when the receiver answered 2xx.</summary>
    /// <param name="organizationName">The <c>x-ms-dynamics-organization</c> header.</param>
    /// <exception cref="PluginExecutionException">The delivery failed (see the class remarks).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task SendAsync(WebhookEndpoint endpoint, RemoteExecutionContext context, string organizationName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(context);
        var (body, trimmed) = WebhookPayload.Build(context);
        await _post.PostAsync(endpoint, body, trimmed, context.PrimaryEntityName, context.MessageName, context.CorrelationId,
            organizationName, ct);
    }

    /// <summary>
    /// Posts the model context <paramref name="context"/> to <paramref name="endpoint"/> (the body of
    /// <see cref="WebhookPayload.Build(RemoteContext, int)"/>, the same headers); returns when the receiver answered 2xx.
    /// </summary>
    /// <param name="organizationName">The <c>x-ms-dynamics-organization</c> header.</param>
    /// <exception cref="PluginExecutionException">The delivery failed (see the class remarks).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task SendAsync(WebhookEndpoint endpoint, RemoteContext context, string organizationName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(context);
        var (body, trimmed) = WebhookPayload.Build(context);
        await _post.PostAsync(endpoint, body, trimmed, context.PrimaryEntityName, context.MessageName, context.CorrelationId,
            organizationName, ct);
    }

    /// <inheritdoc />
    public void Dispose() => _post.Dispose();
}
