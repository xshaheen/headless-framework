// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Transactions;
using Headless.Testing.Tests;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Tests;

/// <summary>
/// A store statement on a context whose application configured a retrying execution strategy, and the driver calls a
/// timed-out command transient, as Npgsql does.
/// </summary>
public sealed class EfStoreStatementTests : TestBase
{
    [Fact]
    public async Task should_send_a_statement_that_ran_past_its_timeout_once()
    {
        // given
        await using var context = _CreateContext();
        var attempts = 0;

        // when
        var act = async () =>
            await context.RunStatementAsync<int>(
                _ =>
                {
                    attempts++;

                    throw new FakeDriverException(new TimeoutException());
                },
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<FakeDriverException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_repeat_a_statement_that_met_another_transient_fault()
    {
        // given
        await using var context = _CreateContext();
        var attempts = 0;

        // when
        var result = await context.RunStatementAsync(
            ct => ++attempts == 1 ? throw new FakeDriverException(innerException: null) : _SelectAsync(context, ct),
            AbortToken
        );

        // then
        result.Should().Equal(1);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_repeat_a_connection_that_did_not_open_in_time()
    {
        // given: the driver raises the same fault for a connection that did not open as for a slow command
        var opening = new FirstOpenTimeoutInterceptor();
        await using var context = _CreateContext(opening);
        var attempts = 0;

        // when
        var result = await context.RunStatementAsync(
            ct =>
            {
                attempts++;

                return _SelectAsync(context, ct);
            },
            AbortToken
        );

        // then
        result.Should().Equal(1);
        opening.Attempts.Should().Be(2);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task should_leave_a_retry_to_the_strategy_that_is_already_running()
    {
        // given: a statement inside an outer strategy, which owns the decision to run the whole operation again
        await using var context = _CreateContext();
        var attempts = 0;

        // when
        var result = await context
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                ct =>
                    context.RunStatementAsync(
                        token =>
                            ++attempts == 1
                                ? throw new FakeDriverException(innerException: null)
                                : _SelectAsync(context, token),
                        ct
                    ),
                AbortToken
            );

        // then
        result.Should().Equal(1);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_run_an_autonomous_statement_outside_a_callers_transaction_scope()
    {
        // given
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var callers = Transaction.Current;
        var seen = callers;

        // when
        var result = await new ContextFactory().RunAutonomousStatementAsync(
            (context, ct) =>
            {
                seen = Transaction.Current;

                return _SelectAsync(context, ct);
            },
            AbortToken
        );

        // then
        result.Should().Equal(1);
        seen.Should().BeNull();
        Transaction.Current.Should().BeSameAs(callers).And.NotBeNull();
    }

    private static Task<List<int>> _SelectAsync(DbContext context, CancellationToken cancellationToken)
    {
        return context.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").ToListAsync(cancellationToken);
    }

    private static DbContext _CreateContext(params IInterceptor[] interceptors)
    {
        return new DbContext(
            new DbContextOptionsBuilder()
                .UseSqlite("Data Source=:memory:", sqlite =>
                    sqlite.ExecutionStrategy(dependencies => new RetryingStrategy(dependencies))
                )
                .AddInterceptors(interceptors)
                .Options
        );
    }

    private sealed class ContextFactory : IDbContextFactory<DbContext>
    {
        public DbContext CreateDbContext() => _CreateContext();
    }

    private sealed class RetryingStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is FakeDriverException;
    }

    private sealed class FakeDriverException(Exception? innerException)
        : DbException("The driver calls this fault transient.", innerException);

    private sealed class FirstOpenTimeoutInterceptor : DbConnectionInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            return ++Attempts == 1
                ? throw new FakeDriverException(new TimeoutException())
                : ValueTask.FromResult(result);
        }
    }
}
