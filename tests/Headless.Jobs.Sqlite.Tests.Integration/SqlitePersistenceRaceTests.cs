// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqlitePersistenceRaceTests(SqliteJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task request_join_group_cancellation_settles_children_of_branch_that_became_idle_before_update()
    {
        var ct = AbortToken;
        var branchId = Guid.NewGuid();
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync("join-cancel-race", hook, ct);
        var persistence = host.Persistence;

        var fanOutId = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var onCancelledChildId = Guid.NewGuid();
        var onSuccessChildId = Guid.NewGuid();

        var fanOut = new TimeJobEntity
        {
            Id = fanOutId,
            Function = "fanout.root",
            ScheduledAt = FixedInstants.LongPast,
            Children =
            [
                new TimeJobEntity
                {
                    Id = joinId,
                    Function = "fanout.join",
                    RunCondition = RunCondition.OnSuccess,
                    JoinPolicy = JoinPolicy.AllSucceeded,
                },
                new TimeJobEntity
                {
                    Id = branchId,
                    Function = "fanout.branch",
                    RunCondition = RunCondition.OnSuccess,
                    Children =
                    [
                        new TimeJobEntity
                        {
                            Id = onCancelledChildId,
                            Function = "branch.on_cancelled",
                            RunCondition = RunCondition.OnCancelled,
                        },
                        new TimeJobEntity
                        {
                            Id = onSuccessChildId,
                            Function = "branch.on_success",
                            RunCondition = RunCondition.OnSuccess,
                        },
                    ],
                },
            ],
        };

        await persistence.AddTimeJobsAsync([fanOut], ct);

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Succeeded', \"ExecutedAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;",
            ct,
            ("@id", fanOutId)
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"JoinId\" = @joinId, \"Status\" = 'Queued', \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = 'other@1', \"LeaseExpiresAt\" = {fixture.LeaseDatabaseClockSql} WHERE \"Id\" = @id;",
            ct,
            ("@joinId", joinId),
            ("@id", branchId)
        );

        // The claimed branch is released between the member snapshot and its cancellation write.
        hook.Arm(
            sql => _Updates(sql) && sql.Contains(fixture.Sql("\"CancelRequested\""), StringComparison.Ordinal),
            command =>
                _Execute(
                    host,
                    command,
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Idle', \"LeaseState\" = {(short)RowLeaseState.Idle} WHERE \"Id\" = @id;",
                    x => x.Guid("id", branchId)
                )
        );
        var result = await persistence.RequestJoinGroupCancellationAsync(fanOutId, ct);

        hook.Fired.Should().BeTrue();
        result.Accepted.Should().BeTrue();
        result.CancelledIds.Should().Contain(branchId);

        var storedBranch = (await persistence.GetTimeJobByIdAsync(branchId, ct))!;
        var storedOnCancelled = (await persistence.GetTimeJobByIdAsync(onCancelledChildId, ct))!;
        var storedOnSuccess = (await persistence.GetTimeJobByIdAsync(onSuccessChildId, ct))!;

        storedBranch.Status.Should().Be(JobStatus.Cancelled);
        storedOnCancelled.Status.Should().Be(JobStatus.Idle);
        storedOnCancelled
            .ScheduledAt.Should()
            .NotBeNull("newly-Idle branch cancelled in the group must promote its OnCancelled untimed child");
        storedOnSuccess
            .Status.Should()
            .Be(
                JobStatus.Skipped,
                "newly-Idle branch cancelled in the group must skip its mismatched OnSuccess untimed child"
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task release_dead_node_time_jobs_does_not_settle_children_when_cancel_update_misses_rows(bool partial)
    {
        var ct = AbortToken;
        var startedBranchId = Guid.NewGuid();
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync("dead-node-cancel-race", hook, ct);
        var persistence = host.Persistence;
        const string deadOwner = "cluster/dead-node@1";

        var fanOutId = Guid.NewGuid();
        var joinId = Guid.NewGuid();
        var startedChildId = Guid.NewGuid();
        var startedGatedChildId = Guid.NewGuid();
        var cancelledBranchId = Guid.NewGuid();
        var cancelledChildId = Guid.NewGuid();

        List<TimeJobEntity> fanOutChildren =
        [
            new TimeJobEntity
            {
                Id = joinId,
                Function = "fanout.join",
                RunCondition = RunCondition.OnSuccess,
                JoinPolicy = JoinPolicy.AllSucceeded,
            },
            new TimeJobEntity
            {
                Id = startedBranchId,
                Function = "fanout.branch.started",
                RunCondition = RunCondition.OnSuccess,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = startedChildId,
                        Function = "child.of.started.ungated",
                        RunCondition = RunCondition.InProgress,
                    },
                    new TimeJobEntity
                    {
                        Id = startedGatedChildId,
                        Function = "child.of.started.gated",
                        RunCondition = RunCondition.OnSuccess,
                    },
                ],
            },
        ];

        if (partial)
        {
            fanOutChildren.Add(
                new TimeJobEntity
                {
                    Id = cancelledBranchId,
                    Function = "fanout.branch.cancelled",
                    RunCondition = RunCondition.OnSuccess,
                    Children =
                    [
                        new TimeJobEntity
                        {
                            Id = cancelledChildId,
                            Function = "child.of.cancelled.ungated",
                            RunCondition = RunCondition.InProgress,
                        },
                    ],
                }
            );
        }

        var fanOut = new TimeJobEntity
        {
            Id = fanOutId,
            Function = "fanout.root",
            ScheduledAt = FixedInstants.LongPast,
            Children = fanOutChildren,
        };
        await persistence.AddTimeJobsAsync([fanOut], ct);

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"JoinId\" = @joinId, \"Status\" = 'Queued', \"CancelRequested\" = 1, \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = @owner, \"LeaseExpiresAt\" = '2099-01-01 00:00:00.000000+00:00' WHERE \"Id\" = @id;",
            ct,
            ("@joinId", joinId),
            ("@owner", deadOwner),
            ("@id", startedBranchId)
        );
        if (partial)
        {
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"JoinId\" = @joinId, \"Status\" = 'Queued', \"CancelRequested\" = 1, \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = @owner, \"LeaseExpiresAt\" = '2099-01-01 00:00:00.000000+00:00' WHERE \"Id\" = @id;",
                ct,
                ("@joinId", joinId),
                ("@owner", deadOwner),
                ("@id", cancelledBranchId)
            );
        }

        // The branch starts between the candidate read and the cancellation write.
        hook.Arm(
            sql =>
                _Updates(sql)
                && sql.Contains(fixture.Sql("\"AttemptStartedAt\""), StringComparison.Ordinal)
                && sql.Contains("'Queued'", StringComparison.Ordinal)
                && sql.Contains("'Cancelled'", StringComparison.Ordinal),
            command =>
                _Execute(
                    host,
                    command,
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'InProgress', \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseExpiresAt\" = @expires WHERE \"Id\" = @id;",
                    x => x.Instant("expires", _FarFuture).Guid("id", startedBranchId)
                )
        );
        var counts = await persistence.ReleaseDeadNodeTimeJobResourcesAsync(deadOwner, ct);

        hook.Fired.Should().BeTrue();
        counts.Cancelled.Should().Be(partial ? 1 : 0);

        var startedBranch = (await persistence.GetTimeJobByIdAsync(startedBranchId, ct))!;
        var startedChild = (await persistence.GetTimeJobByIdAsync(startedChildId, ct))!;
        var startedGatedChild = (await persistence.GetTimeJobByIdAsync(startedGatedChildId, ct))!;
        startedBranch.Status.Should().Be(JobStatus.InProgress);
        startedChild
            .Status.Should()
            .Be(
                JobStatus.Idle,
                "a row that moved to InProgress before the cancel update must not have its ungated child skipped"
            );
        startedGatedChild
            .ScheduledAt.Should()
            .BeNull("a row that moved to InProgress before the cancel update must not have its gated child released");

        if (partial)
        {
            var cancelledBranch = (await persistence.GetTimeJobByIdAsync(cancelledBranchId, ct))!;
            var cancelledChild = (await persistence.GetTimeJobByIdAsync(cancelledChildId, ct))!;
            cancelledBranch.Status.Should().Be(JobStatus.Cancelled);
            cancelledChild.Status.Should().Be(JobStatus.Skipped);
        }
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("in_progress_same_owner")]
    [InlineData("rescheduled_future")]
    public async Task acquire_immediate_time_jobs_refuses_mutated_row_on_same_updated_at_tick(string mutation)
    {
        var ct = AbortToken;
        var jobId = Guid.NewGuid();
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync($"imm-time-{mutation}", hook, ct, waitForStampOwner: true);
        await host.Persistence.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = jobId,
                    Function = "immediate.guard",
                    ScheduledAt = FixedInstants.LongPast,
                },
            ],
            ct
        );

        // The row changes between the candidate read and the grant without moving its version token.
        var (assignments, bind) = mutation switch
        {
            "cancelled" => (
                $"\"Status\" = 'Cancelled', \"LeaseState\" = {(short)RowLeaseState.Revoked}",
                (Action<JobsCommand>)(static _ => { })
            ),
            "in_progress_same_owner" => (
                $"\"Status\" = 'InProgress', \"LeaseGeneration\" = 5, \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = @owner, \"LeaseExpiresAt\" = @at",
                x => x.Text("owner", host.OwnerTag).Instant("at", _FarFuture)
            ),
            "rescheduled_future" => ("\"ScheduledAt\" = @at", x => x.Instant("at", _FarFuture)),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null),
        };
        hook.Arm(
            static sql => _Updates(sql),
            command =>
                _Execute(
                    host,
                    command,
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET {assignments} WHERE \"Id\" = @id;",
                    x =>
                    {
                        bind(x);
                        x.Guid("id", jobId);
                    }
                )
        );
        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([jobId], ct);

        hook.Fired.Should().BeTrue();
        acquired.Should().BeEmpty();

        var stored = (await host.Persistence.GetTimeJobByIdAsync(jobId, ct))!;
        var expectedStatus = mutation switch
        {
            "cancelled" => JobStatus.Cancelled,
            "in_progress_same_owner" => JobStatus.InProgress,
            "rescheduled_future" => JobStatus.Idle,
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null),
        };
        stored.Status.Should().Be(expectedStatus);
        if (string.Equals(mutation, "in_progress_same_owner", StringComparison.Ordinal))
        {
            stored.Lease.Generation.Should().Be(5);
        }
    }

    [Fact]
    public async Task acquire_immediate_cron_occurrences_stamps_granted_lease_generation_over_competing_claim()
    {
        var ct = AbortToken;
        var occurrenceId = Guid.NewGuid();
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync("imm-cron-gen", hook, ct, waitForStampOwner: true);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "imm-cron-gen", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            ct
        );

        // A second claim by this node takes a newer generation between the grant and the reload.
        hook.Arm(
            sql =>
                sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains(fixture.QualifiedCronJobsTable, StringComparison.Ordinal),
            command =>
                _Execute(
                    host,
                    command,
                    $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET \"LeaseGeneration\" = \"LeaseGeneration\" + 1 WHERE \"Id\" = @id;",
                    x => x.Guid("id", occurrenceId)
                )
        );
        var acquired = await host.Persistence.AcquireImmediateCronOccurrencesAsync([occurrenceId], ct);

        hook.Fired.Should().BeTrue();
        var returned = acquired.Should().ContainSingle().Subject;
        returned
            .Lease.Generation.Should()
            .Be(1, "the reloaded entity must carry this claim's granted generation, not a competing claim's");
        returned.Lease.Holder.Should().Be(host.OwnerTag);
        returned.Lease.State.Should().Be(RowLeaseState.Active);
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("in_progress_same_owner")]
    public async Task acquire_immediate_cron_occurrences_refuses_mutated_row_on_same_updated_at_tick(string mutation)
    {
        var ct = AbortToken;
        var occurrenceId = Guid.NewGuid();
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync($"imm-cron-{mutation}", hook, ct, waitForStampOwner: true);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, $"imm-cron-{mutation}", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            ct
        );

        var assignments = mutation switch
        {
            "skipped" => $"\"Status\" = 'Skipped', \"LeaseState\" = {(short)RowLeaseState.Revoked}",
            "in_progress_same_owner" =>
                $"\"Status\" = 'InProgress', \"LeaseGeneration\" = 5, \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = @owner",
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null),
        };
        hook.Arm(
            static sql => _Updates(sql),
            command =>
                _Execute(
                    host,
                    command,
                    $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET {assignments} WHERE \"Id\" = @id;",
                    x => x.Text("owner", host.OwnerTag).Guid("id", occurrenceId)
                )
        );
        var acquired = await host.Persistence.AcquireImmediateCronOccurrencesAsync([occurrenceId], ct);

        hook.Fired.Should().BeTrue();
        acquired.Should().BeEmpty();

        var stored = (await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.Id == occurrenceId, ct)).Single();
        var expectedStatus = string.Equals(mutation, "skipped", StringComparison.Ordinal)
            ? JobStatus.Skipped
            : JobStatus.InProgress;
        stored.Status.Should().Be(expectedStatus);
        if (string.Equals(mutation, "in_progress_same_owner", StringComparison.Ordinal))
        {
            stored.Lease.Generation.Should().Be(5);
        }
    }

    [Fact]
    public async Task finish_interrupted_skip_cascades_updates_workflow_completion_before_closing_signal_keys()
    {
        var ct = AbortToken;
        var waitId = Guid.NewGuid();
        string? signalKeyStateAtCompletionWrite = null;
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync("skip-cascade-lock-order", hook, ct);
        var dbFactory = host.Services.GetRequiredService<JobsTestDbFactory>();
        var now = await fixture.ReadStoreUtcNowAsync(ct);

        var workflowId = Guid.NewGuid();
        var skippedMidId = Guid.NewGuid();
        var completionId = Guid.NewGuid();

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.Set<TimeJobEntity>()
                .AddRange(
                    new TimeJobEntity
                    {
                        Id = workflowId,
                        Function = "wf.root",
                        ScheduledAt = FixedInstants.LongPast,
                    },
                    new TimeJobEntity
                    {
                        Id = skippedMidId,
                        Function = "wf.mid",
                        RunCondition = RunCondition.OnSuccess,
                    },
                    new TimeJobEntity
                    {
                        Id = waitId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        SignalName = "order.approved",
                        SignalVersion = "1",
                        SignalOccurrence = "occ-1",
                    },
                    new TimeJobEntity
                    {
                        Id = completionId,
                        Function = JobContract.WorkflowCompletionFunction,
                        ScheduledAt = now.AddHours(1),
                    }
                );
            db.Set<JobSignalKeyEntity>()
                .Add(
                    new JobSignalKeyEntity
                    {
                        ScopeKey = "S",
                        SignalName = "order.approved",
                        Occurrence = "occ-1",
                        State = JobSignalKeyState.Reserved,
                        WorkflowId = workflowId,
                        OwnerJobId = waitId,
                        ExpectedVersion = "1",
                    }
                );
            await db.SaveChangesAsync(ct);
        }

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"WorkflowId\" = @wf, \"Status\" = 'Cancelled', \"ExecutedAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;",
            ct,
            ("@wf", workflowId),
            ("@id", workflowId)
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"WorkflowId\" = @wf, \"ParentId\" = @wf, \"Status\" = 'Skipped', \"ExecutedAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;",
            ct,
            ("@wf", workflowId),
            ("@id", skippedMidId)
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"WorkflowId\" = @wf, \"ParentId\" = @parent WHERE \"Id\" = @id;",
            ct,
            ("@wf", workflowId),
            ("@parent", skippedMidId),
            ("@id", waitId)
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"WorkflowId\" = @wf WHERE \"Id\" = @id;",
            ct,
            ("@wf", workflowId),
            ("@id", completionId)
        );

        var keys = host.Services.GetRequiredService<RelationalJobsStorage>().Tables.SignalKeys;
        hook.Arm(
            static sql =>
                _Updates(sql) && sql.Contains(JobContract.WorkflowCompletionFunction, StringComparison.Ordinal),
            command => signalKeyStateAtCompletionWrite = _OnSameConnection(host, command, async session =>
                {
                    await using var probe = session.Command(
                        $"SELECT {keys.State} FROM {keys.Sql} WHERE {keys.OwnerJobId} = @waitId"
                    );

                    return await probe
                        .Guid("waitId", waitId)
                        .ReadFirstAsync(
                            static reader => Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture),
                            CancellationToken.None
                        );
                })
        );
        var skipped = await host.Persistence.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, ct);

        skipped.Should().Be(1);
        hook.Fired.Should().BeTrue();
        signalKeyStateAtCompletionWrite
            .Should()
            .Be(
                nameof(JobSignalKeyState.Reserved),
                "the workflow completion is written before the signal keys close, which keeps the lock order"
            );

        await using var verifyDb = await dbFactory.CreateDbContextAsync(ct);
        var finalKey = await verifyDb.Set<JobSignalKeyEntity>().SingleAsync(x => x.OwnerJobId == waitId, ct);
        finalKey.State.Should().Be(JobSignalKeyState.Closed);
    }

    [Theory]
    [InlineData(JobStatus.Idle)]
    [InlineData(JobStatus.InProgress)]
    public async Task apply_cron_recovery_handles_concurrent_occurrence_insert_at_target_instant(
        JobStatus competingStatus
    )
    {
        var ct = AbortToken;
        var cronId = Guid.NewGuid();
        var competingId = Guid.NewGuid();
        var baseInstant = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var firstMissed = baseInstant.AddMinutes(1);
        var secondMissed = baseInstant.AddMinutes(2);
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync($"recovery-race-{competingStatus}", hook, ct);
        await fixture.SeedCronJobAsync(
            cronId,
            $"recovery-race-{competingStatus}",
            "* * * * *",
            NodeDeathPolicy.Retry,
            ct
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedCronJobsTable} SET \"ReconciledThrough\" = @reconciled, \"NextDueAt\" = @nextDue WHERE \"Id\" = @id;",
            ct,
            ("@reconciled", fixture.InstantParameter(baseInstant)),
            ("@nextDue", fixture.InstantParameter(firstMissed)),
            ("@id", cronId)
        );

        var request = new CronRecoveryRequest
        {
            CronJobId = cronId,
            ObservedReconciledThrough = baseInstant,
            ObservedNextDueAt = firstMissed,
            ExpectedScheduleRevision = 0L,
            RecoveredThrough = secondMissed,
            NextDueAt = secondMissed.AddMinutes(1),
            BoundedProgressThrough = secondMissed,
            NextDueAfterBoundedProgress = secondMissed.AddMinutes(1),
            EvaluationSaturated = false,
            EarliestMissedAt = firstMissed,
            Policy = MissedRunPolicy.Coalesce,
            MissedInstants = [firstMissed, secondMissed],
            CoalescedOccurrenceId = Guid.NewGuid(),
            OnNodeDeath = NodeDeathPolicy.Retry,
            AuditAt = secondMissed.AddSeconds(5),
            EvaluationFingerprint = "fp-1",
        };

        _InsertCompetingOccurrenceBeforeTheStore(host, hook, competingId, cronId, firstMissed, competingStatus);
        var result = await host.Persistence.ApplyCronRecoveryAsync(request, ct);

        hook.Fired.Should().BeTrue();
        result.Should().NotBeNull();
        result!.CoalescedRun.Should().NotBeNull();

        if (competingStatus == JobStatus.Idle)
        {
            result
                .CoalescedRun!.Id.Should()
                .Be(competingId, "concurrent Idle occurrence should be repurposed as the coalesced run");
            result.CoalescedRun.ScheduledAt.Should().Be(firstMissed);
        }
        else
        {
            result
                .CoalescedRun!.ScheduledAt.Should()
                .Be(
                    secondMissed,
                    "concurrent InProgress occurrence accounts for the first instant so recovery materializes the next missed instant"
                );
            var occurrences = await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct);
            occurrences.Should().HaveCount(2);
            occurrences.Single(x => x.Id == competingId).Status.Should().Be(JobStatus.InProgress);
        }
    }

    [Fact]
    public async Task materialize_cron_schedule_occurrence_handles_concurrent_occurrence_insert_at_target_instant()
    {
        var ct = AbortToken;
        var cronId = Guid.NewGuid();
        var competingId = Guid.NewGuid();
        var dueInstant = FixedInstants.LongPast;
        var hook = new SqliteStatementHook();

        await using var host = await _StartHookedHostAsync("materialize-race", hook, ct);
        await fixture.SeedCronJobAsync(cronId, "materialize-race", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedCronJobsTable} SET \"ReconciledThrough\" = @reconciled, \"NextDueAt\" = @nextDue WHERE \"Id\" = @id;",
            ct,
            ("@reconciled", fixture.InstantParameter(dueInstant.AddMinutes(-1))),
            ("@nextDue", fixture.InstantParameter(dueInstant)),
            ("@id", cronId)
        );

        var materialization = new CronScheduleMaterialization
        {
            ScheduledAt = dueInstant,
            Advance = new CronScheduleAdvance
            {
                CronJobId = cronId,
                ObservedReconciledThrough = dueInstant.AddMinutes(-1),
                ObservedNextDueAt = dueInstant,
                ExpectedScheduleRevision = 0L,
                ReconciledThrough = dueInstant,
                NextDueAt = dueInstant.AddMinutes(1),
                EvaluationFingerprint = "fp-mat",
            },
        };

        _InsertCompetingOccurrenceBeforeTheStore(host, hook, competingId, cronId, dueInstant, JobStatus.Idle);
        var result = await host.Persistence.MaterializeCronScheduleOccurrenceAsync(materialization, ct);

        hook.Fired.Should().BeTrue();
        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceExists);
        result.OccurrenceId.Should().Be(competingId);
    }

    private static readonly DateTimeOffset _FarFuture = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private Task<StartedJobsHost> _StartHookedHostAsync(
        string nodeId,
        SqliteStatementHook hook,
        CancellationToken ct,
        bool waitForStampOwner = false
    ) =>
        fixture.StartHostAsync(
            nodeId,
            waitForStampOwner: waitForStampOwner,
            configureServices: hook.Register,
            cancellationToken: ct
        );

    private static bool _Updates(string sql) =>
        sql.TrimStart().StartsWith("UPDATE ", StringComparison.OrdinalIgnoreCase);

    // The store's own session binds the values, so they are stored exactly as the store stores them.
    private static T _OnSameConnection<T>(StartedJobsHost host, DbCommand command, Func<JobsSession, Task<T>> work)
    {
        var storage = host.Services.GetRequiredService<RelationalJobsStorage>();
        var session = new JobsSession(
            command.Connection!,
            command.Transaction,
            storage.Tables,
            commandTimeoutSeconds: 5
        );

#pragma warning disable VSTHRD002, MA0045 // SQLite completes synchronously, and the work must end before the held statement runs.
        return work(session).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, MA0045
    }

    private void _Execute(StartedJobsHost host, DbCommand command, string sql, Action<JobsCommand> bind)
    {
        _ = _OnSameConnection(host, command, async session =>
        {
            await using var side = session.Command(fixture.Sql(sql));
            bind(side);
            var rows = await side.ExecuteAsync(CancellationToken.None);
            rows.Should().Be(1, "the test must change exactly the row under test");

            return rows;
        });
    }

    // Lands after the store has read the instant and before it inserts, as another writer's commit would.
    private void _InsertCompetingOccurrenceBeforeTheStore(
        StartedJobsHost host,
        SqliteStatementHook hook,
        Guid occurrenceId,
        Guid cronId,
        DateTimeOffset scheduledAt,
        JobStatus status
    ) =>
        hook.Arm(
            sql =>
                sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains(fixture.QualifiedCronJobOccurrencesTable, StringComparison.Ordinal),
            command => _ = _OnSameConnection(host, command, async session =>
                {
                    await session.InsertCronJobOccurrencesAsync(
                        [
                            new CronJobOccurrenceEntity
                            {
                                Id = occurrenceId,
                                CronJobId = cronId,
                                Function = "competing.fn",
                                ContractVersion = "1",
                                Status = status,
                                ScheduledAt = scheduledAt,
                                OnNodeDeath = NodeDeathPolicy.Retry,
                                Disposition = CronOccurrenceDisposition.Accounted,
                                CreatedAt = scheduledAt,
                                UpdatedAt = scheduledAt,
                            },
                        ],
                        CancellationToken.None
                    );

                    return true;
                })
        );
}
