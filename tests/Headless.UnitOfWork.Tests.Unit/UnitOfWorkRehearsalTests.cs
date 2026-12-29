// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// When a host rehearses a block and what the rehearsal does to the runner's replay rules, over fake resources. The
/// database suites prove what the rolled-back pass leaves behind.
/// </summary>
public sealed class UnitOfWorkRehearsalTests : TestBase
{
    private sealed class TransientFaultException() : DbException("Simulated transient failure.")
    {
        public override bool IsTransient => true;
    }

    private sealed class BlockFaultException() : Exception("The block cannot run a second time.");

    [Theory]
    [InlineData(EnvironmentNames.Development, true, true)]
    [InlineData(EnvironmentNames.Test, true, true)]
    [InlineData(EnvironmentNames.Development, false, false)]
    [InlineData(EnvironmentNames.Test, false, false)]
    [InlineData(EnvironmentNames.Staging, true, false)]
    [InlineData(EnvironmentNames.Production, true, false)]
    [InlineData("Sandbox", true, false)]
    [InlineData(null, true, false)]
    public void should_rehearse_only_when_the_environment_and_the_option_both_allow_it(
        string? environment,
        bool enabled,
        bool expected
    )
    {
        using var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));
        if (environment is not null)
        {
            services.AddRehearsal(environment);
        }

        services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = enabled);
        services.AddUnitOfWork();
        using var provider = services.BuildServiceProvider();

        UnitOfWorkRunner.Rehearses(provider.GetRequiredService<IUnitOfWorkFactory>()).Should().Be(expected);
        logs.Entries.Count(entry => entry.Message.Contains("UnitOfWorkRehearsalOptions", StringComparison.Ordinal))
            .Should()
            .Be(expected ? 1 : 0, "a host that rehearses says so once, and names the option");
    }

    [Fact]
    public void should_take_the_options_default_from_the_runtime_switch_the_test_projects_set()
    {
        AppContext.TryGetSwitch(UnitOfWorkRehearsalOptions.SwitchName, out var enabled).Should().BeTrue();
        enabled.Should().BeFalse();
        new UnitOfWorkRehearsalOptions().Enabled.Should().BeFalse();
    }

    [Fact]
    public void should_not_rehearse_through_a_foreign_factory()
    {
        UnitOfWorkRunner.Rehearses(Substitute.For<IUnitOfWorkFactory>()).Should().BeFalse();
    }

    [Fact]
    public async Task should_run_a_resource_less_block_once()
    {
        await using var host = RehearsalHost.Create();
        var passes = 0;

        await host.Factory.RunAsync((_, _) => Task.FromResult(++passes), AbortToken);

        passes.Should().Be(1, "there is no transaction to roll a first pass back");
    }

    [Fact]
    public async Task should_run_a_block_on_the_callers_connection_once()
    {
        await using var host = RehearsalHost.Create();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var driver = new DbConnectionUnitOfWorkDriver<SqliteConnection>();
        var passes = 0;

        await driver.RunAsync<ResultBlock<int>, int>(
            host.Factory,
            connection,
            new ResultBlock<int>((_, _) => Task.FromResult(++passes)),
            UnitOfWorkScopeOption.JoinIfActive,
            IsolationLevel.Unspecified,
            AbortToken
        );

        passes.Should().Be(1);
    }

    [Fact]
    public async Task should_replay_the_repeat_without_a_second_rehearsal_when_it_meets_a_transient_fault()
    {
        var run = new Run();
        var reasons = new List<UnitOfWorkFailureReason>();
        var passes = 0;

        var result = await run.ExecuteAsync(
            (unit, _) =>
            {
                unit.OnFailed(failure =>
                {
                    reasons.Add(failure.Reason);

                    return ValueTask.CompletedTask;
                });

                return ++passes == 2 ? throw new TransientFaultException() : Task.FromResult(passes);
            },
            AbortToken
        );

        result.Should().Be(3);
        reasons.Should().Equal(UnitOfWorkFailureReason.Rehearsed, UnitOfWorkFailureReason.RolledBack);
        run.Resources.Select(resource => resource.CommitCalls).Should().Equal(0, 0, 1);
        run.Resources.Select(resource => resource.RollbackCalls).Should().Equal(1, 1, 0);
        run.RepeatFailures.Should().BeEmpty("a transient fault says nothing about the block");
    }

    [Fact]
    public async Task should_rehearse_the_replay_of_a_first_pass_that_met_a_transient_fault()
    {
        var run = new Run();
        var passes = 0;

        var result = await run.ExecuteAsync(
            (_, _) => ++passes == 1 ? throw new TransientFaultException() : Task.FromResult(passes),
            AbortToken
        );

        result.Should().Be(3, "the first pass faulted, the second was rehearsed, and the third committed");
        run.Resources.Select(resource => resource.CommitCalls).Should().Equal(0, 0, 1);
    }

    [Fact]
    public async Task should_name_the_rehearsal_when_the_repeat_throws()
    {
        var run = new Run();
        var passes = 0;

        var act = () =>
            run.ExecuteAsync(
                (_, _) => ++passes == 1 ? Task.FromResult(passes) : throw new BlockFaultException(),
                AbortToken
            );

        await act.Should().ThrowAsync<BlockFaultException>();
        passes.Should().Be(2);
        run.RepeatFailures.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Contain("UnitOfWorkRehearsalOptions.Enabled")
            .And.Contain("it threw");
    }

    [Theory]
    [InlineData(int.MaxValue, 1)]
    [InlineData(2, 0)]
    public async Task should_name_the_rehearsal_once_only_when_a_policy_that_replays_every_fault_gives_up(
        int lastFailingPass,
        int expected
    )
    {
        var run = new Run { ReplaysEveryFault = true };
        var passes = 0;

        var act = () =>
            run.ExecuteAsync(
                (_, _) =>
                    ++passes > 1 && passes <= lastFailingPass
                        ? throw new BlockFaultException()
                        : Task.FromResult(passes),
                AbortToken
            );

        if (expected == 0)
        {
            await act.Should().NotThrowAsync("the replay after the failed repeat committed");
        }
        else
        {
            await act.Should().ThrowAsync<BlockFaultException>();
        }

        passes.Should().Be(3);
        run.RepeatFailures.Should().HaveCount(expected);
    }

    public static TheoryData<string> FaultsOfAnyPass =>
        ["SQL Server command timeout", "HTTP timeout", "lock timeout", "cancellation of the block's own"];

    [Theory]
    [MemberData(nameof(FaultsOfAnyPass))]
    public async Task should_not_blame_the_block_when_the_repeat_times_out_or_is_cancelled(string fault)
    {
        Exception exception = fault switch
        {
            "SQL Server command timeout" => new Microsoft.Data.SqlClient.SqlException(-2, severity: 11),
            "HTTP timeout" => new TaskCanceledException("The request timed out.", new TimeoutException()),
            "lock timeout" => new InvalidOperationException("The lock was not acquired.", new TimeoutException()),
            _ => new OperationCanceledException(),
        };
        var run = new Run();
        var passes = 0;

        var act = () =>
            run.ExecuteAsync((_, _) => ++passes == 1 ? Task.FromResult(passes) : throw exception, AbortToken);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(exception);
        passes.Should().Be(2);
        run.RepeatFailures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_blame_the_block_when_the_commit_faults()
    {
        var run = new Run { CommitFault = new BlockFaultException() };
        var passes = 0;

        var act = () => run.ExecuteAsync((_, _) => Task.FromResult(++passes), AbortToken);

        await act.Should().ThrowAsync<BlockFaultException>();
        passes.Should().Be(2, "a rehearsal commits nothing, so the first commit is the repeat's");
        run.RepeatFailures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_blame_the_block_when_the_caller_cancels_the_repeat()
    {
        var run = new Run();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var passes = 0;

        var act = () =>
            run.ExecuteAsync(
                async (_, ct) =>
                {
                    if (++passes == 2)
                    {
                        await cancellation.CancelAsync();
                        ct.ThrowIfCancellationRequested();
                    }

                    return passes;
                },
                cancellation.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        run.RepeatFailures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_surface_the_fault_when_the_rehearsal_cannot_roll_back()
    {
        var run = new Run { RollbackFault = new BlockFaultException() };
        var passes = 0;

        var act = () => run.ExecuteAsync((_, _) => Task.FromResult(++passes), AbortToken);

        // The first pass's rows may still be there, so nothing may run on top of them.
        await act.Should().ThrowAsync<BlockFaultException>();
        passes.Should().Be(1);
    }

    [Fact]
    public async Task should_commit_the_repeat_when_disposing_the_rehearsals_unit_state_throws()
    {
        var run = new Run();
        var passes = 0;

        var result = await run.ExecuteAsync(
            (unit, _) =>
            {
                unit.GetOrAdd(static _ => new ThrowingState());

                return Task.FromResult(++passes);
            },
            AbortToken
        );

        // Production logs the same fault after its commit and returns the result.
        result.Should().Be(2);
        run.Resources.Select(resource => resource.CommitCalls).Should().Equal(0, 1);
        run.Resources.Select(resource => resource.RollbackCalls).Should().Equal(1, 0);
        run.RepeatFailures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_replay_when_the_rehearsal_rollback_meets_a_transient_fault()
    {
        var rollbackAttempts = 0;
        var run = new Run
        {
            RollbackFaultFactory = () => ++rollbackAttempts == 1 ? new TransientFaultException() : null,
        };
        var passes = 0;

        var result = await run.ExecuteAsync((_, _) => Task.FromResult(++passes), AbortToken);

        result.Should().Be(3, "pass 1 faulted on rollback, pass 2 rehearsed cleanly, and pass 3 committed");
        passes.Should().Be(3);
        run.Resources.Select(resource => resource.CommitCalls).Should().Equal(0, 0, 1);
        run.Resources.Select(resource => resource.RollbackCalls).Should().Equal(1, 1, 0);
        run.RepeatFailures.Should().BeEmpty();
    }

    private sealed class ThrowingState : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new BlockFaultException();
    }

    /// <summary>One rehearsed RunAsync over fake resources, one per attempt, under a loop that replays a fault once.</summary>
    private sealed class Run
    {
        private readonly UnitOfWorkFactory _factory = new();
        private readonly CapturingLogger<UnitOfWorkFactory> _logger = new();

        public List<FakeUnitOfWorkResource> Resources { get; } = [];

        public Exception? CommitFault { get; init; }

        public Exception? RollbackFault { get; init; }

        public Func<Exception?>? RollbackFaultFactory { get; init; }

        public bool ReplaysEveryFault { get; init; }

        public IEnumerable<LogEntry> RepeatFailures =>
            _logger.Entries.Where(entry => entry.EventId.Id == RehearsalHost.RepeatFailedEventId);

        public Task<int> ExecuteAsync(
            Func<IUnitOfWork, CancellationToken, Task<int>> operation,
            CancellationToken cancellationToken
        )
        {
            return DelegateRunner.RunAsync(
                static _ => ValueTask.FromResult<IUnitOfWork?>(null),
                _ =>
                {
                    var resource = new FakeUnitOfWorkResource
                    {
                        CommitFault = CommitFault,
                        RollbackFault = RollbackFaultFactory is not null ? RollbackFaultFactory() : RollbackFault,
                    };
                    Resources.Add(resource);

                    return ValueTask.FromResult(_factory.Enlist(resource));
                },
                operation,
                UnitOfWorkScopeOption.JoinIfActive,
                IsolationLevel.ReadCommitted,
                hasReplayPolicy: false,
                new ReplayOnceStrategy(ReplaysEveryFault),
                rehearse: true,
                _logger,
                cancellationToken
            );
        }
    }

    private sealed class ReplayOnceStrategy(bool everyFault) : IUnitOfWorkExecutionStrategy
    {
        public async Task<TResult> ExecuteAsync<TState, TResult>(
            TState state,
            Func<TState, CancellationToken, Task<TResult>> attempt,
            CancellationToken cancellationToken
        )
        {
            try
            {
                return await attempt(state, cancellationToken);
            }
            catch (Exception exception) when (everyFault || exception is TransientFaultException)
            {
                return await attempt(state, cancellationToken);
            }
        }

        public ValueTask<bool> WouldReplayAsync(Exception exception, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(everyFault || exception is TransientFaultException);
        }
    }
}
