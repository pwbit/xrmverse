using System.Runtime.Serialization;
using Microsoft.Extensions.Logging;
using Xrmd.Model.Messages;
using Xrmd.Pipeline.Sandbox;

namespace Xrmd.Pipeline.Webhooks;

/// <summary>
/// The webhook sender of an organization on the xrmverse SDK (S.2i3c2, Decision 4): the body of <see cref="WebhookBody.Build"/>
/// posted by the same delivery as <see cref="WebhookSender"/>, with the same headers, attempts, faults and log lines (under the
/// same category, <see cref="WebhookPost.LogCategory"/>). A context outside the model set is refused before anything is sent.
/// </summary>
public sealed class ModelWebhookSender : IWebhookSender, IDisposable
{
    private readonly WebhookPost _post;

    /// <summary>A sender with its own <see cref="SocketsHttpHandler"/> (no redirects, connections renewed every 5 minutes).</summary>
    /// <exception cref="InvalidOperationException"><see cref="PipelineOptions.WebhookTimeout"/> is out of range
    /// (<see cref="PipelineOptions.IsValidWebhookTimeout"/>).</exception>
    public ModelWebhookSender(PipelineOptions options, ILoggerFactory loggers)
        : this(options, loggers, WebhookPost.NewHandler())
    {
    }

    /// <summary>A sender over <paramref name="handler"/> (tests).</summary>
    /// <exception cref="InvalidOperationException"><see cref="PipelineOptions.WebhookTimeout"/> is out of range
    /// (<see cref="PipelineOptions.IsValidWebhookTimeout"/>).</exception>
    internal ModelWebhookSender(PipelineOptions options, ILoggerFactory loggers, HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        _post = new WebhookPost(options, loggers.CreateLogger(WebhookPost.LogCategory), handler);
    }

    /// <summary>
    /// Posts <paramref name="context"/> to <paramref name="endpoint"/> (the body of <see cref="WebhookBody.Build"/>); returns when the
    /// receiver answered 2xx.
    /// </summary>
    /// <param name="organizationName">The <c>x-ms-dynamics-organization</c> header.</param>
    /// <exception cref="SerializationException">A value of <paramref name="context"/> is outside the model set; nothing was sent.</exception>
    /// <exception cref="PluginExecutionException">The delivery failed (see <see cref="WebhookSender"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task SendAsync(WebhookEndpoint endpoint, RemoteContext context, string organizationName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(context);
        var (body, trimmed) = WebhookBody.Build(context);
        await _post.PostAsync(endpoint, body, trimmed, context.PrimaryEntityName, context.MessageName, context.CorrelationId,
            organizationName, ct);
    }

    /// <inheritdoc />
    public void Dispose() => _post.Dispose();
}
