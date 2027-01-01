// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// A fan-out node's branches run in parallel, and its join runs once, after the last branch ends. Every store must gate
/// the join on its whole group and release it when the group completes, so these scenarios run a real host against
/// memory, PostgreSQL, and SQL Server. The caller registers <see cref="JoinJobsModule"/> on a host that runs its
/// background services.
/// </summary>
public static class JobsJoinScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The join waits while one branch still runs, then runs once after that branch succeeds and reads both outcomes.
    /// </summary>
    public static async Task JoinRunsOnceAfterItsLastBranchAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var store = _Store(services);
        var manager = services.GetRequiredService<ITimeJobManager>();

        // given: start fans out to a fast branch and a held branch, joined under AllSucceeded
        var correlation = Guid.NewGuid().ToString("N");
        var fast = _Node(JoinJobsModule.SucceedingBranch, RunCondition.OnSuccess);
        var held = _Node(JoinJobsModule.HeldBranch, RunCondition.OnSuccess);
        var join = _Node(JoinJobsModule.Join, RunCondition.OnSuccess);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        var start = _Node(JoinJobsModule.Start, runCondition: null, fast, held, join);
        start.CorrelationId = correlation;
        var run = JoinJobsModule.Track(correlation);

        try
        {
            await manager.AddAsync(start, cancellationToken);

            // when: the fast branch succeeded and the held branch is still running
            await _WaitAsync(run.HeldStarted.Task, "the held branch did not start", store, start.Id, cancellationToken);
            (await JobsScenarioReads.WaitForTerminalAsync(store, fast.Id, _WaitBudget, cancellationToken))
                .Status.Should()
                .BeOneOf(JobsScenarioReads.Success);

            // then: the join is still waiting, because its group is not complete
            (await JobsScenarioReads.ReadAsync(store, join.Id, cancellationToken))!
                .Status.Should()
                .Be(JobStatus.Idle, "a join never runs while one of its branches runs");
            run.JoinInvocations.Should().Be(0);

            // and once the held branch succeeds, the join runs once and reads both branch outcomes
            run.ReleaseHeld.TrySetResult();
            (await JobsScenarioReads.WaitForTerminalAsync(store, join.Id, _WaitBudget, cancellationToken))
                .Status.Should()
                .BeOneOf(JobsScenarioReads.Success);
            run.JoinInvocations.Should().Be(1);
            JobsScenarioReads
                .ByOutcome(run.Branches)
                .Should()
                .BeEquivalentTo([
                    new JobJoinBranch(fast.Id, JoinJobsModule.SucceedingBranch, JobStatus.Succeeded),
                    new JobJoinBranch(held.Id, JoinJobsModule.HeldBranch, JobStatus.Succeeded),
                ]);
        }
        finally
        {
            run.ReleaseHeld.TrySetResult();
            JoinJobsModule.Forget(correlation);
        }
    }

    /// <summary>
    /// A branch fails under <see cref="JoinPolicy.AllSucceeded"/>: the join ends Failed without running its handler, and
    /// the join's on-failure child runs.
    /// </summary>
    public static async Task UnmetAllSucceededFailsTheJoinAndRunsItsCatchAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var store = _Store(services);
        var manager = services.GetRequiredService<ITimeJobManager>();

        // given: one failing and one succeeding branch, joined under AllSucceeded with an on-failure child
        var correlation = Guid.NewGuid().ToString("N");
        var failing = _Node(JoinJobsModule.FailingBranch, RunCondition.OnSuccess);
        var succeeding = _Node(JoinJobsModule.SucceedingBranch, RunCondition.OnSuccess);
        var compensate = _Node(JoinJobsModule.Compensate, RunCondition.OnFailure);
        var join = _Node(JoinJobsModule.Join, RunCondition.OnSuccess, compensate);
        join.JoinPolicy = JoinPolicy.AllSucceeded;
        var start = _Node(JoinJobsModule.Start, runCondition: null, failing, succeeding, join);
        start.CorrelationId = correlation;
        var run = JoinJobsModule.Track(correlation);

        try
        {
            // when: both branches end
            await manager.AddAsync(start, cancellationToken);
            var compensated = await JobsScenarioReads.WaitForTerminalAsync(
                store,
                compensate.Id,
                _WaitBudget,
                cancellationToken
            );

            // then: the join failed without running its handler, and its on-failure child ran
            (await JobsScenarioReads.ReadAsync(store, join.Id, cancellationToken))!
                .Status.Should()
                .Be(JobStatus.Failed);
            run.JoinInvocations.Should().Be(0, "an unmet AllSucceeded join never runs its handler");
            compensated.Status.Should().BeOneOf(JobsScenarioReads.Success);
            run.CompensateInvocations.Should().Be(1);
        }
        finally
        {
            JoinJobsModule.Forget(correlation);
        }
    }

    /// <summary>
    /// Under <see cref="JoinPolicy.AllCompleted"/> the join runs whatever its branches' outcomes, and reads each one.
    /// </summary>
    public static async Task AllCompletedJoinReadsMixedOutcomesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var store = _Store(services);
        var manager = services.GetRequiredService<ITimeJobManager>();

        // given: one failing and one succeeding branch, joined under AllCompleted
        var correlation = Guid.NewGuid().ToString("N");
        var failing = _Node(JoinJobsModule.FailingBranch, RunCondition.OnSuccess);
        var succeeding = _Node(JoinJobsModule.SucceedingBranch, RunCondition.OnSuccess);
        var join = _Node(JoinJobsModule.Join, RunCondition.OnSuccess);
        join.JoinPolicy = JoinPolicy.AllCompleted;
        var start = _Node(JoinJobsModule.Start, runCondition: null, failing, succeeding, join);
        start.CorrelationId = correlation;
        var run = JoinJobsModule.Track(correlation);

        try
        {
            // when: both branches end
            await manager.AddAsync(start, cancellationToken);

            // then: the join runs once and reads the failed branch beside the succeeded one
            (await JobsScenarioReads.WaitForTerminalAsync(store, join.Id, _WaitBudget, cancellationToken))
                .Status.Should()
                .BeOneOf(JobsScenarioReads.Success);
            run.JoinInvocations.Should().Be(1);
            JobsScenarioReads
                .ByOutcome(run.Branches)
                .Should()
                .BeEquivalentTo([
                    new JobJoinBranch(failing.Id, JoinJobsModule.FailingBranch, JobStatus.Failed),
                    new JobJoinBranch(succeeding.Id, JoinJobsModule.SucceedingBranch, JobStatus.Succeeded),
                ]);
        }
        finally
        {
            JoinJobsModule.Forget(correlation);
        }
    }

    /// <summary>
    /// A stored group keeps its shape: an edit that would move a branch or the join out of the group is refused, and so
    /// is a delete that would leave part of the group behind. Deleting the fan-out node removes the whole group.
    /// </summary>
    public static async Task StoredGroupRefusesShapeChangesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var store = _Store(services);
        var manager = services.GetRequiredService<ITimeJobManager>();

        // given: a fan-out group due in an hour, so nothing runs while the edits are tried
        var branch = _Node(JoinJobsModule.SucceedingBranch, RunCondition.OnSuccess);
        var other = _Node(JoinJobsModule.SucceedingBranch, RunCondition.OnSuccess);
        var join = _Node(JoinJobsModule.Join, RunCondition.OnSuccess);
        join.JoinPolicy = JoinPolicy.AllCompleted;
        var start = _Node(JoinJobsModule.Start, runCondition: null, branch, other, join);
        await manager.AddAsync(start, TimeSpan.FromHours(1), cancellationToken);

        // when: an edit changes a branch's run condition
        var storedBranch = (await JobsScenarioReads.ReadAsync(store, branch.Id, cancellationToken))!;
        storedBranch.JoinId.Should().Be(join.Id, "the manager links each branch to its join");
        storedBranch.RunCondition = RunCondition.OnFailure;
        var edit = await manager.UpdateAsync(storedBranch, cancellationToken);

        // then: it is refused and the stored branch keeps its run condition
        edit.IsSucceeded.Should().BeFalse();
        edit.Exception.Should().BeOfType<InvalidOperationException>();
        (await JobsScenarioReads.ReadAsync(store, branch.Id, cancellationToken))!
            .RunCondition.Should()
            .Be(RunCondition.OnSuccess);

        // and an edit to the join keeps the policy it was enqueued with
        var storedJoin = (await JobsScenarioReads.ReadAsync(store, join.Id, cancellationToken))!;
        storedJoin.JoinPolicy = JoinPolicy.AllSucceeded;
        await manager.UpdateAsync(storedJoin, cancellationToken);
        (await JobsScenarioReads.ReadAsync(store, join.Id, cancellationToken))!
            .JoinPolicy.Should()
            .Be(JoinPolicy.AllCompleted, "the policy is fixed at enqueue");

        // and deleting one branch alone is refused, leaving the group whole
        var partialDelete = await manager.DeleteAsync(branch.Id, cancellationToken);
        partialDelete.IsSucceeded.Should().BeFalse();
        partialDelete.Exception.Should().BeOfType<InvalidOperationException>();
        (await JobsScenarioReads.ReadAsync(store, branch.Id, cancellationToken)).Should().NotBeNull();

        // and deleting the fan-out node removes the whole group
        (await manager.DeleteAsync(start.Id, cancellationToken)).IsSucceeded.Should().BeTrue();

        foreach (var id in new[] { start.Id, branch.Id, other.Id, join.Id })
        {
            (await JobsScenarioReads.ReadAsync(store, id, cancellationToken)).Should().BeNull();
        }
    }

    /// <summary>
    /// Cancelling the fan-out node after it succeeded cancels its group: the running branch stops, the join ends
    /// Cancelled without running, and the join's on-success continuation is skipped. The host must observe durable
    /// cancellation within the wait budget, so the caller sets a short
    /// <see cref="SchedulerOptionsBuilder.CancellationObservationInterval"/>.
    /// </summary>
    public static async Task CancellingASucceededFanOutCancelsItsGroupAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var store = _Store(services);
        var manager = services.GetRequiredService<ITimeJobManager>();
        var scheduler = services.GetRequiredService<IJobScheduler>();

        // given: start fans out to a fast branch and a held branch; the join has an on-success continuation
        var correlation = Guid.NewGuid().ToString("N");
        var fast = _Node(JoinJobsModule.SucceedingBranch, RunCondition.OnSuccess);
        var held = _Node(JoinJobsModule.HeldBranch, RunCondition.OnSuccess);
        var afterJoin = _Node(JoinJobsModule.Compensate, RunCondition.OnSuccess);
        var join = _Node(JoinJobsModule.Join, RunCondition.OnSuccess, afterJoin);
        join.JoinPolicy = JoinPolicy.AllCompleted;
        var start = _Node(JoinJobsModule.Start, runCondition: null, fast, held, join);
        start.CorrelationId = correlation;
        var run = JoinJobsModule.Track(correlation);

        try
        {
            await manager.AddAsync(start, cancellationToken);
            await _WaitAsync(run.HeldStarted.Task, "the held branch did not start", store, start.Id, cancellationToken);
            (await JobsScenarioReads.WaitForTerminalAsync(store, fast.Id, _WaitBudget, cancellationToken))
                .Status.Should()
                .BeOneOf(JobsScenarioReads.Success);

            // when: the succeeded fan-out node is cancelled
            (await scheduler.CancelAsync(start.Id, cancellationToken))
                .Should()
                .BeTrue("a succeeded fan-out node with a live group accepts a cancel");

            // then: the join ends Cancelled at once, and the running branch stops cooperatively
            (await JobsScenarioReads.ReadAsync(store, join.Id, cancellationToken))!
                .Status.Should()
                .Be(JobStatus.Cancelled);
            (await JobsScenarioReads.WaitForTerminalAsync(store, held.Id, _WaitBudget, cancellationToken))
                .Status.Should()
                .Be(JobStatus.Cancelled);
            (await JobsScenarioReads.WaitForTerminalAsync(store, afterJoin.Id, _WaitBudget, cancellationToken))
                .Status.Should()
                .Be(JobStatus.Skipped);
            run.JoinInvocations.Should().Be(0, "a cancelled join never runs its handler");
            run.CompensateInvocations.Should().Be(0);
            (await JobsScenarioReads.ReadAsync(store, start.Id, cancellationToken))!
                .Status.Should()
                .BeOneOf(JobsScenarioReads.Success);
            (await scheduler.CancelAsync(start.Id, cancellationToken)).Should().BeFalse("the group already ended");
        }
        finally
        {
            run.ReleaseHeld.TrySetResult();
            JoinJobsModule.Forget(correlation);
        }
    }

    private static IJobPersistenceProvider _Store(IServiceProvider services) =>
        services.GetRequiredService<IJobPersistenceProvider>();

    private static TimeJobEntity _Node(string function, RunCondition? runCondition, params TimeJobEntity[] children)
    {
        return new TimeJobEntity
        {
            Function = function,
            RunCondition = runCondition,
            Retries = 0,
            RetryDelays = [TimeSpan.Zero],
            Children = [.. children],
        };
    }

    private static async Task _WaitAsync(
        Task signal,
        string failure,
        IJobPersistenceProvider store,
        Guid startId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await signal.WaitAsync(_WaitBudget, cancellationToken);
        }
        catch (TimeoutException timeout)
        {
            var start = await JobsScenarioReads.ReadAsync(store, startId, cancellationToken);

            var group = start?.Children.Select(x =>
                $"{x.Function} {x.Id} {x.Status}, scheduled time {x.ScheduledAt:O}, changed {x.ChangedAt:O}, "
                + $"lease {x.Lease.State} until {x.Lease.ExpiresAt:O}"
            );

            throw new TimeoutException(
                $"{failure} within {_WaitBudget}: start {start?.Status}; {string.Join("; ", group ?? [])}.",
                timeout
            );
        }
    }
}

