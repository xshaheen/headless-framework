// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

/// <summary>
/// The replay and refusal policy of <see cref="UnitOfWorkRunner.RunAsync{TSource, TBlock, TResult}" /> over fake resources and a
/// fake replay loop, so the rules every provider shares are pinned without a database: the Docker suites prove
/// the same outcomes per provider.
/// </summary>
public sealed class UnitOfWorkRunnerTests : TestBase
{
    private sealed class TransientFaultException() : Exception("Simulated transient failure.");

    /// <summary>The shape Npgsql gives a timed-out command: a driver exception around a <see cref="TimeoutException" />.</summary>
    private sealed class DriverTimeoutException()
        : DbException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))
    {
        public override bool IsTransient => true;
    }

    [Fact]
    public async Task should_refuse_to_join_a_finished_observed_ado_transaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var driver = new DbConnectionUnitOfWorkDriver<SqliteConnection>();
        var factory = new UnitOfWorkFactory();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = driver.Enlist(factory, connection, transaction);
        var blockRuns = 0;

        await transaction.CommitAsync(AbortToken);

        var act = async () =>
            await driver.RunAsync<ResultBlock<int>, int>(
                factory,
                connection,
                new ResultBlock<int>((_, _) => Task.FromResult(++blockRuns)),
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.Unspecified,
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction already completed*");
        blockRuns.Should().Be(0);
        await unit.CompleteAsync(AbortToken);
        unit.State.Should().Be(UnitOfWorkState.Completed);
    }

    [Theory]
    [InlineData(ConnectionState.Closed)]
    [InlineData(ConnectionState.Open)]
    public async Task should_roll_back_and_leave_the_connection_as_it_was_when_the_factory_cannot_enlist(
        ConnectionState state
    )
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");

        if (state is ConnectionState.Open)
        {
            await connection.OpenAsync(AbortToken);
        }

        var driver = new DbConnectionUnitOfWorkDriver<SqliteConnection>();
        var refused = new InvalidOperationException("refused");
        DbTransaction? begun = null;
        var factory = Substitute.For<IUnitOfWorkFactory>();
        factory
            .Enlist(Arg.Any<IUnitOfWorkResource>())
            .Returns(call =>
            {
                begun = call.Arg<IUnitOfWorkResource>()
                    .Should()
                    .BeAssignableTo<IRelationalUnitOfWorkResource>()
                    .Which.Transaction;

                throw refused;
            });

        var act = async () =>
            await driver.RunAsync<ResultBlock<bool>, bool>(
                factory,
                connection,
                new ResultBlock<bool>((_, _) => Task.FromResult(true)),
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.Unspecified,
                AbortToken
            );

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Should().BeSameAs(refused);
        begun!.Connection.Should().BeNull("the rollback ends the transaction");
        connection.State.Should().Be(state);
    }

    [Fact]
    public async Task should_roll_back_a_faulted_attempt_before_replaying_it_on_a_fresh_unit()
    {
        var run = new Run();
        var attempts = new List<IUnitOfWork>();
        UnitOfWorkFailure? firstFailure = null;
        var firstResourceRolledBackWhenSecondBegan = false;

        var result = await run.ExecuteAsync(
            (unit, _) =>
            {
                attempts.Add(unit);

                if (attempts.Count == 1)
                {
                    unit.OnFailed(failure =>
                    {
                        firstFailure = failure;

                        return ValueTask.CompletedTask;
                    });

                    return Task.FromException<int>(new TransientFaultException());
                }

                firstResourceRolledBackWhenSecondBegan = run.Resources[0].RollbackCalls == 1;

                return Task.FromResult(attempts.Count);
            },
            new ReplayOnceStrategy(),
            AbortToken
        );

        result.Should().Be(2);
        attempts[1].Should().NotBeSameAs(attempts[0], "a replay runs on a fresh unit");
        firstFailure!
            .Reason.Should()
            .Be(UnitOfWorkFailureReason.RolledBack, "the runner rolls a faulted attempt back explicitly");
        firstResourceRolledBackWhenSecondBegan.Should().BeTrue("the rollback finishes before the replay begins");
        run.Resources[1].CommitCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_replay_when_the_begin_itself_faults()
    {
        var run = new Run { BeginFaults = 1 };
        var attempts = 0;

        var result = await run.ExecuteAsync(
            (_, _) => Task.FromResult(++attempts),
            new ReplayOnceStrategy(),
            AbortToken
        );

        result.Should().Be(1, "the block ran once: the first attempt never reached it");
        run.Resources.Should().ContainSingle().Which.CommitCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_replay_when_the_block_completed_its_own_unit_and_then_threw()
    {
        var run = new Run();
        var attempts = 0;

        var act = () =>
            run.ExecuteAsync<int>(
                async (unit, ct) =>
                {
                    attempts++;
                    await unit.CompleteAsync(ct);

                    throw new TransientFaultException();
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        await act.Should().ThrowAsync<TransientFaultException>();
        attempts.Should().Be(1, "the block's own commit is durable, so a replay would apply it twice");
        run.Resources.Should().ContainSingle().Which.CommitCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_return_the_result_and_warn_when_the_block_completed_its_own_unit()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger);

        var result = await run.ExecuteAsync(
            async (unit, ct) =>
            {
                await unit.CompleteAsync(ct);

                return 7;
            },
            new ReplayOnceStrategy(),
            AbortToken
        );

        result.Should().Be(7);
        run.Resources.Should().ContainSingle().Which.CommitCalls.Should().Be(1, "the runner does not commit twice");
        logger.Entries.Should().ContainSingle(entry => entry.EventId.Id == 12 && entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_return_the_result_after_rollback_without_committing_or_replaying()
    {
        var run = new Run();

        var result = await run.ExecuteAsync(
            async (unit, _) =>
            {
                await unit.RollbackAsync();
                await unit.RollbackAsync();

                return 7;
            },
            new ReplayOnceStrategy(),
            AbortToken
        );

        result.Should().Be(7);
        var resource = run.Resources.Should().ContainSingle().Which;
        resource.RollbackCalls.Should().Be(1);
        resource.CommitCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_propagate_a_rollback_fault_without_replaying()
    {
        var run = new Run { RollbackFault = new TransientFaultException() };

        var act = () =>
            run.ExecuteAsync(
                async (unit, _) =>
                {
                    await unit.RollbackAsync();

                    return 1;
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        (await act.Should().ThrowAsync<TransientFaultException>()).Which.Should().BeSameAs(run.RollbackFault);
        run.Resources.Should().ContainSingle().Which.CommitCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_a_result_after_a_caught_rollback_fault_even_if_rollback_is_called_again()
    {
        var run = new Run { RollbackFault = new TransientFaultException() };

        var act = () =>
            run.ExecuteAsync(
                async (unit, _) =>
                {
                    var rollback = () => unit.RollbackAsync().AsTask();
                    await rollback.Should().ThrowAsync<TransientFaultException>();
                    await unit.RollbackAsync();

                    return 1;
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(UnitOfWorkRunner.OwnedBlockEndedUnitMessage);
        run.Resources.Should().ContainSingle().Which.RollbackCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_a_block_that_disposed_its_own_unit_and_returned()
    {
        var run = new Run();
        var attempts = 0;

        var act = () =>
            run.ExecuteAsync(
                async (unit, _) =>
                {
                    attempts++;
                    await unit.DisposeAsync();

                    return 1;
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Be(UnitOfWorkRunner.OwnedBlockEndedUnitMessage);
        attempts.Should().Be(1, "the block's own verb decided the outcome, so it is never replayed");
    }

    [Fact]
    public async Task should_log_a_rollback_fault_and_surface_the_operations_own_exception()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger) { RollbackFault = new InvalidOperationException("rollback down") };

        var act = () =>
            run.ExecuteAsync(
                (_, _) => Task.FromException<int>(new TransientFaultException()),
                NoReplayUnitOfWorkExecutionStrategy.Instance,
                AbortToken
            );

        await act.Should().ThrowAsync<TransientFaultException>();
        logger.Entries.Should().ContainSingle(entry => entry.EventId.Id == 10 && entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_log_a_rollback_fault_and_return_the_failed_result()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger) { RollbackFault = new InvalidOperationException("rollback down") };
        var refused = new ConflictError("test:refused", "The block refused.");

        var result = await run.ExecuteAsync(
            (_, _) => Task.FromResult(Result.Failure(refused)),
            new ReplayOnceStrategy(),
            AbortToken
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(refused);
        run.Resources.Should().ContainSingle().Which.CommitCalls.Should().Be(0);
        logger.Entries.Should().ContainSingle(entry => entry.EventId.Id == 10 && entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_warn_with_the_reason_when_a_prevented_unit_faults_under_a_strategy_that_would_replay_it()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger);
        var attempts = 0;

        var act = () =>
            run.ExecuteAsync(
                (unit, _) =>
                {
                    attempts++;
                    unit.PreventRetry("the block wrote outside the tracker");

                    return Task.FromException<int>(new TransientFaultException());
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        await act.Should().ThrowAsync<TransientFaultException>();
        attempts.Should().Be(1, "a prevented unit is never replayed");
        logger
            .Entries.Should()
            .ContainSingle(entry => entry.EventId.Id == 14)
            .Which.Should()
            .Match<LogEntry>(entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("the block wrote outside the tracker", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_not_replay_a_block_whose_command_ran_past_its_timeout()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger);
        var fault = new DriverTimeoutException();
        var attempts = 0;

        var act = () =>
            run.ExecuteAsync(
                (_, _) =>
                {
                    attempts++;

                    // Wrapped, as EF reports a save whose command timed out.
                    return Task.FromException<int>(new InvalidOperationException("The save failed.", fault));
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.InnerException.Should().BeSameAs(fault);
        attempts.Should().Be(1, "a replay would only repeat the slow command");
        run.Resources.Should().ContainSingle().Which.RollbackCalls.Should().Be(1);
        logger
            .Entries.Should()
            .ContainSingle(entry => entry.EventId.Id == 14)
            .Which.Message.Should()
            .Contain("ran past its timeout");
    }

    [Fact]
    public async Task should_replay_when_a_timeout_kept_the_unit_from_beginning()
    {
        var run = new Run { BeginFaults = 1, BeginFault = new DriverTimeoutException() };

        var result = await run.ExecuteAsync(static (_, _) => Task.FromResult(42), new ReplayOnceStrategy(), AbortToken);

        result.Should().Be(42, "no command of the block ran, so the replay repeats nothing");
    }

    [Fact]
    public async Task should_name_a_missing_reason_when_the_block_prevented_replay_without_one()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger);

        var act = () =>
            run.ExecuteAsync(
                (unit, _) =>
                {
                    unit.PreventRetry();

                    return Task.FromException<int>(new TransientFaultException());
                },
                new ReplayOnceStrategy(),
                AbortToken
            );

        await act.Should().ThrowAsync<TransientFaultException>();
        logger
            .Entries.Should()
            .ContainSingle(entry => entry.EventId.Id == 14)
            .Which.Message.Should()
            .Contain("without a reason");
    }

    [Fact]
    public async Task should_not_warn_when_the_strategy_would_not_have_replayed_the_fault()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger);

        var act = () =>
            run.ExecuteAsync(
                (unit, _) =>
                {
                    unit.PreventRetry("the block wrote outside the tracker");

                    return Task.FromException<int>(new TransientFaultException());
                },
                NoReplayUnitOfWorkExecutionStrategy.Instance,
                AbortToken
            );

        await act.Should().ThrowAsync<TransientFaultException>();
        logger.Entries.Should().NotContain(entry => entry.EventId.Id == 14);
    }

    [Fact]
    public async Task should_preserve_attempt_fault_and_not_replay_when_would_replay_probe_throws()
    {
        var logger = new CapturingLogger<UnitOfWorkFactory>();
        var run = new Run(logger);
        var attempts = 0;

        var act = () =>
            run.ExecuteAsync(
                (unit, _) =>
                {
                    attempts++;
                    unit.PreventRetry("non-replayable work ran");

                    return Task.FromException<int>(new TransientFaultException());
                },
                new ThrowingProbeStrategy(),
                AbortToken
            );

        await act.Should().ThrowAsync<TransientFaultException>();
        attempts.Should().Be(1);
        logger.Entries.Should().ContainSingle(entry => entry.EventId.Id == 17);
    }

    [Fact]
    public async Task should_keep_the_first_reason_when_replay_is_prevented_twice()
    {
        var factory = new UnitOfWorkFactory();
        await using var unit = factory.Enlist(new FakeUnitOfWorkResource());

        unit.PreventRetry("first");
        unit.PreventRetry("second");
        unit.PreventRetry();

        unit.IsRetryPrevented.Should().BeTrue();
        unit.RetryPreventedReason.Should().Be("first");
    }

    [Fact]
    public async Task should_refuse_a_joined_call_that_passed_a_replay_policy_before_the_block_runs()
    {
        var factory = new UnitOfWorkFactory();
        await using var owner = factory.Enlist(new FakeUnitOfWorkResource());
        var blockRuns = 0;

        var act = () =>
            DelegateRunner.RunAsync(
                _ => ValueTask.FromResult<IUnitOfWork?>(owner),
                _ => throw new InvalidOperationException("A joined call must not begin a unit."),
                (_, _) => Task.FromResult(++blockRuns),
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.ReadCommitted,
                hasReplayPolicy: true,
                new ReplayOnceStrategy(),
                rehearse: false,
                NullLogger.Instance,
                AbortToken
            );

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*passed a retry policy*joins a live unit*");
        blockRuns.Should().Be(0);
        owner.State.Should().Be(UnitOfWorkState.Active, "the refusal leaves the owner's outcome to the owner");
        owner.IsRetryPrevented.Should().BeTrue("a replay of the owner's block would reach the same refusal");
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted, IsolationLevel.ReadUncommitted, true)]
    [InlineData(IsolationLevel.Unspecified, IsolationLevel.ReadUncommitted, true)]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.RepeatableRead, true)]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.Serializable, true)]
    [InlineData(IsolationLevel.RepeatableRead, IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.Snapshot, IsolationLevel.RepeatableRead, false)]
    [InlineData(IsolationLevel.Snapshot, IsolationLevel.Serializable, true)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.Serializable, IsolationLevel.Unspecified, true)]
    public void should_judge_whether_the_owners_isolation_meets_the_joined_request(
        IsolationLevel requested,
        IsolationLevel owner,
        bool satisfied
    )
    {
        UnitOfWorkRunner.IsolationSatisfies(requested, owner).Should().Be(satisfied);
    }

    /// <summary>Replays the attempt once, on any fault: the runner's refusal rules must hold against it.</summary>
    private sealed class ReplayOnceStrategy : IUnitOfWorkExecutionStrategy
    {
        public async Task<TResult> ExecuteAsync<TState, TResult>(
            TState state,
            Func<TState, CancellationToken, Task<TResult>> attempt,
            CancellationToken cancellationToken
        )
        {
#pragma warning disable ERP022 // Observing the first fault would make the double worse: an execution strategy discards it and replays.
            try
            {
                return await attempt(state, cancellationToken);
            }
            catch (Exception)
            {
#pragma warning disable ERP022 // The fake retry strategy discards the first failure on purpose: replaying after it is what the test observes.
                return await attempt(state, cancellationToken);
#pragma warning restore ERP022
            }
#pragma warning restore ERP022
        }

        public ValueTask<bool> WouldReplayAsync(Exception exception, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(true);
        }
    }

    private sealed class ThrowingProbeStrategy : IUnitOfWorkExecutionStrategy
    {
        public async Task<TResult> ExecuteAsync<TState, TResult>(
            TState state,
            Func<TState, CancellationToken, Task<TResult>> attempt,
            CancellationToken cancellationToken
        )
        {
#pragma warning disable ERP022 // Simulates a strategy that retries any exception escaping the attempt.
            try
            {
                return await attempt(state, cancellationToken);
            }
            catch (Exception)
            {
                return await attempt(state, cancellationToken);
            }
#pragma warning restore ERP022
        }

        public ValueTask<bool> WouldReplayAsync(Exception exception, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("ShouldHandle predicate faulted");
        }
    }

    /// <summary>One owned RunAsync over fake resources, one per attempt.</summary>
    private sealed class Run(ILogger<UnitOfWorkFactory>? logger = null)
    {
        private readonly UnitOfWorkFactory _factory = new(logger);

        public List<FakeUnitOfWorkResource> Resources { get; } = [];

        public int BeginFaults { get; init; }

        public Exception BeginFault { get; init; } = new TransientFaultException();

        public Exception? RollbackFault { get; init; }

        public Task<TResult> ExecuteAsync<TResult>(
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            IUnitOfWorkExecutionStrategy strategy,
            CancellationToken cancellationToken
        )
        {
            var beginFaults = BeginFaults;

            return DelegateRunner.RunAsync(
                static _ => ValueTask.FromResult<IUnitOfWork?>(null),
                ct =>
                {
                    if (beginFaults-- > 0)
                    {
                        return ValueTask.FromException<IUnitOfWork>(BeginFault);
                    }

                    var resource = new FakeUnitOfWorkResource { RollbackFault = RollbackFault };
                    Resources.Add(resource);

                    return ValueTask.FromResult(_factory.Enlist(resource));
                },
                operation,
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.ReadCommitted,
                hasReplayPolicy: false,
                strategy,
                rehearse: false,
                (ILogger?)logger ?? NullLogger.Instance,
                cancellationToken
            );
        }
    }
}
