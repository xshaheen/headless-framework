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

    [Fact]
    public async Task should_translate_db_exception_thrown_while_reading_rows_after_cancellation()
    {
        // given
        await using var context = _CreateContext();
        await context.Database.OpenConnectionAsync(AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var driverFault = new SimulatedCancellationDbException("Operation cancelled by user.");

        // when
        var executeCancelled = async () =>
            await JobsLeaseStatement.ExecuteAsync<bool>(
                context,
                SqliteDialect.Instance,
                "SELECT 1",
                static _ => { },
                async (_, _) =>
                {
                    await cancellation.CancelAsync();
                    throw driverFault;
                },
                cancellation.Token
            );

        // then
        var cancelled = await executeCancelled.Should().ThrowAsync<OperationCanceledException>();
        cancelled.Which.InnerException.Should().BeSameAs(driverFault);
        cancelled.Which.CancellationToken.Should().Be(cancellation.Token);

        // And an uncancelled database fault while reading must still propagate unchanged.
        var uncancelledFault = new SimulatedCancellationDbException("I/O error.");
        var executeUncancelled = async () =>
            await JobsLeaseStatement.ExecuteAsync(
                context,
                SqliteDialect.Instance,
                "SELECT 1",
                static _ => { },
                (_, _) => Task.FromException<bool>(uncancelledFault),
                AbortToken
            );
        (await executeUncancelled.Should().ThrowAsync<SimulatedCancellationDbException>())
            .Which.Should()
            .BeSameAs(uncancelledFault);
    }

    [Fact]
    public async Task should_translate_db_exception_thrown_while_opening_connection_after_cancellation()
    {
        // given
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var driverFault = new SimulatedCancellationDbException("Operation cancelled by user.");
        var interceptor = new FaultOnOpenInterceptor(cancellation, driverFault);
        await using var leaseContext = _CreateSqlServerContext(interceptor);

        // when
        var executeLease = async () =>
            await JobsLeaseStatement.ExecuteAsync(
                leaseContext,
                SqliteDialect.Instance,
                "SELECT 1",
                static _ => { },
                static (_, _) => Task.FromResult(true),
                cancellation.Token
            );

        // then
        var leaseCancelled = await executeLease.Should().ThrowAsync<OperationCanceledException>();
        leaseCancelled.Which.InnerException.Should().BeSameAs(driverFault);
        leaseCancelled.Which.CancellationToken.Should().Be(cancellation.Token);

        // Sibling: JobsHeldConnection opens connections outside autonomous read/transaction wrappers too.
        using var heldCancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var heldFault = new SimulatedCancellationDbException("Operation cancelled by user.");
        await using var heldContext = _CreateSqlServerContext(new FaultOnOpenInterceptor(heldCancellation, heldFault));
        var executeHeld = async () =>
            await JobsHeldConnection.RunAsync(heldContext, static _ => Task.FromResult(true), heldCancellation.Token);
        var heldCancelled = await executeHeld.Should().ThrowAsync<OperationCanceledException>();
        heldCancelled.Which.InnerException.Should().BeSameAs(heldFault);
        heldCancelled.Which.CancellationToken.Should().Be(heldCancellation.Token);

        // Uncancelled connection-open failure must still propagate unchanged.
        var uncancelledFault = new SimulatedCancellationDbException("Login failed.");
        await using var uncancelledContext = _CreateSqlServerContext(
            new FaultOnOpenInterceptor(cancelBeforeThrow: null, uncancelledFault)
        );
        var executeUncancelled = async () =>
            await JobsLeaseStatement.ExecuteAsync(
                uncancelledContext,
                SqliteDialect.Instance,
                "SELECT 1",
                static _ => { },
                static (_, _) => Task.FromResult(true),
                AbortToken
            );
        (await executeUncancelled.Should().ThrowAsync<SimulatedCancellationDbException>())
            .Which.Should()
            .BeSameAs(uncancelledFault);
    }

    private static DbContext _CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder().UseSqlite("Data Source=:memory:").AddInterceptors(interceptors).Options);

    private static DbContext _CreateSqlServerContext(params IInterceptor[] interceptors) =>
        new(
            new DbContextOptionsBuilder()
                .UseSqlServer("Server=localhost;Database=fake")
                .AddInterceptors(interceptors)
                .Options
        );

    private sealed class SimulatedCancellationDbException(string message) : DbException(message);

    private sealed class FaultOnOpenInterceptor(CancellationTokenSource? cancelBeforeThrow, DbException fault)
        : DbConnectionInterceptor
    {
        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (cancelBeforeThrow is not null)
            {
                await cancelBeforeThrow.CancelAsync();
            }

            throw fault;
        }
    }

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
