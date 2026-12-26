using System.Reflection;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xrmd.Core.Errors;
using Xrmd.Pipeline.Native;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Tests.Native;

/// <summary>
/// The calls of a native plug-in's record services (S.4a, Decision 11): one at a time, their failures mapped as the organization service
/// of an SDK plug-in maps them (a fault keeps its code, a deadlock the SQL code, anything else 0x80040216), refused once the run ended.
/// </summary>
public sealed class NativeCallGateTests
{
    private const string Ended =
        "The plug-in execution has ended (it timed out or the request was cancelled); its record service can no longer be used.";

    [Fact]
    public async Task A_fault_keeps_its_code_and_message()
    {
        var gate = new NativeCallGate(CancellationToken.None);

        var act = () => gate.CallAsync<int>(_ => throw new XrmdFaultException(ErrorCodes.ObjectDoesNotExist, "account With Id = 1 Does Not Exist", 404));

        var refused = (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which;
        refused.ErrorCode.Should().Be(ErrorCodes.ObjectDoesNotExist);
        refused.Message.Should().Be("account With Id = 1 Does Not Exist");
    }

    [Fact]
    public async Task A_deadlock_keeps_the_code_of_the_sql_error()
    {
        var gate = new NativeCallGate(CancellationToken.None);

        var act = () => gate.CallAsync<int>(_ => throw SqlServerError(1205));

        var refused = (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which;
        refused.ErrorCode.Should().Be(ErrorCodes.SqlError);
        refused.Message.Should().Be(SqlFaults.DeadlockMessage);
    }

    [Fact]
    public async Task Any_other_exception_is_unexpected_with_its_message()
    {
        var gate = new NativeCallGate(CancellationToken.None);

        var act = () => gate.CallAsync<int>(_ => throw new NotSupportedException("Request 'Nope' is not supported yet."));

        var refused = (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which;
        refused.ErrorCode.Should().Be(ErrorCodes.Unexpected);
        refused.ErrorCode.Should().Be(unchecked((int)0x80040216));
        refused.Message.Should().Be("Request 'Nope' is not supported yet.");
    }

    [Fact]
    public async Task HasEnded_is_true_as_soon_as_the_plugin_token_is_cancelled()
    {
        using var token = new CancellationTokenSource();
        var gate = new NativeCallGate(token.Token);
        bool? seen = null;
        // Registered after the gate was built: the token runs this callback before the gate's own.
        using var registration = token.Token.Register(() => seen = gate.HasEnded);

        await token.CancelAsync();

        seen.Should().BeTrue();
        gate.HasEnded.Should().BeTrue();
    }

    [Fact]
    public async Task A_call_after_the_run_ended_is_refused_without_running()
    {
        using var token = new CancellationTokenSource();
        var gate = new NativeCallGate(token.Token);
        await token.CancelAsync();
        var ran = false;

        var act = () => gate.CallAsync(_ =>
        {
            ran = true;
            return Task.FromResult(1);
        });

        var refused = (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which;
        refused.ErrorCode.Should().Be(ErrorCodes.UnexpectedPluginException);
        refused.Message.Should().Be(Ended);
        ran.Should().BeFalse();
    }

    [Fact]
    public async Task A_call_interrupted_by_the_end_of_the_run_is_the_ended_fault()
    {
        using var token = new CancellationTokenSource();
        var gate = new NativeCallGate(token.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var call = gate.CallAsync(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 1;
        });
        await started.Task;
        await token.CancelAsync();

        Func<Task> act = () => call;
        var refused = (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which;
        refused.ErrorCode.Should().Be(ErrorCodes.UnexpectedPluginException);
        refused.Message.Should().Be(Ended);
    }

    [Fact]
    public async Task Revoke_waits_for_the_call_in_flight_then_refuses_every_call()
    {
        using var token = new CancellationTokenSource();
        var gate = new NativeCallGate(token.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = gate.CallAsync(async _ =>
        {
            started.SetResult();
            await release.Task;
            return 7;
        });
        await started.Task;

        var revoke = gate.RevokeAsync(TimeSpan.FromSeconds(10));
        revoke.IsCompleted.Should().BeFalse("a call is in flight");
        release.SetResult();

        (await call).Should().Be(7);
        (await revoke).Should().BeTrue();
        var later = () => gate.CallAsync(_ => Task.FromResult(1));
        (await later.Should().ThrowExactlyAsync<RecordServiceException>()).Which.Message.Should().Be(Ended);
    }

    [Fact]
    public async Task A_call_waiting_for_its_turn_is_refused_at_the_revoke()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.CallAsync(async _ =>
        {
            await release.Task;
            return 1;
        });
        var waiting = gate.CallAsync(_ => Task.FromResult(2));
        waiting.IsCompleted.Should().BeFalse("the first call holds the gate");

        var revoke = gate.RevokeAsync(TimeSpan.FromSeconds(10));

        Func<Task> act = () => waiting;
        (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which.Message.Should().Be(Ended);
        release.SetResult();
        (await first).Should().Be(1);
        (await revoke).Should().BeTrue();
    }

    [Fact]
    public async Task Revoke_is_false_when_the_call_in_flight_outlives_its_timeout()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = gate.CallAsync(async _ =>
        {
            await release.Task;
            return 1;
        });

        (await gate.RevokeAsync(TimeSpan.FromMilliseconds(50))).Should().BeFalse();

        release.SetResult();
        await call;
    }

    [Fact]
    public async Task A_call_whose_own_token_is_cancelled_is_cancelled_without_running()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        using var own = new CancellationTokenSource();
        await own.CancelAsync();
        var ran = false;

        var act = () => gate.CallAsync(_ =>
        {
            ran = true;
            return Task.FromResult(1);
        }, own.Token);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(own.Token);
        ran.Should().BeFalse();
        (await gate.CallAsync(_ => Task.FromResult(2))).Should().Be(2, "the run goes on");
    }

    [Fact]
    public async Task A_call_runs_with_its_own_token_and_is_cancelled_by_it()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        using var own = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var call = gate.CallAsync<int>(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("not reached");
        }, own.Token);
        await started.Task;
        await own.CancelAsync();

        Func<Task> act = () => call;
        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(own.Token);
        (await gate.CallAsync(_ => Task.FromResult(2))).Should().Be(2, "the run goes on");
    }

    [Fact]
    public async Task A_call_cancelled_by_its_own_token_is_a_cancellation_whatever_it_failed_with()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        using var own = new CancellationTokenSource();

        var act = () => gate.CallAsync<int>(async _ =>
        {
            await own.CancelAsync();
            // A database driver may answer a cancelled command with its own error.
            throw new InvalidOperationException("Operation cancelled by user.");
        }, own.Token);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(own.Token);
    }

    [Fact]
    public async Task A_call_waiting_for_its_turn_is_cancelled_by_its_own_token()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.CallAsync(async _ =>
        {
            await release.Task;
            return 1;
        });
        using var own = new CancellationTokenSource();
        var waiting = gate.CallAsync(_ => Task.FromResult(2), own.Token);
        waiting.IsCompleted.Should().BeFalse("the first call holds the gate");

        await own.CancelAsync();

        Func<Task> act = () => waiting;
        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(own.Token);
        release.SetResult();
        (await first).Should().Be(1);
    }

