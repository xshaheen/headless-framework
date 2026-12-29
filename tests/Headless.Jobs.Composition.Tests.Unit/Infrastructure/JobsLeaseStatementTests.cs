// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Jobs.Infrastructure;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests.Infrastructure;

/// <summary>What a lease statement leaves behind on SQLite when it does not get to its commit.</summary>
public sealed class JobsLeaseStatementTests : TestBase
{
    [Fact]
    public async Task should_close_the_connection_when_the_transaction_does_not_start()
    {
        // given
        await using var context = _CreateContext(new RefusedTransactions());

        // when
        var execute = async () =>
            await JobsLeaseStatement.ExecuteAsync(
                context,
                SqliteDialect.Instance,
                "SELECT 1",
                static _ => { },
                static (_, _) => Task.FromResult(true),
                AbortToken
            );

        // then
        await execute.Should().ThrowAsync<SqliteException>();
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }

    [Fact]
    public async Task should_store_nothing_when_cancelled_before_the_commit()
    {
        // given
        await using var context = _CreateContext();
        await context.Database.OpenConnectionAsync(AbortToken);
        await context.Database.ExecuteSqlRawAsync("CREATE TABLE leases (id INTEGER)", AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var execute = async () =>
            await JobsLeaseStatement.ExecuteAsync(
                context,
                SqliteDialect.Instance,
                "INSERT INTO leases VALUES (1) RETURNING id",
                static _ => { },
                async (_, _) =>
                {
                    await cancellation.CancelAsync();

                    return true;
                },
                cancellation.Token
            );

        // then
        await execute.Should().ThrowAsync<OperationCanceledException>();
        var stored = await context
            .Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM leases")
            .SingleAsync(AbortToken);
        stored.Should().Be(0);
    }

    private static DbContext _CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder().UseSqlite("Data Source=:memory:").AddInterceptors(interceptors).Options);

    /// <summary>Refuses every transaction, as SQLite does while another connection keeps the file locked.</summary>
    private sealed class RefusedTransactions : DbTransactionInterceptor
    {
        private const int _Busy = 5;

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        ) => throw new SqliteException("database is locked", _Busy);
    }
}
