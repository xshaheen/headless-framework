// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests.Provider;

public sealed class JobsStoreTransactionTests : TestBase
{
    [Fact]
    public async Task commit_does_not_mark_commit_started_when_token_is_already_cancelled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var factory = _CreateSqliteFactory(connection);

        var rowId = Guid.NewGuid();
        var commitStartedAfterThrow = true;

        using var cts = new CancellationTokenSource();
        var act = () =>
            JobsStoreTransaction.ExecuteAsync(
                factory,
                async (attempt, ct) =>
                {
                    attempt.DbContext.Rows.Add(new _ProbeRow { Id = rowId });
                    await attempt.DbContext.SaveChangesAsync(ct);

                    await cts.CancelAsync();
                    try
                    {
                        await attempt.CommitAsync(ct);
                    }
                    finally
                    {
                        commitStartedAfterThrow = attempt.CommitStarted;
                    }
                },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        commitStartedAfterThrow.Should().BeFalse("a pre-commit cancellation must not mark CommitStarted");

        await using var verify = await factory.CreateDbContextAsync(AbortToken);
        (await verify.Rows.AsNoTracking().AnyAsync(x => x.Id == rowId, AbortToken))
            .Should()
            .BeFalse("the pre-commit cancelled transaction must roll back");
    }

    [Fact]
    public async Task commit_completes_even_when_caller_token_cancels_mid_commit()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        using var cts = new CancellationTokenSource();
        var commitTokenCanBeCanceled = true;
        var interceptor = new CancelDuringCommitInterceptor(cts, token =>
            commitTokenCanBeCanceled = token.CanBeCanceled
        );
        var factory = _CreateSqliteFactory(connection, interceptor);

        var rowId = Guid.NewGuid();
        await JobsStoreTransaction.ExecuteAsync(
            factory,
            async (attempt, ct) =>
            {
                attempt.DbContext.Rows.Add(new _ProbeRow { Id = rowId });
                await attempt.DbContext.SaveChangesAsync(ct);
                await attempt.CommitAsync(ct);
            },
            cts.Token
        );

        commitTokenCanBeCanceled.Should().BeFalse("CommitAsync must pass CancellationToken.None once commit starts");
        await using var verify = await factory.CreateDbContextAsync(AbortToken);
        (await verify.Rows.AsNoTracking().AnyAsync(x => x.Id == rowId, AbortToken))
            .Should()
            .BeTrue("the committed row must survive a late mid-commit cancellation");
    }

    [Fact]
    public async Task execute_translates_pre_commit_database_exception_to_operation_canceled_when_token_cancelled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var factory = _CreateSqliteFactory(connection);

        var driverFault = SqlClientExceptions.Create(0);
        using var cts = new CancellationTokenSource();

        var act = () =>
            JobsStoreTransaction.ExecuteAsync(
                factory,
                async (_, _) =>
                {
                    await cts.CancelAsync();
                    throw driverFault;
                },
                cts.Token
            );

        var ex = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        ex.InnerException.Should().BeSameAs(driverFault);
        ex.CancellationToken.Should().Be(cts.Token);

        // Non-cancelled database faults must surface unchanged.
        var nonCancelledAct = () =>
            JobsStoreTransaction.ExecuteAsync(factory, (_, _) => Task.FromException(driverFault), AbortToken);
        (await nonCancelledAct.Should().ThrowAsync<SqlException>()).Which.Should().BeSameAs(driverFault);

        // Post-commit faults must not be masked as cancellation even if the caller token was cancelled.
        using var postCommitCts = new CancellationTokenSource();
        var postCommitAct = () =>
            JobsStoreTransaction.ExecuteAsync(
                factory,
                async (attempt, ct) =>
                {
                    await attempt.CommitAsync(ct);
                    await postCommitCts.CancelAsync();
                    throw driverFault;
                },
                postCommitCts.Token
            );
        (await postCommitAct.Should().ThrowAsync<SqlException>()).Which.Should().BeSameAs(driverFault);
    }

    [Fact]
    public async Task store_clock_read_translates_database_exception_to_operation_canceled_when_token_cancelled()
    {
        var driverFault = SqlClientExceptions.Create(0);
        using var cts = new CancellationTokenSource();

        var options = new DbContextOptionsBuilder<_ProbeDbContext>()
            .UseSqlServer("Server=127.0.0.1,1;Database=unused;Encrypt=False")
            .AddInterceptors(new CancelAndThrowOnOpenInterceptor(cts, driverFault))
            .Options;

        await using var context = new _ProbeDbContext(options);

        var act = async () => _ = await JobsStoreClock.GetStatementUtcNowAsync(context, cts.Token);
        var ex = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        ex.InnerException.Should().BeSameAs(driverFault);
        ex.CancellationToken.Should().Be(cts.Token);

        // Non-cancelled fault surfaces unchanged.
        var liveOptions = new DbContextOptionsBuilder<_ProbeDbContext>()
            .UseSqlServer("Server=127.0.0.1,1;Database=unused;Encrypt=False")
            .AddInterceptors(new CancelAndThrowOnOpenInterceptor(cts: null, driverFault))
            .Options;
        await using var liveContext = new _ProbeDbContext(liveOptions);

        var liveAct = async () => _ = await JobsStoreClock.TryGetStatementUtcNowAsync(liveContext, AbortToken);
        (await liveAct.Should().ThrowAsync<SqlException>()).Which.Should().BeSameAs(driverFault);
    }

    private static IDbContextFactory<_ProbeDbContext> _CreateSqliteFactory(
        SqliteConnection connection,
        params IInterceptor[] interceptors
    )
    {
        var builder = new DbContextOptionsBuilder<_ProbeDbContext>().UseSqlite(connection);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        var options = builder.Options;
        using var init = new _ProbeDbContext(options);
        init.Database.EnsureCreated();
        return new _SqliteContextFactory(options);
    }

    private sealed class _ProbeRow
    {
        public Guid Id { get; set; }
    }

    private sealed class _ProbeDbContext(DbContextOptions<_ProbeDbContext> options) : DbContext(options)
    {
        public DbSet<_ProbeRow> Rows => Set<_ProbeRow>();
    }

    private sealed class _SqliteContextFactory(DbContextOptions<_ProbeDbContext> options)
        : IDbContextFactory<_ProbeDbContext>
    {
        public _ProbeDbContext CreateDbContext() => new(options);
    }

    private sealed class CancelDuringCommitInterceptor(
        CancellationTokenSource cts,
        Action<CancellationToken> observeToken
    ) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            observeToken(cancellationToken);
            await cts.CancelAsync();
            return result;
        }
    }

    private sealed class CancelAndThrowOnOpenInterceptor(CancellationTokenSource? cts, Exception fault)
        : DbConnectionInterceptor
    {
        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (cts is not null)
            {
                await cts.CancelAsync();
            }

            throw fault;
        }
    }
}
