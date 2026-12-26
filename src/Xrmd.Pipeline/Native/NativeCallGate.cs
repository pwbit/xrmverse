using Xrmd.Core.Errors;
using Xrmd.Plugins;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The calls of one native plug-in run to its record services (S.4a, Decision 11): one at a time (the calls share the step's connection
/// and transaction), each with <paramref name="pluginToken"/>, every failure turned into a <see cref="RecordServiceException"/> with the
/// code of the organization service of an SDK plug-in: a fault keeps its code and message, a deadlock or a database timeout the code of
/// <see cref="SqlFaults"/>, anything else <see cref="ErrorCodes.Unexpected"/> and its message. Once <paramref name="pluginToken"/> is
/// cancelled (the plug-in timed out, the request was cancelled or the plug-in returned) every call fails with <see cref="EndedMessage"/>
/// without touching the connection, and <see cref="RevokeAsync"/> waits for the call in flight. A call's own token cancels that call
/// alone: before it runs or while it waits for its turn, nothing is touched; while it runs, it runs with that token too; either way it
/// ends with an <see cref="OperationCanceledException"/> of that token and the run goes on.
/// </summary>
internal sealed class NativeCallGate(CancellationToken pluginToken)
{
    /// <summary>The message of a call made after the plug-in's run has ended.</summary>
    public const string EndedMessage =
        "The plug-in execution has ended (it timed out or the request was cancelled); its record service can no longer be used.";

    /// <summary>One call at a time; held for good by <see cref="RevokeAsync"/> once the call in flight (if any) is over.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Cancelled with the plug-in token or by <see cref="RevokeAsync"/>: no call starts or waits for its turn after it.</summary>
    private readonly CancellationTokenSource _closed = CancellationTokenSource.CreateLinkedTokenSource(pluginToken);

    /// <summary>
    /// Waits (at most <paramref name="timeout"/>) for the call in flight to end, then keeps every later call out; a call waiting for
    /// its turn is refused at once. The caller cancels the plug-in token first, so a call in flight is being cancelled.
    /// </summary>
    /// <returns>False when a call was still in flight after <paramref name="timeout"/>.</returns>
    public async Task<bool> RevokeAsync(TimeSpan timeout)
    {
        await _closed.CancelAsync().ConfigureAwait(false);
        return await _gate.WaitAsync(timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// True once the run has ended (<paramref name="pluginToken"/> cancelled or <see cref="RevokeAsync"/> called). The plug-in token's
    /// own flag is read too (S.4b, Decision 3f): it is set before any of its callbacks runs, while <c>_closed</c> is cancelled by one of
    /// them, possibly after a callback that already reads this.
    /// </summary>
    public bool HasEnded => pluginToken.IsCancellationRequested || _closed.IsCancellationRequested;

    /// <summary>
    /// Runs <paramref name="operation"/> as described on the class, with a token cancelled by the end of the run or by
    /// <paramref name="callToken"/>.
    /// </summary>
    /// <exception cref="RecordServiceException">The operation failed, or the run has ended.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="callToken"/> cancelled the call.</exception>
    public async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken callToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (_closed.IsCancellationRequested) throw Ended();
        callToken.ThrowIfCancellationRequested();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, callToken);
        try
        {
            await _gate.WaitAsync(waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (_closed.IsCancellationRequested) throw Ended();
            throw new OperationCanceledException(callToken);
        }

        using var running = CancellationTokenSource.CreateLinkedTokenSource(pluginToken, callToken);
        try
        {
            if (_closed.IsCancellationRequested) throw Ended();
            return await operation(running.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!pluginToken.IsCancellationRequested && callToken.IsCancellationRequested)
        {
            // Whatever a call cancelled by its own token failed with (a cancellation, a database "operation cancelled"...).
            throw new OperationCanceledException(callToken);
        }
        catch (XrmdFaultException ex) when (!pluginToken.IsCancellationRequested)
        {
            throw new RecordServiceException(ex.ErrorCode, ex.Message);
        }
        catch (Exception ex) when (!pluginToken.IsCancellationRequested && SqlFaults.Translate(ex) is not null)
        {
            // A deadlock or a database timeout: the plug-in sees the code of the SQL error; the transaction is doomed by the caller.
            var sql = SqlFaults.Translate(ex)!;
            throw new RecordServiceException(sql.ErrorCode, sql.Message);
        }
        catch (Exception ex) when (!pluginToken.IsCancellationRequested && ex is not RecordServiceException and not OperationCanceledException)
        {
            // Not a fault (an unsupported message, a value the API cannot pass...): the plug-in still sees a refused call.
            throw new RecordServiceException(ErrorCodes.Unexpected, ex.Message);
        }
        catch (Exception) when (pluginToken.IsCancellationRequested)
        {
            // Whatever an interrupted call failed with (a cancellation, a database "operation cancelled"...).
            throw Ended();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static RecordServiceException Ended() => new(ErrorCodes.UnexpectedPluginException, EndedMessage);
}
