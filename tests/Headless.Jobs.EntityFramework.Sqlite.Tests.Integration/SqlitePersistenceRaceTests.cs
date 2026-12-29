// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
        var transitioned = 0;
        var armed = false;

        var interceptor = new SqlActionInterceptor(
            onNonQueryExecuting: async (command, innerCt) =>
            {
                if (
                    armed
                    && command.CommandText.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("CancelRequested", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref transitioned, 1) == 0
                )
                {
                    await _ExecuteOnSameTransactionAsync(
                        command,
                        $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Idle', \"LeaseState\" = {(short)RowLeaseState.Idle} WHERE \"Id\" = @branchId;",
                        [("@branchId", branchId)],
                        innerCt
                    );
                }
            }
        );

        await using var host = await fixture.StartHostAsync(
            "join-cancel-race",
            interceptor: interceptor,
            cancellationToken: ct
        );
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

        armed = true;
        var result = await persistence.RequestJoinGroupCancellationAsync(fanOutId, ct);
        armed = false;

        Volatile.Read(ref transitioned).Should().Be(1);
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
        var moved = 0;
        var armed = false;

        var interceptor = new SqlActionInterceptor(
            onNonQueryExecuting: async (command, innerCt) =>
            {
                if (
                    armed
                    && command.CommandText.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"TimeJobs\"", StringComparison.Ordinal)
                    && command.CommandText.Contains("\"AttemptStartedAt\"", StringComparison.Ordinal)
                    && (
                        command.CommandText.Contains("'Queued'", StringComparison.Ordinal)
                        || command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, nameof(JobStatus.Queued)))
                    )
                    && (
                        command.CommandText.Contains("'Cancelled'", StringComparison.Ordinal)
                        || command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, nameof(JobStatus.Cancelled)))
                    )
                    && Interlocked.Exchange(ref moved, 1) == 0
                )
                {
                    await _ExecuteOnSameTransactionAsync(
                        command,
                        $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'InProgress', \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseExpiresAt\" = '2099-01-01 00:00:00.000000+00:00' WHERE \"Id\" = @id;",
                        [("@id", startedBranchId)],
                        innerCt
                    );
                }
            }
        );

        await using var host = await fixture.StartHostAsync(
            "dead-node-cancel-race",
            interceptor: interceptor,
            cancellationToken: ct
        );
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

        armed = true;
        var counts = await persistence.ReleaseDeadNodeTimeJobResourcesAsync(deadOwner, ct);
        armed = false;

        Volatile.Read(ref moved).Should().Be(1);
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
        var mutated = 0;
        var armed = false;
        string? ownerTag = null;

        var interceptor = new SqlActionInterceptor(
            onReaderDisposing: (command) =>
            {
                if (
                    armed
                    && command.CommandText.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"TimeJobs\"", StringComparison.Ordinal)
                    && command.CommandText.Contains("\"UpdatedAt\"", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref mutated, 1) == 0
                )
                {
                    var sql = mutation switch
                    {
                        "cancelled" =>
                            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Cancelled', \"LeaseState\" = {(short)RowLeaseState.Revoked} WHERE \"Id\" = @id;",
                        "in_progress_same_owner" =>
                            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'InProgress', \"LeaseGeneration\" = 5, \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = @owner, \"LeaseExpiresAt\" = '2099-01-01 00:00:00.000000+00:00' WHERE \"Id\" = @id;",
                        "rescheduled_future" =>
                            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = @future WHERE \"Id\" = @id;",
                        _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null),
                    };

                    var future = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    _ExecuteOnSameConnectionSync(
                        command,
                        sql,
                        [
                            ("@id", jobId),
                            ("@owner", ownerTag ?? string.Empty),
                            ("@future", fixture.InstantParameter(future)),
                        ]
                    );
                }
            }
        );

        await using var host = await fixture.StartHostAsync(
            $"imm-time-{mutation}",
            waitForStampOwner: true,
            interceptor: interceptor,
            cancellationToken: ct
        );
        ownerTag = host.OwnerTag;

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

        armed = true;
        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([jobId], ct);
        armed = false;

        Volatile.Read(ref mutated).Should().Be(1);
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
        var hijacked = 0;
        var armed = false;

        var interceptor = new SqlActionInterceptor(
            onReaderExecuting: async (command, innerCt) =>
            {
                if (
                    armed
                    && command.CommandText.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"CronJobOccurrences\"", StringComparison.Ordinal)
                    && command.CommandText.Contains("\"CronJobs\"", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref hijacked, 1) == 0
                )
                {
                    await fixture.ExecuteSqlAsync(
                        $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET \"LeaseGeneration\" = \"LeaseGeneration\" + 1, \"LeaseHolder\" = 'competing-owner@2', \"LeaseExpiresAt\" = '2099-01-01 00:00:00.000000+00:00' WHERE \"Id\" = @id;",
                        innerCt,
                        ("@id", occurrenceId)
                    );
                }
            }
        );

        await using var host = await fixture.StartHostAsync(
            "imm-cron-gen",
            waitForStampOwner: true,
            interceptor: interceptor,
            cancellationToken: ct
        );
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

        armed = true;
        var acquired = await host.Persistence.AcquireImmediateCronOccurrencesAsync([occurrenceId], ct);
        armed = false;

        Volatile.Read(ref hijacked).Should().Be(1);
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
        var mutated = 0;
        var armed = false;
        string? ownerTag = null;

        var interceptor = new SqlActionInterceptor(
            onReaderDisposing: (command) =>
            {
                if (
                    armed
                    && command.CommandText.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"CronJobOccurrences\"", StringComparison.Ordinal)
                    && command.CommandText.Contains("\"UpdatedAt\"", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref mutated, 1) == 0
                )
                {
                    var sql = mutation switch
                    {
                        "skipped" =>
                            $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET \"Status\" = 'Skipped', \"LeaseState\" = {(short)RowLeaseState.Revoked} WHERE \"Id\" = @id;",
                        "in_progress_same_owner" =>
                            $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET \"Status\" = 'InProgress', \"LeaseGeneration\" = 5, \"LeaseState\" = {(short)RowLeaseState.Active}, \"LeaseHolder\" = @owner, \"LeaseExpiresAt\" = '2099-01-01 00:00:00.000000+00:00' WHERE \"Id\" = @id;",
                        _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null),
                    };

                    _ExecuteOnSameConnectionSync(
                        command,
                        sql,
                        [("@id", occurrenceId), ("@owner", ownerTag ?? string.Empty)]
                    );
                }
            }
        );

        await using var host = await fixture.StartHostAsync(
            $"imm-cron-{mutation}",
            waitForStampOwner: true,
            interceptor: interceptor,
            cancellationToken: ct
        );
        ownerTag = host.OwnerTag;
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

        armed = true;
        var acquired = await host.Persistence.AcquireImmediateCronOccurrencesAsync([occurrenceId], ct);
        armed = false;

        Volatile.Read(ref mutated).Should().Be(1);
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
        var armed = false;
        string? signalKeyStateAtLevel3Update = null;

        var interceptor = new SqlActionInterceptor(
            onNonQueryExecuting: async (command, innerCt) =>
            {
                if (
                    armed
                    && command.CommandText.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("\"TimeJobs\"", StringComparison.Ordinal)
                    && (
                        command.CommandText.Contains(JobContract.WorkflowCompletionFunction, StringComparison.Ordinal)
                        || command
                            .Parameters.Cast<DbParameter>()
                            .Any(p => Equals(p.Value, JobContract.WorkflowCompletionFunction))
                    )
                )
                {
                    await using var probe = command.Connection!.CreateCommand();
                    probe.Transaction = command.Transaction;
                    probe.CommandText = "SELECT \"State\" FROM \"JobSignalKeys\" WHERE \"OwnerJobId\" = @waitId;";
                    var parameter = probe.CreateParameter();
                    parameter.ParameterName = "@waitId";
                    parameter.Value = waitId;
                    probe.Parameters.Add(parameter);
                    var raw = await probe.ExecuteScalarAsync(innerCt);
                    signalKeyStateAtLevel3Update = raw is null or DBNull
                        ? null
                        : Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        );

        await using var host = await fixture.StartHostAsync(
            "skip-cascade-lock-order",
            interceptor: interceptor,
            cancellationToken: ct
        );
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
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

        armed = true;
        var skipped = await host.Persistence.FinishInterruptedSkipCascadesAsync(maxBatchSize: 10, ct);
        armed = false;

        skipped.Should().Be(1);
        signalKeyStateAtLevel3Update
            .Should()
            .Be(
                nameof(JobSignalKeyState.Reserved),
                "Level 3 workflow completion update must run before Level 4 signal-key closure"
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
        var insertedCompeting = 0;
        var armed = false;

        var interceptor = new SqlActionInterceptor(onReaderDisposing: command =>
        {
            if (
                armed
                && command.CommandText.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("\"CronJobOccurrences\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"ScheduledAt\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref insertedCompeting, 1) == 0
            )
            {
                _InsertCompetingOccurrenceSync(command, competingId, cronId, firstMissed, competingStatus);
            }
        });

        await using var host = await fixture.StartHostAsync(
            $"recovery-race-{competingStatus}",
            interceptor: interceptor,
            cancellationToken: ct
        );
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

        armed = true;
        var result = await host.Persistence.ApplyCronRecoveryAsync(request, ct);
        armed = false;

        Volatile.Read(ref insertedCompeting).Should().Be(1);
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
        var insertedCompeting = 0;
        var armed = false;

        var interceptor = new SqlActionInterceptor(onReaderDisposing: command =>
        {
            if (
                armed
                && command.CommandText.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("\"CronJobOccurrences\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"ScheduledAt\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref insertedCompeting, 1) == 0
            )
            {
                _InsertCompetingOccurrenceSync(command, competingId, cronId, dueInstant, JobStatus.Idle);
            }
        });

        await using var host = await fixture.StartHostAsync(
            "materialize-race",
            interceptor: interceptor,
            cancellationToken: ct
        );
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

        armed = true;
        var result = await host.Persistence.MaterializeCronScheduleOccurrenceAsync(materialization, ct);
        armed = false;

        Volatile.Read(ref insertedCompeting).Should().Be(1);
        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceExists);
        result.OccurrenceId.Should().Be(competingId);
    }

    private void _InsertCompetingOccurrenceSync(
        DbCommand command,
        Guid occurrenceId,
        Guid cronId,
        DateTimeOffset scheduledAt,
        JobStatus status
    )
    {
        var now = fixture.InstantParameter(scheduledAt);
        var sql = $"""
            INSERT INTO {fixture.QualifiedCronJobOccurrencesTable}
                ("Id", "CronJobId", "Function", "ContractVersion", "Status", "ScheduledAt", "OnNodeDeath", "Disposition", "ElapsedMilliseconds", "RetryCount", "CreatedAt", "UpdatedAt", "ChangedAt", "LeaseGeneration", "LeaseState", "LeaseTakeoverCount")
            VALUES
                (@id, @cronId, 'competing.fn', '1', @status, @scheduledAt, 'Retry', 'Accounted', 0, 0, @now, @now, @now, 0, 0, 0);
            """;

        _ExecuteOnSameConnectionSync(
            command,
            sql,
            [
                ("@id", occurrenceId),
                ("@cronId", cronId),
                ("@status", status.ToString()),
                ("@scheduledAt", fixture.InstantParameter(scheduledAt)),
                ("@now", now),
            ]
        );
    }

    private static async Task _ExecuteOnSameTransactionAsync(
        DbCommand activeCommand,
        string sql,
        (string Name, object Value)[] parameters,
        CancellationToken cancellationToken
    )
    {
        await using var side = activeCommand.Connection!.CreateCommand();
        side.Transaction = activeCommand.Transaction;
#pragma warning disable CA2100 // Test helper executes static SQL with parameterized values.
        side.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            var parameter = side.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            side.Parameters.Add(parameter);
        }

        await side.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void _ExecuteOnSameConnectionSync(
        DbCommand activeCommand,
        string sql,
        (string Name, object Value)[] parameters
    )
    {
        using var side = activeCommand.Connection!.CreateCommand();
        side.Transaction = activeCommand.Transaction;
#pragma warning disable CA2100 // Test helper executes static SQL with parameterized values.
        side.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            var parameter = side.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            side.Parameters.Add(parameter);
        }

        _ = side.ExecuteNonQuery();
    }

    private sealed class SqlActionInterceptor(
        Func<DbCommand, CancellationToken, Task>? onNonQueryExecuting = null,
        Func<DbCommand, CancellationToken, Task>? onReaderExecuting = null,
        Action<DbCommand>? onReaderDisposing = null
    ) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (onNonQueryExecuting is not null)
            {
                await onNonQueryExecuting(command, cancellationToken);
            }

            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (onReaderExecuting is not null)
            {
                await onReaderExecuting(command, cancellationToken);
            }

            return result;
        }

        public override InterceptionResult DataReaderDisposing(
            DbCommand command,
            DataReaderDisposingEventData eventData,
            InterceptionResult result
        )
        {
            onReaderDisposing?.Invoke(command);
            return result;
        }
    }
}
