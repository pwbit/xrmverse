using System.Data.Common;
using Xrmd.Abstractions;
using Xrmd.Core;
using Record = Xrmd.Model.Records.Record;

namespace Xrmd.Integration.Tests;

/// <summary>
/// S.2e3b Task 4 (plan Decision 5): each write bridge of <see cref="CoreSdkBridges"/> skipped its SDK helper when the helper's own guard
/// said it did nothing (no crossing counted, the row untouched) and otherwise crossed once, the helper's change read back into the
/// same <see cref="Record"/> (or its fault raised). (Task 5 added the bridges after the write, the audit ones, which went in S.2f1.)
/// The tests of a bridge whose helper moved to the model moved with it, onto the model member: S.2e3c2b Task 4 to
/// <see cref="Stage20ModelTests"/>, S.2e4a Task 3 to <see cref="RollupEdgeProbeTests"/>, S.2e4c1 Tasks 2 to 4 to
/// <see cref="MailEdgeProbeTests"/>, S.2e4d1 Tasks 2 and 3 to <see cref="ElasticEdgeProbeTests"/>, S.2f1 Task 3 (the audit bridge) to
/// <see cref="AuditWriteProbeTests.Audit_writes_cross_no_bridge"/>, S.2f3 Task 3 (the file bridges, the last ones) to
/// <see cref="FileRowProbeTests"/>. No fact is left; the class keeps the <see cref="Session"/> other tests use.
/// </summary>
public static class CoreSdkBridgeTests
{
    /// <summary>A session in a transaction that is never committed (also used by <see cref="SecurityModelTests"/>).</summary>
    internal sealed class Session : IAsyncDisposable
    {
        private DbConnection _connection = null!;
        private DbTransaction _transaction = null!;

        public DataSession S { get; private set; } = null!;

        public static async Task<Session> OpenAsync(string connectionString)
        {
            var session = new Session { _connection = await TestProvider.OpenAsync(connectionString) };
            session._transaction = await session._connection.BeginTransactionAsync();
            session.S = new DataSession(session._connection, session._transaction);
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
