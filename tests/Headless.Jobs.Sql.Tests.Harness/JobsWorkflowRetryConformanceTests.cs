// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for forward workflow retry (<see cref="IJobScheduler.RetryWorkflowAsync"/>).
/// Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsWorkflowRetryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task retry_topology_scenarios()
    {
        await using var host = await _StartLiveHostAsync("retry-topo", AbortToken);
        await JobsWorkflowRetryScenarios.TopologyScenariosAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task retry_timing_and_wait_scenarios()
    {
        await using var host = await _StartLiveHostAsync("retry-time", AbortToken);
        await JobsWorkflowRetryScenarios.TimingAndWaitScenariosAsync(
            host.Services,
            (stepId, scheduledAt, ct) => _SetStepScheduledAtAsync(host.Services, stepId, scheduledAt, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retry_post_retry_lifecycle_scenarios()
    {
        await using var host = await _StartLiveHostAsync("retry-post", AbortToken);
        await JobsWorkflowRetryScenarios.PostRetryLifecycleScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retry_refusal_scenarios()
    {
        await using var host = await _StartStoppedHostAsync("retry-refuse", AbortToken);
        await JobsWorkflowRetryScenarios.RefusalScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            (wfId, endReason, ct) => _SetWorkflowEndReasonAsync(host.Services, wfId, endReason, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retry_concurrency_and_atomicity_scenarios()
    {
        await using var host = await _StartStoppedHostAsync("retry-conc", AbortToken);
        var provider = (RelationalJobPersistenceProvider)host.Services.GetRequiredService<IJobPersistenceProvider>();

        await JobsWorkflowRetryScenarios.ConcurrencyAndAtomicityScenariosAsync(
            host.Services,
            (wfId, purgeAfter, ct) => _SetWorkflowPurgeAfterAsync(host.Services, wfId, purgeAfter, ct),
            (wfId, endReason, ct) => _SetWorkflowEndReasonAsync(host.Services, wfId, endReason, ct),
            hook => provider.OnRetryWorkflowBeforeCommit = hook,
            AbortToken
        );
    }

    protected async Task VerifyStaleStrandedChildSweepCannotTimeChildAfterWorkflowRetryAsync()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("retry-stranded-guard", ct);
        var store = host.Services.GetRequiredService<IJobPersistenceProvider>();
        var provider = (RelationalJobPersistenceProvider)store;
        var dbFactory = host.Services.GetRequiredService<JobsTestDbFactory>();
        var now = (await store.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;
        var wfId = Guid.NewGuid();
        var gatedId = Guid.NewGuid();
        var ungatedId = Guid.NewGuid();
        Guid[] childIds = [gatedId, ungatedId];

        TimeJobEntity child(Guid id, RunCondition runCondition) =>
            new()
            {
                Id = id,
                ParentId = wfId,
                WorkflowId = wfId,
                Function = WorkflowRetryTestModule.StepFunction,
                RunCondition = runCondition,
                Status = JobStatus.Idle,
                CreatedAt = now,
                UpdatedAt = now,
            };

        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "stale-stranded",
                RootFunction = WorkflowRetryTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                CreatedAt = now,
                ChangedAt = now,
            },
            new TimeJobEntity
            {
                Id = wfId,
                WorkflowId = wfId,
                Function = WorkflowRetryTestModule.StepFunction,
                Status = JobStatus.Failed,
                ScheduledAt = now,
                AuthoredScheduledAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
                Children = [child(gatedId, RunCondition.OnSuccess), child(ungatedId, RunCondition.InProgress)],
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = wfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                ScheduledAt = now,
                OnNodeDeath = NodeDeathPolicy.Retry,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
            },
            [],
            null,
            null,
            ct
        );

        // Strand both children: untimed and idle under an ended parent, still carrying a lease nobody holds. The
        // generation keeps the lease non-idle through the retry reset, so only the parent guard protects them.
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await db.Set<TimeJobEntity>()
                .Where(x => childIds.Contains(x.Id))
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.ScheduledAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.Lease.State, RowLeaseState.Revoked)
                            .SetProperty(x => x.Lease.Generation, 1L),
                    ct
                );
        }

        var retried = new List<(Guid Id, JobStatus Status, DateTimeOffset? ScheduledAt, DateTimeOffset? EligibleAt)>();

        async Task<List<(Guid, JobStatus, DateTimeOffset?, DateTimeOffset?)>> readChildrenAsync()
        {
            var rows = new List<(Guid, JobStatus, DateTimeOffset?, DateTimeOffset?)>();

            foreach (var id in childIds)
            {
                var row = (await store.GetTimeJobByIdAsync(id, ct))!;
                rows.Add((row.Id, row.Status, row.ScheduledAt, row.EligibleAt));
            }

            return rows;
        }

        provider.OnBeforeSettleStrandedUntimedChildrenAsync = async () =>
        {
            provider.OnBeforeSettleStrandedUntimedChildrenAsync = null;

            // Another node settles the children and ends the run, then an operator retries it.
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Set<TimeJobEntity>()
                    .Where(x => childIds.Contains(x.Id))
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobStatus.Skipped)
                                .SetProperty(x => x.SkippedReason, ChainRunConditionRules.RunConditionMismatchReason)
                                .SetProperty(x => x.ExecutedAt, now),
                        ct
                    );
                await db.Set<JobWorkflowInstanceEntity>()
                    .Where(x => x.Id == wfId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobWorkflowStatus.Failed)
                                .SetProperty(x => x.EndReason, JobWorkflowEndReason.Failure)
                                .SetProperty(x => x.CompletedAt, now),
                        ct
                    );
            }

            var revision = (await store.GetWorkflowAsync(wfId, ct))!.Revision;
            var result = await store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = revision,
                    Actor = "ops",
                    Reason = "retry during stalled sweep",
                },
                null,
                false,
                ct
            );
            result.Accepted.Should().BeTrue();
            retried.AddRange(await readChildrenAsync());
        };

        await store.ReclaimStalledTimeJobsAsync(ct);

        retried.Should().HaveCount(2, "the sweep must have reached the seam");
        retried.Should().OnlyContain(x => x.Status == JobStatus.Idle && x.ScheduledAt == null);
        (await readChildrenAsync()).Should().Equal(retried);
    }

    protected async Task VerifyStaleReconcileMismatchSweepCannotSkipChildAfterWorkflowRetryAsync()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("retry-sweep-guard", ct);
        var store = host.Services.GetRequiredService<IJobPersistenceProvider>();
        var provider = (RelationalJobPersistenceProvider)store;
        var dbFactory = host.Services.GetRequiredService<JobsTestDbFactory>();
        var now = (await store.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;
        var wfId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var compId = Guid.NewGuid();

        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "ef-stale-sweep",
                RootFunction = WorkflowRetryTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                CreatedAt = now,
                ChangedAt = now,
            },
            new TimeJobEntity
            {
                Id = wfId,
                WorkflowId = wfId,
                Function = WorkflowRetryTestModule.StepFunction,
                Status = JobStatus.Failed,
                ScheduledAt = now,
                AuthoredScheduledAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = childId,
                        ParentId = wfId,
                        WorkflowId = wfId,
                        Function = WorkflowRetryTestModule.StepFunction,
                        RunCondition = RunCondition.OnSuccess,
                        ScheduledAt = now.AddHours(1),
                        AuthoredScheduledAt = now.AddHours(1),
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = compId,
                WorkflowId = wfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                ScheduledAt = now,
                OnNodeDeath = NodeDeathPolicy.Retry,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
            },
            [],
            null,
            null,
            ct
        );

        provider.OnBeforeReconcileMismatchSkipAsync = async () =>
        {
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Set<TimeJobEntity>()
                    .Where(x => x.Id == childId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobStatus.Skipped)
                                .SetProperty(x => x.SkippedReason, ChainRunConditionRules.RunConditionMismatchReason)
                                .SetProperty(x => x.ExecutedAt, now),
                        ct
                    );
                await db.Set<JobWorkflowInstanceEntity>()
                    .Where(x => x.Id == wfId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobWorkflowStatus.Failed)
                                .SetProperty(x => x.EndReason, JobWorkflowEndReason.Failure)
                                .SetProperty(x => x.CompletedAt, now),
                        ct
                    );
            }

            var rev = (await store.GetWorkflowAsync(wfId, ct))!.Revision;
            var retryResult = await store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "ops",
                    Reason = "retry during stalled sweep",
                },
                null,
                false,
                ct
            );
            retryResult.Accepted.Should().BeTrue();
        };

        try
        {
            var skipped = await store.SkipStrandedTimedChildrenAsync(ct);
            skipped.Should().Be(0, "a stalled mismatch sweep must not skip a child whose parent was retried to Idle");
        }
        finally
        {
            provider.OnBeforeReconcileMismatchSkipAsync = null;
        }

        (await store.GetTimeJobByIdAsync(wfId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(childId, ct))!.Status.Should().Be(JobStatus.Idle);

        // 2. Also prove ApplyParentTerminalRunConditionsAsync(null) with an OnDecision child AND
        //    PrepareStrandedWorkflowWaitsAsync on an unarmed Reserved wait both refuse to skip after retry!
        var decWfId = Guid.NewGuid();
        var decChildId = Guid.NewGuid();
        var waitChildId = Guid.NewGuid();
        var decCompId = Guid.NewGuid();

        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = decWfId,
                Name = "ef-stale-sweep-decision-and-wait",
                RootFunction = WorkflowRetryTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                CreatedAt = now,
                ChangedAt = now,
            },
            new TimeJobEntity
            {
                Id = decWfId,
                WorkflowId = decWfId,
                Function = WorkflowRetryTestModule.StepFunction,
                DeclaredDecisionPaths = ["alpha"],
                Status = JobStatus.Failed,
                ScheduledAt = now,
                AuthoredScheduledAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = decChildId,
                        ParentId = decWfId,
                        WorkflowId = decWfId,
                        Function = WorkflowRetryTestModule.StepFunction,
                        RunCondition = RunCondition.OnDecision,
                        DecisionPath = "alpha",
                        ScheduledAt = now.AddHours(1),
                        AuthoredScheduledAt = now.AddHours(1),
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                    new TimeJobEntity
                    {
                        Id = waitChildId,
                        ParentId = decWfId,
                        WorkflowId = decWfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        SignalName = JobsWorkflowRetryScenarios.RetrySignalKey.Name,
                        SignalVersion = JobsWorkflowRetryScenarios.RetrySignalKey.Version,
                        SignalOccurrence = $"stale-wait-{decWfId:N}",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(10).Ticks,
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = decCompId,
                WorkflowId = decWfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                ScheduledAt = now,
                OnNodeDeath = NodeDeathPolicy.Retry,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
            },
            [],
            null,
            null,
            ct
        );

        var firedSecondRace = false;
        provider.OnBeforeReconcileMismatchSkipAsync = async () =>
        {
            if (firedSecondRace)
            {
                return;
            }

            firedSecondRace = true;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Set<TimeJobEntity>()
                    .Where(x => x.Id == decChildId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobStatus.Skipped)
                                .SetProperty(x => x.SkippedReason, ChainRunConditionRules.DecisionPathNotSelectedReason)
                                .SetProperty(x => x.ExecutedAt, now),
                        ct
                    );
                await db.Set<TimeJobEntity>()
                    .Where(x => x.Id == waitChildId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobStatus.Skipped)
                                .SetProperty(x => x.SkippedReason, ChainRunConditionRules.RunConditionMismatchReason)
                                .SetProperty(x => x.ExecutedAt, now),
                        ct
                    );
                await db.Set<JobWorkflowInstanceEntity>()
                    .Where(x => x.Id == decWfId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobWorkflowStatus.Failed)
                                .SetProperty(x => x.EndReason, JobWorkflowEndReason.Failure)
                                .SetProperty(x => x.CompletedAt, now),
                        ct
                    );
            }

            var rev = (await store.GetWorkflowAsync(decWfId, ct))!.Revision;
            var retryResult = await store.RetryWorkflowAsync(
                decWfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "ops",
                    Reason = "retry during stalled decision+wait sweep",
                },
                null,
                false,
                ct
            );
            retryResult.Accepted.Should().BeTrue();
        };

        try
        {
            await store.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);
        }
        finally
        {
            provider.OnBeforeReconcileMismatchSkipAsync = null;
        }

        firedSecondRace.Should().BeTrue();
        (await store.GetTimeJobByIdAsync(decWfId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(decChildId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(waitChildId, ct))!.Status.Should().Be(JobStatus.Idle);

        // 3. Also prove PrepareStrandedWorkflowWaitsAsync specifically refuses to skip an unarmed wait after retry.
        var waitOnlyWfId = Guid.NewGuid();
        var waitOnlyChildId = Guid.NewGuid();
        var waitOnlyCompId = Guid.NewGuid();

        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = waitOnlyWfId,
                Name = "ef-stale-stranded-wait",
                RootFunction = WorkflowRetryTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                CreatedAt = now,
                ChangedAt = now,
            },
            new TimeJobEntity
            {
                Id = waitOnlyWfId,
                WorkflowId = waitOnlyWfId,
                Function = WorkflowRetryTestModule.StepFunction,
                Status = JobStatus.Failed,
                ScheduledAt = now,
                AuthoredScheduledAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = waitOnlyChildId,
                        ParentId = waitOnlyWfId,
                        WorkflowId = waitOnlyWfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        SignalName = JobsWorkflowRetryScenarios.RetrySignalKey.Name,
                        SignalVersion = JobsWorkflowRetryScenarios.RetrySignalKey.Version,
                        SignalOccurrence = $"stale-stranded-wait-{waitOnlyWfId:N}",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(10).Ticks,
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = waitOnlyCompId,
                WorkflowId = waitOnlyWfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                ScheduledAt = now,
                OnNodeDeath = NodeDeathPolicy.Retry,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
            },
            [],
            null,
            null,
            ct
        );

        var firedWaitRecoveryRace = false;
        provider.OnBeforeReconcileMismatchSkipAsync = async () =>
        {
            if (firedWaitRecoveryRace)
            {
                return;
            }

            firedWaitRecoveryRace = true;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Set<TimeJobEntity>()
                    .Where(x => x.Id == waitOnlyChildId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobStatus.Skipped)
                                .SetProperty(x => x.SkippedReason, ChainRunConditionRules.RunConditionMismatchReason)
                                .SetProperty(x => x.ExecutedAt, now),
                        ct
                    );
                await db.Set<JobWorkflowInstanceEntity>()
                    .Where(x => x.Id == waitOnlyWfId)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.Status, JobWorkflowStatus.Failed)
                                .SetProperty(x => x.EndReason, JobWorkflowEndReason.Failure)
                                .SetProperty(x => x.CompletedAt, now),
                        ct
                    );
            }

            var rev = (await store.GetWorkflowAsync(waitOnlyWfId, ct))!.Revision;
            var retryResult = await store.RetryWorkflowAsync(
                waitOnlyWfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "ops",
                    Reason = "retry during stranded-wait recovery",
                },
                null,
                false,
                ct
            );
            retryResult.Accepted.Should().BeTrue();
        };

        try
        {
            await store.ReclaimStalledTimeJobsAsync(ct);
        }
        finally
        {
            provider.OnBeforeReconcileMismatchSkipAsync = null;
        }

        firedWaitRecoveryRace.Should().BeTrue();
        (await store.GetTimeJobByIdAsync(waitOnlyWfId, ct))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(waitOnlyChildId, ct))!.Status.Should().Be(JobStatus.Idle);
    }

    protected static async Task _SeedFailedRootWithIdleOnSuccessChildAsync(
        IJobPersistenceProvider store,
        Guid wfId,
        Guid childId,
        Guid compId,
        string name,
        DateTimeOffset now,
        CancellationToken ct
    )
    {
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = name,
                RootFunction = WorkflowRetryTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                CreatedAt = now,
                ChangedAt = now,
            },
            new TimeJobEntity
            {
                Id = wfId,
                WorkflowId = wfId,
                Function = WorkflowRetryTestModule.StepFunction,
                Status = JobStatus.Failed,
                ScheduledAt = now,
                AuthoredScheduledAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = childId,
                        ParentId = wfId,
                        WorkflowId = wfId,
                        Function = WorkflowRetryTestModule.StepFunction,
                        RunCondition = RunCondition.OnSuccess,
                        ScheduledAt = now.AddHours(1),
                        AuthoredScheduledAt = now.AddHours(1),
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = compId,
                WorkflowId = wfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                ScheduledAt = now,
                OnNodeDeath = NodeDeathPolicy.Retry,
                CreatedAt = now,
                UpdatedAt = now,
                ExecutedAt = now,
            },
            [],
            null,
            null,
            ct
        );
    }

    protected static async Task _SettleFailedWorkflowWithSkippedChildAsync(
        JobsTestDbFactory dbFactory,
        Guid wfId,
        Guid childId,
        DateTimeOffset now,
        CancellationToken ct
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Set<TimeJobEntity>()
            .Where(x => x.Id == childId)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, JobStatus.Skipped)
                        .SetProperty(x => x.SkippedReason, ChainRunConditionRules.RunConditionMismatchReason)
                        .SetProperty(x => x.ExecutedAt, now),
                ct
            );
        await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == wfId)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, JobWorkflowStatus.Failed)
                        .SetProperty(x => x.EndReason, JobWorkflowEndReason.Failure)
                        .SetProperty(x => x.CompletedAt, now),
                ct
            );
    }

    protected static async Task _SetWorkflowDeadlineAtAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<JobsTestDbFactory>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeadlineAt, deadlineAt), ct);
        updated.Should().Be(1);
        services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(deadlineAt);
    }

    protected static async Task _SetWorkflowPurgeAfterAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset purgeAfter,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<JobsTestDbFactory>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.PurgeAfter, purgeAfter), ct);
        updated.Should().Be(1);
    }

    protected static async Task _SetWorkflowEndReasonAsync(
        IServiceProvider services,
        Guid workflowId,
        JobWorkflowEndReason? endReason,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<JobsTestDbFactory>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndReason, endReason), ct);
        updated.Should().Be(1);
    }

    protected static async Task _SetStepScheduledAtAsync(
        IServiceProvider services,
        Guid stepId,
        DateTimeOffset scheduledAt,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<JobsTestDbFactory>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var utc = scheduledAt;
        var step = await db.Set<TimeJobEntity>()
            .AsNoTracking()
            .Where(x => x.Id == stepId)
            .Select(x => new { x.WaitArmedAt, x.WaitTimeoutTicks })
            .SingleAsync(ct);

        int updated;
        if (step.WaitArmedAt is not null && step.WaitTimeoutTicks is { } timeoutTicks)
        {
            var shiftedArmedAt = utc - TimeSpan.FromTicks(timeoutTicks);
            updated = await db.Set<TimeJobEntity>()
                .Where(x => x.Id == stepId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.ScheduledAt, utc).SetProperty(x => x.WaitArmedAt, shiftedArmedAt),
                    ct
                );
        }
        else
        {
            updated = await db.Set<TimeJobEntity>()
                .Where(x => x.Id == stepId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ScheduledAt, utc), ct);
        }

        updated.Should().Be(1);
        services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(utc);
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(string nodePrefix, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodePrefix,
            resetDatabase: true,
            createSchema: true,
            configureServices: static services => services.AddJobStateObserver(),
            configureJobs: static jobs =>
            {
                jobs.AddModule<WorkflowRetryTestModule>();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(5));
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    private Task<StartedJobsHost> _StartStoppedHostAsync(string nodePrefix, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodePrefix,
            resetDatabase: true,
            createSchema: true,
            configureJobs: static jobs =>
            {
                jobs.AddModule<WorkflowRetryTestModule>();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(30));
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );
}

/// <summary>
/// Adds the facts that need a database server: a second writer while a transaction is open, a clock of its own, command
/// events, or keyed jobs.
/// </summary>
public abstract class JobsServerWorkflowRetryConformanceTests<TFixture>(TFixture fixture)
    : JobsWorkflowRetryConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task stale_reconcile_mismatch_sweep_cannot_skip_child_after_workflow_retry() =>
        VerifyStaleReconcileMismatchSweepCannotSkipChildAfterWorkflowRetryAsync();

    [Fact]
    public virtual Task stale_stranded_child_sweep_cannot_time_child_after_workflow_retry() =>
        VerifyStaleStrandedChildSweepCannotTimeChildAfterWorkflowRetryAsync();
}
