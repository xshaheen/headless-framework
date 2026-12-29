// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Sql.Internal;

namespace System.Data.Common;

/// <summary>
/// Opens the connection of a store call that commits on its own, outside the caller's <see cref="TransactionScope" />.
/// </summary>
/// <remarks>
/// SqlClient and Npgsql join the ambient transaction while a connection opens. A store that opens its own connection
/// must not join it: the caller's rollback would undo a write the call already reported as done, and a scope that also
/// holds the caller's connection would need a distributed transaction to commit both.
/// </remarks>
internal static class HeadlessDbConnectionAutonomousExtensions
{
    private const string _SqliteConnectionTypeName = "Microsoft.Data.Sqlite.SqliteConnection";

    extension(DbConnection connection)
    {
        /// <summary>
        /// Reports whether autonomous work on <paramref name="connection" /> must detach onto the ThreadPool inside
        /// the caller's own <see langword="async" /> method before opening or starting a transaction, because
        /// <c>Microsoft.Data.Sqlite</c> executes open, <c>BEGIN IMMEDIATE</c>, and commands synchronously on the
        /// calling thread while waiting on another writer's busy timeout.
        /// </summary>
        /// <remarks>
        /// Yielding only inside <see cref="OpenAutonomousAsync" /> is not enough when a caller follows it with
        /// <c>BeginTransactionAsync</c> or a command: a pooled SQLite open completes in microseconds on the ThreadPool
        /// without taking a database lock, so the caller's <see langword="await" /> can observe a completed open task
        /// and run <c>BEGIN IMMEDIATE</c> synchronously on the thread holding an active SQLite unit of work.
        /// </remarks>
        public bool RequiresAutonomousThreadPoolDetach =>
            string.Equals(connection.GetType().FullName, _SqliteConnectionTypeName, StringComparison.Ordinal);

        /// <summary>Opens the connection without joining the caller's <see cref="TransactionScope" />.</summary>
        /// <param name="cancellationToken">Token to cancel the open.</param>
        public async Task OpenAutonomousAsync(CancellationToken cancellationToken)
        {
            if (connection.RequiresAutonomousThreadPoolDetach)
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }

            await connection.OpenAutonomousOnCurrentThreadAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Opens the connection without joining the caller's <see cref="TransactionScope" />, without yielding first,
        /// for callers that already detached onto the ThreadPool via <c>RequiresAutonomousThreadPoolDetach</c>.
        /// </summary>
        /// <param name="cancellationToken">Token to cancel the open.</param>
        public Task OpenAutonomousOnCurrentThreadAsync(CancellationToken cancellationToken)
        {
            return AmbientTransaction.RunSuppressedAsync((connection, cancellationToken), static state =>
                state.connection.OpenAsync(state.cancellationToken)
            );
        }

        /// <summary>The synchronous counterpart of <see cref="OpenAutonomousAsync" />.</summary>
        public void OpenAutonomous()
        {
            using var _ = new TransactionScope(TransactionScopeOption.Suppress);
            connection.Open();
        }
    }
}