    [Fact]
    public async Task The_end_of_the_run_wins_over_the_calls_own_token()
    {
        using var run = new CancellationTokenSource();
        var gate = new NativeCallGate(run.Token);
        using var own = new CancellationTokenSource();
        await run.CancelAsync();
        await own.CancelAsync();

        var act = () => gate.CallAsync(_ => Task.FromResult(1), own.Token);

        (await act.Should().ThrowExactlyAsync<RecordServiceException>()).Which.Message.Should().Be(Ended);
        gate.HasEnded.Should().BeTrue();
    }

    [Fact]
    public async Task Calls_run_one_at_a_time()
    {
        var gate = new NativeCallGate(CancellationToken.None);
        var running = 0;
        var most = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => gate.CallAsync(async _ =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await Task.Delay(10);
            Interlocked.Decrement(ref running);
            return i;
        }))));

        most.Should().Be(1);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>A SQL Server error of <paramref name="number"/> (its constructors are internal).</summary>
    private static SqlException SqlServerError(int number)
    {
        const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance;
        var errorCtor = typeof(SqlError).GetConstructors(Internal)
            .Where(c => c.GetParameters() is [{ ParameterType: var first }, ..] && first == typeof(int))
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var args = errorCtor.GetParameters()
            .Select((p, i) => i == 0 ? number : Default(p.ParameterType)).ToArray();
        var error = (SqlError)errorCtor.Invoke(args);
        var errors = (SqlErrorCollection)typeof(SqlErrorCollection).GetConstructor(Internal, Type.EmptyTypes)!.Invoke(null);
        typeof(SqlErrorCollection).GetMethod("Add", Internal, [typeof(SqlError)])!.Invoke(errors, [error]);
        var create = typeof(SqlException).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "CreateException" && m.GetParameters() is [{ ParameterType: var e }, { ParameterType: var v }, ..]
                        && e == typeof(SqlErrorCollection) && v == typeof(string))
            .OrderBy(m => m.GetParameters().Length)
            .First();
        return (SqlException)create.Invoke(null, [errors, "16.00.0000"])!;
    }

    private static object? Default(Type type) => type == typeof(string) ? "test" : type.IsValueType ? Activator.CreateInstance(type) : null;
}
