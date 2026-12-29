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
    extension(DbConnection connection)
    {
        /// <summary>Opens the connection without joining the caller's <see cref="TransactionScope" />.</summary>
        /// <param name="cancellationToken">Token to cancel the open.</param>
        public async Task OpenAutonomousAsync(CancellationToken cancellationToken)
        {
            await AmbientTransaction
                .RunSuppressedAsync((connection, cancellationToken), static state =>
                    state.connection.OpenAsync(state.cancellationToken)
                )
                .ConfigureAwait(false);
        }

        /// <summary>The synchronous counterpart of <see cref="OpenAutonomousAsync" />.</summary>
        public void OpenAutonomous()
        {
            using var _ = new TransactionScope(TransactionScopeOption.Suppress);
            connection.Open();
        }
    }
}