/// <summary>
/// The fan-out scenarios' functions. Runs are keyed by the workflow's correlation id, which every node inherits from
/// the fan-out node, so suites running in parallel do not share state.
/// </summary>
public sealed class JoinJobsModule : IJobsModule
{
    public const string Start = "Join_Start";
    public const string SucceedingBranch = "Join_SucceedingBranch";
    public const string FailingBranch = "Join_FailingBranch";
    public const string HeldBranch = "Join_HeldBranch";
    public const string Join = "Join_Join";
    public const string Compensate = "Join_Compensate";

    private static readonly ConcurrentDictionary<string, JoinRun> _Runs = new(StringComparer.Ordinal);

    private JoinJobsModule() { }

    public static JoinRun Track(string correlationId) => _Runs.GetOrAdd(correlationId, static _ => new JoinRun());

    public static void Forget(string correlationId) => _Runs.TryRemove(correlationId, out _);

    private static JoinRun? _Find(JobContext context) =>
        context.CorrelationId is { } correlation && _Runs.TryGetValue(correlation, out var run) ? run : null;

    private static async Task _RunHeldAsync(JobContext context, CancellationToken cancellationToken)
    {
        if (_Find(context) is not { } run)
        {
            return;
        }

        run.HeldStarted.TrySetResult();
        await run.ReleaseHeld.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task _RunJoinAsync(JobContext context, CancellationToken cancellationToken)
    {
        var branches = await context.GetJoinBranchesAsync(cancellationToken).ConfigureAwait(false);

        if (_Find(context) is not { } run)
        {
            return;
        }

        run.Branches = branches;
        Interlocked.Increment(ref run.JoinInvocationCount);
    }

    private static Task _RunCompensateAsync(JobContext context)
    {
        if (_Find(context) is { } run)
        {
            Interlocked.Increment(ref run.CompensateInvocationCount);
        }

        return Task.CompletedTask;
    }

    static void IJobsModule.Register(JobsCatalogBuilder catalog)
    {
        // The registry maps each job type to one function, so every function names its own type.
        var functions = new Dictionary<string, (JobFunctionDelegate Run, Type JobType)>(StringComparer.Ordinal)
        {
            [Start] = (static (_, _, _) => Task.FromResult(Result.Success), typeof(StartJob)),
            [SucceedingBranch] = (static (_, _, _) => Task.FromResult(Result.Success), typeof(SucceedingBranchJob)),
            [FailingBranch] = (
                static (_, _, _) =>
                    Task.FromException<Result>(new InvalidOperationException("The branch failed on purpose.")),
                typeof(FailingBranchJob)
            ),
            [HeldBranch] = (
                static async (_, context, cancellationToken) =>
                {
                    await _RunHeldAsync(context, cancellationToken);
                    return Result.Success;
                },
                typeof(HeldBranchJob)
            ),
            [Join] = (
                static async (_, context, cancellationToken) =>
                {
                    await _RunJoinAsync(context, cancellationToken);
                    return Result.Success;
                },
                typeof(JoinJob)
            ),
            [Compensate] = (
                static async (_, context, _) =>
                {
                    await _RunCompensateAsync(context);
                    return Result.Success;
                },
                typeof(CompensateJob)
            ),
        };

        catalog.AddFunctions(
            functions.ToDictionary(
                static x => x.Key,
                static x => new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = x.Value.Run,
                    MaxConcurrency = 0,
                    JobType = x.Value.JobType,
                },
                StringComparer.Ordinal
            )
        );
        catalog.AddDescriptors(
            functions.ToDictionary(
                static x => x.Key,
                static x => new JobFunctionDescriptor(x.Key, null, string.Empty, JobPriority.Normal, 0),
                StringComparer.Ordinal
            )
        );
    }

    /// <summary>One workflow run the scenario observes.</summary>
    public sealed class JoinRun
    {
        internal int JoinInvocationCount;
        internal int CompensateInvocationCount;

        public TaskCompletionSource HeldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<JobJoinBranch> Branches { get; internal set; } = [];

        public int JoinInvocations => Volatile.Read(ref JoinInvocationCount);

        public int CompensateInvocations => Volatile.Read(ref CompensateInvocationCount);
    }

    public sealed class StartJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class SucceedingBranchJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class FailingBranchJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class HeldBranchJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class JoinJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class CompensateJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
