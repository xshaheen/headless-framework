// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using System.Transactions;
using Headless.Sql;
using Headless.Testing.Tests;
using Headless.Threading;
using IsolationLevel = System.Data.IsolationLevel;

namespace Tests;

public sealed class SqlAutonomousTransactionTests : TestBase
{
    [Fact]
    public async Task should_commit_the_attempt_and_return_its_result()
    {
        var connections = new List<FakeConnection>();

        var result = await SqlAutonomousTransaction.RunAsync(
            "test.call",
            () => SqlAutonomousFakes.Track(connections),
            static (_, _, _) => Task.FromResult(42),
            TimeProvider.System,
            AbortToken
        );

        result.Should().Be(42);
        connections.Should().ContainSingle();
        connections[0].Transactions.Should().ContainSingle().Which.Committed.Should().BeTrue();
        connections[0].Transactions[0].IsolationLevel.Should().Be(IsolationLevel.ReadCommitted);
        connections[0].WasDisposed.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_refuse_a_blank_operation_before_opening_a_connection(string operation)
    {
        var connections = new List<FakeConnection>();

        var run = async () =>
            await SqlAutonomousTransaction.RunAsync(
                operation,
                () => SqlAutonomousFakes.Track(connections),
                static (_, _, _) => Task.FromResult(42),
                TimeProvider.System,
                AbortToken
            );
        var retry = async () =>
            await SqlAutonomousTransaction.RetryAsync(
                operation,
                static (_, _) => Task.FromResult(42),
                TimeProvider.System,
                cancellationToken: AbortToken
            );

        await run.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(operation));
        await retry.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(operation));
        connections.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_outside_a_callers_transaction_scope(bool isCompleted)
    {
        var ranOutside = false;
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        if (isCompleted)
        {
            // From here until the scope ends, reading the ambient transaction throws.
            scope.Complete();
        }

        var result = await SqlAutonomousTransaction.RetryAsync(
            "test.call",
            async (_, _) =>
            {
                await Task.Yield();
                ranOutside = Transaction.Current is null;

                return 42;
            },
            TimeProvider.System,
            cancellationToken: AbortToken
        );

        result.Should().Be(42);
        ranOutside.Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_a_callers_thread_bound_transaction_scope_in_place()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ranOutside = false;
        Task<int> call;

        // A scope without the async-flow option belongs to its thread, so only the start of the call runs inside it.
        using (new TransactionScope())
        {
            var callers = Transaction.Current;

            call = SqlAutonomousTransaction
                .RetryAsync(
                    "test.call",
                    async (_, _) =>
                    {
                        ranOutside = Transaction.Current is null;
                        await release.Task;

                        return 42;
                    },
                    TimeProvider.System,
                    cancellationToken: AbortToken
                )
                .AsTask();

            Transaction.Current.Should().Be(callers);
        }

        release.SetResult();

        (await call).Should().Be(42);
        ranOutside.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_not_leave_a_disposed_ambient_transaction_after_a_callers_thread_bound_scope_ends(
        bool isCompleted
    )
    {
        ExceptionDispatchInfo? failure = null;

        // Run on a dedicated thread so a regression cannot poison a shared ThreadPool thread for other tests.
        var thread = new Thread(() =>
        {
            try
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource();
                var ranOutside = false;
                Task<int> call;

                using (var outer = new TransactionScope())
                {
                    var callers = Transaction.Current;

                    if (isCompleted)
                    {
                        outer.Complete();
                    }

                    call = SqlAutonomousTransaction
                        .RetryAsync(
                            "test.call",
                            async (_, _) =>
                            {
                                ranOutside = Transaction.Current is null;
                                started.SetResult();
                                await release.Task.ConfigureAwait(false);

                                return 42;
                            },
                            TimeProvider.System,
                            cancellationToken: AbortToken
                        )
                        .AsTask();

                    if (!isCompleted)
                    {
                        Transaction.Current.Should().Be(callers);
                    }
                }

                started.Task.GetAwaiter().GetResult();
                release.SetResult();

                call.GetAwaiter().GetResult().Should().Be(42);
                ranOutside.Should().BeTrue();
                Transaction.Current.Should().BeNull();

                // Constructing a new scope on the same thread must not observe the disposed outer transaction.
                using var next = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
                Transaction.Current.Should().NotBeNull();
            }
#pragma warning disable CA1031 // Captured so the test thread rethrows the exact failure on Join.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    public static TheoryData<string> TransientFaults => ["driver-flag", "40001", "40P01"];

    [Theory]
    [MemberData(nameof(TransientFaults))]
    public async Task should_retry_a_transient_fault_from_the_body_on_a_new_connection(string fault)
    {
        var connections = new List<FakeConnection>();
        var attempts = 0;

        var result = await SqlAutonomousTransaction.RunAsync(
            "test.call",
            () => SqlAutonomousFakes.Track(connections),
            (_, _, _) => ++attempts == 1 ? throw SqlAutonomousFakes.Transient(fault) : Task.FromResult(attempts),
            TimeProvider.System,
            AbortToken
        );

        result.Should().Be(2);
        connections
            .Should()
            .HaveCount(2, "a failed attempt's transaction is gone, so the retry starts on a fresh connection");
        connections[0].Transactions[0].Committed.Should().BeFalse();
        connections[0].WasDisposed.Should().BeTrue();
        connections[1].Transactions[0].Committed.Should().BeTrue();
    }

    [Fact]
    public async Task should_retry_a_transient_fault_from_the_transaction_begin()
    {
        var connections = new List<FakeConnection>();

        var result = await SqlAutonomousTransaction.RunAsync(
            "test.call",
            () =>
                SqlAutonomousFakes.Track(
                    connections,
                    beginFault: connections.Count == 0 ? SqlAutonomousFakes.Transient("driver-flag") : null
                ),
            static (_, _, _) => Task.FromResult(7),
            TimeProvider.System,
            AbortToken
        );

        result.Should().Be(7);
        connections.Should().HaveCount(2);
        connections[0].Transactions.Should().BeEmpty();
        connections[1].Transactions[0].Committed.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_retry_a_transient_fault_from_the_commit_and_surface_it_unchanged()
    {
        var connections = new List<FakeConnection>();
        var commitFault = SqlAutonomousFakes.Transient("40001");
        var bodyRuns = 0;

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync(
                "test.call",
                () => SqlAutonomousFakes.Track(connections, commitFault: commitFault),
                (_, _, _) => Task.FromResult(++bodyRuns),
                TimeProvider.System,
                AbortToken
            );

        (await act.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(commitFault);
        bodyRuns.Should().Be(1, "the commit may have landed on the server, so a retry could apply the call twice");
        connections.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_retry_a_non_transient_fault(bool isDatabaseFault)
    {
        var connections = new List<FakeConnection>();
        Exception fault = isDatabaseFault
            ? new FakeDbException(isTransient: false, sqlState: "23505")
            : new InvalidOperationException("not a database fault");

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track(connections),
                (_, _, _) => throw fault,
                TimeProvider.System,
                AbortToken
            );

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
        connections.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_surface_a_database_fault_raised_after_the_caller_cancelled_as_the_cancellation(
        bool isTransient
    )
    {
        using var cancellation = new CancellationTokenSource();
        var connections = new List<FakeConnection>();
        var fault = new FakeDbException(isTransient);

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track(connections),
                async (_, _, _) =>
                {
                    // SqlClient reports a command it cancelled mid-flight this way: a provider error, not a cancellation.
                    await cancellation.CancelAsync();

                    throw fault;
                },
                TimeProvider.System,
                cancellation.Token
            );

        var canceled = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        canceled.CancellationToken.Should().Be(cancellation.Token);
        canceled.InnerException.Should().BeSameAs(fault);
        connections.Should().ContainSingle("a cancelled call is never retried");
    }

    [Fact]
    public async Task should_carry_the_wrapped_database_fault_as_the_inner_exception_when_the_caller_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var databaseFault = new FakeDbException(isTransient: false);
        // EF reports a failed SaveChanges as a DbUpdateException wrapping the driver's exception.
        var wrapper = new InvalidOperationException("an update failed", databaseFault);

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track([]),
                async (_, _, _) =>
                {
                    await cancellation.CancelAsync();

                    throw wrapper;
                },
                TimeProvider.System,
                cancellation.Token
            );

        var canceled = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        canceled.CancellationToken.Should().Be(cancellation.Token);
        canceled.InnerException.Should().BeSameAs(databaseFault, "a caller reads the driver's error, not its wrapper");
    }

    [Fact]
    public async Task should_keep_a_commit_fault_type_when_the_caller_cancelled_before_the_commit_failed()
    {
        using var cancellation = new CancellationTokenSource();
        var commitFault = new FakeDbException(isTransient: false);

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync(
                "test.call",
                () => SqlAutonomousFakes.Track([], commitFault: commitFault),
                async (_, _, _) =>
                {
                    await cancellation.CancelAsync();

                    return 1;
                },
                TimeProvider.System,
                cancellation.Token
            );

        (await act.Should().ThrowAsync<FakeDbException>())
            .Which.Should()
            .BeSameAs(commitFault, "the commit may have landed, so a cancellation would misreport the outcome");
    }

    [Fact]
    public async Task should_surface_a_bare_invalid_operation_exception_raised_after_the_caller_cancelled_as_the_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var connections = new List<FakeConnection>();
        var fault = new InvalidOperationException("Operation cancelled by user.");

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track(connections),
                async (_, _, _) =>
                {
                    await cancellation.CancelAsync();

                    throw fault;
                },
                TimeProvider.System,
                cancellation.Token
            );

        var canceled = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        canceled.CancellationToken.Should().Be(cancellation.Token);
        canceled.InnerException.Should().BeSameAs(fault);
        connections.Should().ContainSingle();
    }

    [Fact]
    public async Task should_keep_a_fault_that_is_not_a_database_fault_when_the_caller_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var fault = new FormatException("not a database fault");

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track([]),
                async (_, _, _) =>
                {
                    await cancellation.CancelAsync();

                    throw fault;
                },
                TimeProvider.System,
                cancellation.Token
            );

