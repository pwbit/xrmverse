using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Serialization;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xrmd.Abstractions.Sdk;
using Xrmd.Model.Messages;
using Xrmd.Model.Serialization;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Pipeline.Webhooks;

namespace Xrmd.Pipeline.Tests;

/// <summary>
/// The model webhook sender of an organization on the xrmverse SDK (S.2i3c2, Decision 4) delivers what <see cref="WebhookSender"/>
/// delivers for a model context: the same request, the same log lines under the same category, the same faults.
/// </summary>
public class ModelWebhookSenderTests
{
    private const string Settings = "<settings><setting name=\"x-api-key\" value=\"k 1&amp;2\" /><setting name=\"tenant\" value=\"a/b\" /></settings>";

    private static readonly Guid EndpointId = Guid.NewGuid();

    private static WebhookEndpoint Endpoint(string url, int authType = 4, string? authValue = "k") =>
        new(EndpointId, "Order hook", new Uri(url), authType, authValue);

    private static IEnumerable<(string Case, RemoteContext Context)> Contexts()
    {
        yield return ("update", WebhookPayloadTests.UpdateContext(out _).ToModel());
        var large = WebhookPayloadTests.UpdateContext(out var target);
        target["description"] = new string('x', 300 * 1024);
        yield return ("over the size limit", large.ToModel());
    }

    private static IEnumerable<WebhookEndpoint> Endpoints() =>
    [
        Endpoint("https://hooks.example.test/in?a=1"),
        Endpoint("https://hooks.example.test/in", 5, Settings),
        Endpoint("https://hooks.example.test/in?a=1", 6, Settings),
    ];

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Statuses(params HttpStatusCode[] statuses)
    {
        var next = 0;
        return (_, _) => Task.FromResult(new HttpResponseMessage(statuses[Math.Min(next++, statuses.Length - 1)]));
    }

    private static async Task<Delivery> DeliverAsync(bool model, WebhookEndpoint endpoint, RemoteContext context,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, TimeSpan? timeout = null)
    {
        var handler = new RecordingHandler(respond);
        var loggers = new RecordingLoggerFactory();
        var options = new PipelineOptions();
        if (timeout is { } t) options.WebhookTimeout = t;
        Exception? failure = null;
        if (model)
        {
            using var sender = new ModelWebhookSender(options, loggers, handler);
            try { await sender.SendAsync(endpoint, context, "contoso", CancellationToken.None); }
            catch (Exception ex) { failure = ex; }
        }
        else
        {
            using var sender = new WebhookSender(options, new Logger<WebhookSender>(loggers), handler);
            try { await sender.SendAsync(endpoint, context, "contoso", CancellationToken.None); }
            catch (Exception ex) { failure = ex; }
        }
        return new Delivery(handler.Requests.ToList(), loggers.Lines.ToList(), failure);
    }

    [Fact]
    public async Task Delivers_what_the_sdk_sender_delivers()
    {
        foreach (var (name, context) in Contexts())
        {
            ModelSet.CanCarry(context).Should().BeTrue(name);
            foreach (var endpoint in Endpoints())
            {
                var expected = await DeliverAsync(false, endpoint, context, Statuses(HttpStatusCode.OK));
                var actual = await DeliverAsync(true, endpoint, context, Statuses(HttpStatusCode.OK));

                expected.Failure.Should().BeNull(name);
                actual.Failure.Should().BeNull(name);
                var sent = actual.Requests.Should().ContainSingle(name).Subject;
                var today = expected.Requests.Single();
                sent.Method.Should().Be(today.Method, name);
                sent.Uri.AbsoluteUri.Should().Be(today.Uri.AbsoluteUri, name);
                sent.ContentType.Should().Be(today.ContentType, name);
                sent.Headers.Should().Equal(today.Headers, name);
                sent.Body.Should().Equal(today.Body, name);
                actual.Lines.Should().Equal(expected.Lines, name);
            }
        }
        (await DeliverAsync(true, Endpoints().First(), Contexts().Last().Context, Statuses(HttpStatusCode.OK)))
            .Requests.Single().Headers["x-ms-dynamics-msg-size-exceeded"].Should().Be("true");
    }

    [Fact]
    public async Task Logs_and_faults_as_the_sdk_sender()
    {
        var context = Contexts().First().Context;
        var cases = new (string Case, Func<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> Respond, TimeSpan? Timeout)[]
        {
            ("503 twice", () => Statuses(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable), null),
            ("timeout", () => async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }, TimeSpan.FromMilliseconds(200)),
        };
        foreach (var (name, respond, timeout) in cases)
        {
            var expected = await DeliverAsync(false, Endpoint("https://hooks.example.test/in"), context, respond(), timeout);
            var actual = await DeliverAsync(true, Endpoint("https://hooks.example.test/in"), context, respond(), timeout);

            var today = expected.Failure.Should().BeOfType<PluginExecutionException>(name).Subject;
            var fault = actual.Failure.Should().BeOfType<PluginExecutionException>(name).Subject;
            fault.Fault.ErrorCode.Should().Be(today.Fault.ErrorCode, name);
            fault.Fault.HttpStatus.Should().Be(today.Fault.HttpStatus, name);
            fault.Message.Should().Be(today.Message, name);
            fault.Unexpected.Should().Be(today.Unexpected, name).And.BeTrue(name);
            actual.Requests.Should().HaveCount(expected.Requests.Count, name);
            actual.Lines.Should().NotBeEmpty(name).And.Equal(expected.Lines, name);
            actual.Lines.Should().AllSatisfy(l => l.Should().StartWith("Xrmd.Pipeline.Webhooks.WebhookSender "), name);
        }
    }

    [Fact]
    public async Task Refuses_a_context_outside_the_model_set()
    {
        var context = Contexts().First().Context;
        context.InputParameters["Numbers"] = new[] { 1, 2 };
        ModelSet.CanCarry(context).Should().BeFalse();

        var delivery = await DeliverAsync(true, Endpoint("https://hooks.example.test/in"), context, Statuses(HttpStatusCode.OK));

        delivery.Failure.Should().BeOfType<SerializationException>()
            .Which.Message.Should().Be("The context holds a value outside the model set.");
        delivery.Requests.Should().BeEmpty();
        delivery.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Refuses_an_out_of_range_timeout()
    {
        var act = () => new ModelWebhookSender(new PipelineOptions { WebhookTimeout = TimeSpan.Zero }, new RecordingLoggerFactory());

        act.Should().Throw<InvalidOperationException>().WithMessage(PipelineOptions.WebhookTimeoutOutOfRange);
    }

    private sealed record Delivery(List<SeenRequest> Requests, List<string> Lines, Exception? Failure);

    private sealed record SeenRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string? ContentType, byte[] Body);

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<SeenRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Enqueue(new SeenRequest(request.Method, request.RequestUri!, headers, request.Content?.Headers.ContentType?.ToString(), body));
            var response = await respond(request, cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }

    /// <summary>Records every line as <c>&lt;category&gt; &lt;level&gt; &lt;message&gt;</c>.</summary>
    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, Lines);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Recorder(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{category} {logLevel} {formatter(state, exception)}" + (exception is null ? "" : " " + exception.GetType().FullName + ": " + exception.Message));
        }
    }
}
