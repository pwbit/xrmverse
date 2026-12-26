using System.Diagnostics;
using FluentAssertions;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;

namespace Xrmd.Plugins.Testing.Tests;

public sealed class PluginRunnerTests
{
    private const string TimeoutText = "The plug-in execution failed because the operation has timed-out at the Sandbox Host.";

    private sealed class SetAccountNumber : IXrmPlugin
    {
        public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
        {
            var target = context.Target!;
            var others = await context.Records.QueryAsync(new Query("account").Where("name", Comparison.Equal, target["name"]),
                cancellationToken);
            target["accountnumber"] = $"A-{others.Count + 1:D4}";
            context.Log.Write($"Numbered {target["name"]}");
        }
    }

    private sealed class ReturnsNull : IXrmPlugin
    {
        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) => null!;
    }

    private sealed class IgnoresTheToken : IXrmPlugin
    {
        public CancellationToken Token { get; private set; }

        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            // A dedicated thread: a sleeping pool thread would slow every other test of the run, and this test's own timeout.
            return Task.Factory.StartNew(() => Thread.Sleep(TimeSpan.FromSeconds(5)), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private sealed class GivesUpOnTheToken : IXrmPlugin
    {
        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class Refuses : IXrmPlugin
    {
        public static readonly PluginException Refusal = new("The account number is taken.", 0x7000_0001);

        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken) => throw Refusal;
    }

    private sealed class WritesAList : IXrmPlugin
    {
        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
        {
            context.Output["x"] = new List<string>();
            return Task.CompletedTask;
        }
    }

    private sealed class CountsInstances : IXrmPlugin
    {
        public static readonly List<CountsInstances> Seen = [];

        public Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
        {
            lock (Seen) Seen.Add(this);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Runs_the_plugin()
    {
        var builder = new PluginContextBuilder("Create", PipelineStage.PreOperation)
            .Target(new Record("account") { ["name"] = "Alder Works" });
        builder.Records.Seed(new Record("account", Guid.NewGuid()) { ["name"] = "Alder Works" });
        var context = builder.Build();

        await PluginRunner.RunAsync(new SetAccountNumber(), context);

        context.Target!["accountnumber"].Should().Be("A-0002");
        builder.Log.Lines.Should().Equal("Numbered Alder Works");
        builder.Records.Calls.Should().Equal(new RecordCall("Query", "account"));
        PluginRunner.DefaultTimeout.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Fact]
    public async Task Null_task_is_refused()
    {
        var context = new PluginContextBuilder("Create", PipelineStage.PreOperation).Build();

        var thrown = (await FluentActions.Awaiting(() => PluginRunner.RunAsync(new ReturnsNull(), context))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        thrown.Message.Should().Be("ExecuteAsync returned null instead of a task; return Task.CompletedTask when there is nothing to wait for.");
    }

    [Fact]
    public async Task Timeout_is_reported_even_if_the_plugin_ignores_the_token()
    {
        var plugin = new IgnoresTheToken();
        var context = new PluginContextBuilder("Create", PipelineStage.PreOperation).Build();
        var watch = Stopwatch.StartNew();

        var thrown = (await FluentActions.Awaiting(() => PluginRunner.RunAsync(plugin, context, TimeSpan.FromMilliseconds(200)))
            .Should().ThrowAsync<TimeoutException>()).Which;
        watch.Stop();

        thrown.Message.Should().Be(TimeoutText);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(1200));
        plugin.Token.IsCancellationRequested.Should().BeTrue("the token is cancelled at the timeout");

        var givesUp = (await FluentActions.Awaiting(() => PluginRunner.RunAsync(new GivesUpOnTheToken(), context,
            TimeSpan.FromMilliseconds(100))).Should().ThrowAsync<TimeoutException>()).Which;
        givesUp.Message.Should().Be(TimeoutText);
    }

    [Fact]
    public async Task Plugin_exception_propagates_unchanged()
    {
        var context = new PluginContextBuilder("Create", PipelineStage.PreOperation).Build();

        var thrown = (await FluentActions.Awaiting(() => PluginRunner.RunAsync(new Refuses(), context))
            .Should().ThrowAsync<PluginException>()).Which;

        thrown.Should().BeSameAs(Refuses.Refusal);
    }

    [Fact]
    public async Task Values_are_checked_after_a_run()
    {
        var context = new PluginContextBuilder("xm_Echo", PipelineStage.MainOperation).Build();

        var thrown = (await FluentActions.Awaiting(() => PluginRunner.RunAsync(new WritesAList(), context))
            .Should().ThrowAsync<PluginException>()).Which;

        thrown.Message.Should().StartWith("The value of 'x' has type System.Collections.Generic.List`1[[System.String")
            .And.EndWith(", which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
    }

    [Fact]
    public async Task Generic_run_creates_a_new_instance()
    {
        var context = new PluginContextBuilder("Create", PipelineStage.PreOperation).Build();
        lock (CountsInstances.Seen) CountsInstances.Seen.Clear();

        await PluginRunner.RunAsync<CountsInstances>(context);
        await PluginRunner.RunAsync<CountsInstances>(context);

        lock (CountsInstances.Seen)
        {
            CountsInstances.Seen.Should().HaveCount(2);
            CountsInstances.Seen[0].Should().NotBeSameAs(CountsInstances.Seen[1]);
        }
    }
}