        (await act.Should().ThrowAsync<FormatException>()).Which.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task should_pass_a_driver_cancellation_through_without_wrapping_it_again()
    {
        using var cancellation = new CancellationTokenSource();
        var canceled = new OperationCanceledException("driver cancel");

        var act = async () =>
            await SqlAutonomousTransaction.RetryAsync<int>(
                "test.call",
                async (_, _) =>
                {
                    await cancellation.CancelAsync();

                    throw canceled;
                },
                TimeProvider.System,
                cancellationToken: cancellation.Token
            );

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(canceled);
    }

    [Fact]
    public async Task should_give_up_after_the_last_attempt_and_surface_the_fault()
    {
        var connections = new List<FakeConnection>();

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track(connections),
                (_, _, _) => throw SqlAutonomousFakes.Transient("40P01"),
                TimeProvider.System,
                AbortToken
            );

        await act.Should().ThrowAsync<FakeDbException>();
        connections.Should().HaveCount(TransientRetry.MaxAttempts);
    }

    [Fact]
    public async Task should_commit_even_when_cancelled_after_the_statements_decided()
    {
        using var cancellation = new CancellationTokenSource();
        var connections = new List<FakeConnection>();

        var result = await SqlAutonomousTransaction.RunAsync(
            "test.call",
            () => SqlAutonomousFakes.Track(connections),
            async (_, _, _) =>
            {
                // The write has been decided; the caller is about to be told it happened.
                await cancellation.CancelAsync();

                return 1;
            },
            TimeProvider.System,
            cancellation.Token
        );

        result.Should().Be(1);
        connections[0].Transactions[0].Committed.Should().BeTrue();
    }

    [Fact]
    public async Task should_report_each_retry_with_the_number_of_the_attempt_about_to_run()
    {
        var retries = new List<(Exception Fault, int AttemptNumber)>();
        var fault = SqlAutonomousFakes.Transient("40001");

        var act = async () =>
            await SqlAutonomousTransaction.RetryAsync<int>(
                "test.call",
                (_, _) => throw fault,
                TimeProvider.System,
                (ex, attemptNumber) => retries.Add((ex, attemptNumber)),
                AbortToken
            );

        await act.Should().ThrowAsync<FakeDbException>();
        retries.Should().Equal((fault, 2), (fault, 3));
    }

    [Fact]
    public async Task should_give_each_attempt_its_own_commit_marker()
    {
        var attempts = new List<SqlAutonomousAttempt>();

        var result = await SqlAutonomousTransaction.RetryAsync(
            "test.call",
            (attempt, _) =>
            {
                attempts.Add(attempt);

                return attempts.Count == 1
                    ? throw SqlAutonomousFakes.Transient("40P01")
                    : Task.FromResult(attempt.CommitStarted);
            },
            TimeProvider.System,
            cancellationToken: AbortToken
        );

        result.Should().BeFalse("a retry starts before its own commit, whatever the previous attempt reached");
        attempts.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_not_retry_a_transient_fault_once_the_attempt_marked_its_commit()
    {
        var runs = 0;
        var fault = SqlAutonomousFakes.Transient("driver-flag");

        var act = async () =>
            await SqlAutonomousTransaction.RetryAsync<int>(
                "test.call",
                (attempt, _) =>
                {
                    runs++;
                    attempt.MarkCommitStarted();

                    throw fault;
                },
                TimeProvider.System,
                cancellationToken: AbortToken
            );

        (await act.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(fault);
        runs.Should().Be(1);
    }

    [Fact]
    public async Task should_not_repeat_a_statement_that_ran_past_its_timeout()
    {
        var connections = new List<FakeConnection>();
        var fault = SqlAutonomousFakes.DriverTimeout();

        var act = async () =>
            await SqlAutonomousTransaction.RunAsync<int>(
                "test.call",
                () => SqlAutonomousFakes.Track(connections),
                (_, _, _) => throw fault,
                TimeProvider.System,
                AbortToken
            );

        (await act.Should().ThrowAsync<FakeDbException>()).Which.Should().BeSameAs(fault);
        connections.Should().ContainSingle();
    }

    [Fact]
    public async Task should_retry_a_timeout_raised_while_the_connection_opens()
    {
        var connections = new List<FakeConnection>();

        var result = await SqlAutonomousTransaction.RunAsync(
            "test.call",
            () =>
                SqlAutonomousFakes.Track(
                    connections,
                    openFault: connections.Count == 0 ? SqlAutonomousFakes.DriverTimeout() : null
                ),
            static (_, _, _) => Task.FromResult(42),
            TimeProvider.System,
            AbortToken
        );

        result.Should().Be(42);
        connections.Should().HaveCount(2, "no statement ran on the connection that never opened");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task should_repeat_a_timed_out_attempt_only_when_it_never_opened_its_connection(
        bool connectionOpened,
        int expectedRuns
    )
    {
        var runs = 0;

        var act = async () =>
            await SqlAutonomousTransaction.RetryAsync(
                "test.call",
                (attempt, _) =>
                {
                    if (++runs > 1)
                    {
                        return Task.FromResult(runs);
                    }

                    if (connectionOpened)
                    {
                        attempt.MarkConnectionOpened();
                    }

                    throw SqlAutonomousFakes.DriverTimeout();
                },
                TimeProvider.System,
                cancellationToken: AbortToken
            );

        if (connectionOpened)
        {
            await act.Should().ThrowAsync<FakeDbException>();
        }
        else
        {
            await act.Should().NotThrowAsync();
        }

        runs.Should().Be(expectedRuns);
    }

    [Fact]
    public async Task should_still_retry_another_transient_fault_once_the_connection_opened()
    {
        var runs = 0;

        var result = await SqlAutonomousTransaction.RetryAsync(
            "test.call",
            (attempt, _) =>
            {
                attempt.MarkConnectionOpened();

                return ++runs == 1 ? throw SqlAutonomousFakes.Transient("40P01") : Task.FromResult(runs);
            },
            TimeProvider.System,
            cancellationToken: AbortToken
        );

        result.Should().Be(2);
    }
}
