// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Portable CAS claim abort hygiene across SQLite, PostgreSQL, and SQL Server (<c>UsePortableClaims</c>): cancelling a
/// poll, failing between statements, or disposing a cron wave mid-enumeration leaves no unyielded <c>Queued</c> root or
/// occurrence and no pre-leased <c>Idle</c> descendant under an active lease.
/// </summary>
public abstract class JobsPortableClaimConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task cancelling_another_job_mid_portable_tree_claim_releases_the_tree_so_the_next_poll_runs_it(
        bool cancelAfterFirstDescendantGrant
    )
    {
        var ct = AbortToken;
        var interceptor = new PostSeamReaderGateInterceptor();
        await using var host = await fixture.StartHostAsync(
            "portable-cancel-live",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: false,
            interceptor: interceptor,
            configureJobs: jobs =>
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                }),
            runBackgroundServices: true,
            cancellationToken: ct
        );

        var storeNow = await fixture.ReadStoreUtcNowAsync(ct);
        var unrelated = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = storeNow.AddHours(1),
        };
        await host.TimeJobs.AddAsync(unrelated, ct);

        var grandchild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            RunCondition = RunCondition.OnSuccess,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            RunCondition = RunCondition.OnSuccess,
            Children = [grandchild],
        };
        // Scheduled past the 1-second due slack so TimeJobs.AddAsync leaves the tree to JobsSchedulerBackgroundService's
        // portable claim loop rather than running immediate dispatch on the caller.
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = (await fixture.ReadStoreUtcNowAsync(ct)).AddSeconds(2),
            Children = [child],
        };

        var seamTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cas =
            (EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>)
                host.Services.GetRequiredService<IJobsClaimStrategy<TimeJobEntity, CronJobEntity>>();
        var fired = 0;

        interceptor.TrackRootQuery(() => root.Id);

        cas.OnFrontierBeforeLease = async () =>
        {
            if (Interlocked.Exchange(ref fired, 1) != 0)
            {
                return;
            }

            try
            {
                var claimContext = interceptor.TrackedContext;
                var pollToken = interceptor.TrackedPollToken;
                claimContext.Should().NotBeNull();

                var (rootStatus, rootLease, _, _) = await fixture.ReadTimeJobDetailAsync(root.Id, ct);
                rootStatus.Should().Be((int)JobStatus.Queued);
                rootLease.State.Should().Be(RowLeaseState.Active);

                if (!cancelAfterFirstDescendantGrant)
                {
                    (await host.Scheduler.CancelAsync(unrelated.Id, ct)).Should().BeTrue();
                    await _WaitUntilCancelledAsync(pollToken, ct);
                    seamTriggered.TrySetResult();
                    return;
                }

                interceptor.ArmOnNthReader(
                    targetReaderNumber: 1,
                    async (_, readerCt) =>
                    {
                        try
                        {
                            var (childStatus, childLease, _, _) = await fixture.ReadTimeJobDetailAsync(child.Id, ct);
                            childStatus.Should().Be((int)JobStatus.Idle);
                            childLease.State.Should().Be(RowLeaseState.Active);

                            (await host.Scheduler.CancelAsync(unrelated.Id, ct)).Should().BeTrue();
                            await _WaitUntilCancelledAsync(readerCt, ct);
                            seamTriggered.TrySetResult();
                        }
                        catch (Exception ex)
                        {
                            seamTriggered.TrySetException(ex);
                            throw;
                        }
                    },
                    scopedContext: claimContext
                );
            }
            catch (Exception ex)
            {
                seamTriggered.TrySetException(ex);
                throw;
            }
        };

        await host.TimeJobs.AddAsync(root, ct);
        await seamTriggered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // LeaseDuration is 5 minutes, so prompt completion proves the aborted claim released both root and child leases.
        foreach (var id in new[] { root.Id, child.Id, grandchild.Id })
        {
            var settled = await JobsScenarioReads.WaitForTerminalAsync(
                host.Persistence,
                id,
                TimeSpan.FromSeconds(10),
                ct
            );
            settled.Status.Should().BeOneOf(JobsScenarioReads.Success);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public virtual async Task aborted_portable_time_job_claim_releases_root_and_leased_idle_descendants(
        bool cancelInsteadOfFault,
        bool timedOutSweep
    )
    {
        var ct = AbortToken;
        var interceptor = new PostSeamReaderGateInterceptor();
        await using var host = await fixture.StartHostAsync(
            "portable-tree-abort",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: false,
            interceptor: interceptor,
            cancellationToken: ct
        );

        var grandchild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            RunCondition = RunCondition.OnSuccess,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            RunCondition = RunCondition.OnSuccess,
            Children = [grandchild],
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = timedOutSweep ? FixedInstants.LongPast : FixedInstants.FarFuture,
            Children = [child],
        };
        await host.Persistence.AddTimeJobsAsync([root], ct);

        TimeJobEntity[] candidates = [];
        if (!timedOutSweep)
        {
            candidates = await _PeekRootAsync(host, root.Id, ct);
        }

        using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cas =
            (EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>)
                host.Services.GetRequiredService<IJobsClaimStrategy<TimeJobEntity, CronJobEntity>>();
        var committedObserved = false;

        // After OnFrontierBeforeLease: depth-1 grant commits child, reader 1 discovers grandchild, depth-2 grant commits
        // grandchild, reader 2 discovers depth-3 (empty), and reader 3 reloads root.UpdatedAt.
        cas.OnFrontierBeforeLease = () =>
        {
            interceptor.ArmOnNthReader(targetReaderNumber: 3, async (_, _) =>
            {
                var (rootStatus, rootLease, _, _) = await fixture.ReadTimeJobDetailAsync(root.Id, ct);
                var (childStatus, childLease, _, _) = await fixture.ReadTimeJobDetailAsync(child.Id, ct);
                var (grandStatus, grandLease, _, _) = await fixture.ReadTimeJobDetailAsync(grandchild.Id, ct);

                rootStatus.Should().Be((int)JobStatus.Queued);
                rootLease.State.Should().Be(RowLeaseState.Active);
                childStatus.Should().Be((int)JobStatus.Idle);
                childLease.State.Should().Be(RowLeaseState.Active);
                grandStatus.Should().Be((int)JobStatus.Idle);
                grandLease.State.Should().Be(RowLeaseState.Active);
                committedObserved = true;

                if (cancelInsteadOfFault)
                {
                    await claimCts.CancelAsync();
                    claimCts.Token.ThrowIfCancellationRequested();
                }

                throw new InvalidOperationException("simulated post-grant time-job failure");
            });
            return Task.CompletedTask;
        };

        var act = async () =>
        {
            if (timedOutSweep)
            {
                return await host.Persistence.QueueTimedOutTimeJobsAsync(claimCts.Token).ToArrayAsync(claimCts.Token);
            }

            return await host.Persistence.QueueTimeJobsAsync(candidates, claimCts.Token).ToArrayAsync(claimCts.Token);
        };

        if (cancelInsteadOfFault)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("simulated post-grant time-job failure");
        }

        committedObserved.Should().BeTrue();
        cas.OnFrontierBeforeLease = null;

        foreach (var id in new[] { root.Id, child.Id, grandchild.Id })
        {
            var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
            status.Should().Be((int)JobStatus.Idle);
            lease.State.Should().Be(RowLeaseState.Released);
            JobsCoordinationFixtureExtensions.ActiveHolder(lease).Should().BeNull();
        }

        var reclaimed = timedOutSweep
            ? await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)
            : await host.Persistence.QueueTimeJobsAsync(await _PeekRootAsync(host, root.Id, ct), ct).ToArrayAsync(ct);

        var claimedRoot = reclaimed.Should().ContainSingle(x => x.Id == root.Id).Subject;
        claimedRoot
            .Children.Should()
            .ContainSingle(x => x.Id == child.Id)
            .Which.Children.Should()
            .ContainSingle(x => x.Id == grandchild.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task aborted_portable_timed_out_cron_claim_releases_the_occurrence(bool cancelInsteadOfFault)
    {
        var ct = AbortToken;
        var interceptor = new PostSeamReaderGateInterceptor();
        await using var host = await fixture.StartHostAsync(
            "portable-timedout-cron-abort",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: false,
            interceptor: interceptor,
            cancellationToken: ct
        );

        var cronId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "portable.cron.fallback", "* * * * *", NodeDeathPolicy.Retry, ct);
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

        using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var committedObserved = false;

        // Reader 1 is the overdue cron peek; GrantAsync then commits the occurrence's lease as raw SQL, and reader 2
        // reloads UpdatedAt via EF Core before yielding.
        interceptor.ArmOnNthReader(targetReaderNumber: 2, async (_, _) =>
        {
            var (status, activeHolder) = await fixture.ReadCronOccurrenceAsync(occurrenceId, ct);
            status.Should().Be((int)JobStatus.Queued);
            activeHolder.Should().Be(host.OwnerTag);
            committedObserved = true;

            if (cancelInsteadOfFault)
            {
                await claimCts.CancelAsync();
                claimCts.Token.ThrowIfCancellationRequested();
            }

            throw new InvalidOperationException("simulated post-grant timed-out cron failure");
        });

        var act = async () =>
            await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(claimCts.Token).ToArrayAsync(claimCts.Token);

        if (cancelInsteadOfFault)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("simulated post-grant timed-out cron failure");
        }

        committedObserved.Should().BeTrue();

        var (afterStatus, afterHolder) = await fixture.ReadCronOccurrenceAsync(occurrenceId, ct);
        var afterLease = await fixture.ReadCronOccurrenceClaimAsync(occurrenceId, ct);
        afterStatus.Should().Be((int)JobStatus.Idle);
        afterHolder.Should().BeNull();
        afterLease.State.Should().Be(RowLeaseState.Released);

        var reclaimed = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        reclaimed.Should().ContainSingle().Which.Id.Should().Be(occurrenceId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task aborted_portable_scheduled_cron_wave_during_reload_releases_every_granted_occurrence(
        bool cancelInsteadOfFault
    )
    {
        var ct = AbortToken;
        var interceptor = new PostWaveCommitReaderInterceptor();
        await using var host = await fixture.StartHostAsync(
            "portable-cron-wave-reload",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: false,
            interceptor: interceptor,
            cancellationToken: ct
        );

        var scheduledAt = (await fixture.ReadStoreUtcNowAsync(ct)).AddSeconds(-2);
        var (cron1, cron2, cron3, existingOccId) = await _SeedThreeCronWaveDefinitionsAsync(scheduledAt, ct);

        using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Guid[] committedWaveIds = [];

        interceptor.ArmAfterNextCommit(async () =>
        {
            var allOccurrences = await host.Persistence.GetAllCronJobOccurrencesAsync(predicate: null, ct);
            committedWaveIds = [.. allOccurrences.Select(x => x.Id)];
            committedWaveIds.Should().HaveCount(3);
            committedWaveIds.Should().Contain(existingOccId);

            foreach (var occId in committedWaveIds)
            {
                var (status, activeHolder) = await fixture.ReadCronOccurrenceAsync(occId, ct);
                status.Should().Be((int)JobStatus.Queued);
                activeHolder.Should().Be(host.OwnerTag);
            }

            if (cancelInsteadOfFault)
            {
                await claimCts.CancelAsync();
                claimCts.Token.ThrowIfCancellationRequested();
            }

            throw new InvalidOperationException("simulated cron wave reload failure");
        });

        JobManagerDispatchContext[] items =
        [
            new(cron1) { FunctionName = "wave.cron.1", Expression = "* * * * *" },
            new(cron2)
            {
                FunctionName = "wave.cron.2",
                Expression = "* * * * *",
                NextCronOccurrence = new NextCronOccurrence(existingOccId, FixedInstants.LongPast),
            },
            new(cron3) { FunctionName = "wave.cron.3", Expression = "* * * * *" },
        ];

        var act = async () =>
            await host
                .Persistence.QueueCronJobOccurrencesAsync((scheduledAt, items), claimCts.Token)
                .ToArrayAsync(claimCts.Token);

        if (cancelInsteadOfFault)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("simulated cron wave reload failure");
        }

        committedWaveIds.Should().HaveCount(3);

        foreach (var occId in committedWaveIds)
        {
            var (status, activeHolder) = await fixture.ReadCronOccurrenceAsync(occId, ct);
            var lease = await fixture.ReadCronOccurrenceClaimAsync(occId, ct);
            status.Should().Be((int)JobStatus.Idle);
            activeHolder.Should().BeNull();
            lease.State.Should().Be(RowLeaseState.Released);
        }

        var reclaimed = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        reclaimed.Select(x => x.Id).Should().BeEquivalentTo(committedWaveIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task disposing_portable_scheduled_cron_wave_mid_enumeration_keeps_yielded_and_releases_remainder(
        bool cancelBeforeSecondMoveNext
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "portable-cron-wave-dispose",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: false,
            cancellationToken: ct
        );

        var scheduledAt = (await fixture.ReadStoreUtcNowAsync(ct)).AddSeconds(-2);
        var (cron1, cron2, cron3, existingOccId) = await _SeedThreeCronWaveDefinitionsAsync(scheduledAt, ct);

        JobManagerDispatchContext[] items =
        [
            new(cron1) { FunctionName = "wave.cron.1", Expression = "* * * * *" },
            new(cron2)
            {
                FunctionName = "wave.cron.2",
                Expression = "* * * * *",
                NextCronOccurrence = new NextCronOccurrence(existingOccId, FixedInstants.LongPast),
            },
            new(cron3) { FunctionName = "wave.cron.3", Expression = "* * * * *" },
        ];

        using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CronJobOccurrenceEntity<CronJobEntity>? firstYielded = null;

        await using (
            var enumerator = host
                .Persistence.QueueCronJobOccurrencesAsync((scheduledAt, items), claimCts.Token)
                .GetAsyncEnumerator(claimCts.Token)
        )
        {
            (await enumerator.MoveNextAsync()).Should().BeTrue();
            firstYielded = enumerator.Current;

            if (cancelBeforeSecondMoveNext)
            {
                await claimCts.CancelAsync();
                var next = async () => await enumerator.MoveNextAsync();
                await next.Should().ThrowAsync<OperationCanceledException>();
            }
        }

        firstYielded.Should().NotBeNull();
        var allOccurrences = await host.Persistence.GetAllCronJobOccurrencesAsync(predicate: null, ct);
        allOccurrences.Should().HaveCount(3);

        var (keptStatus, keptHolder) = await fixture.ReadCronOccurrenceAsync(firstYielded!.Id, ct);
        var keptLease = await fixture.ReadCronOccurrenceClaimAsync(firstYielded.Id, ct);
        keptStatus.Should().Be((int)JobStatus.Queued);
        keptHolder.Should().Be(host.OwnerTag);
        keptLease.State.Should().Be(RowLeaseState.Active);
        keptLease.Generation.Should().Be(firstYielded.Lease.Generation);

        var unyieldedIds = allOccurrences.Select(x => x.Id).Where(id => id != firstYielded.Id).ToArray();
        unyieldedIds.Should().HaveCount(2);

        foreach (var occId in unyieldedIds)
        {
            var (status, activeHolder) = await fixture.ReadCronOccurrenceAsync(occId, ct);
            var lease = await fixture.ReadCronOccurrenceClaimAsync(occId, ct);
            status.Should().Be((int)JobStatus.Idle);
            activeHolder.Should().BeNull();
            lease.State.Should().Be(RowLeaseState.Released);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public virtual async Task aborted_portable_claim_of_cancel_requested_workflow_or_fan_out_root_expires_lease_without_reclaim_and_sweep_cancels_it(
        int rootShape
    )
    {
        var ct = AbortToken;
        var interceptor = new PostSeamReaderGateInterceptor();
        await using var host = await fixture.StartHostAsync(
            "portable-cancel-root-expire",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: false,
            interceptor: interceptor,
            cancellationToken: ct
        );

        var storeNow = await fixture.ReadStoreUtcNowAsync(ct);
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            RunCondition = RunCondition.OnSuccess,
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            ScheduledAt = FixedInstants.LongPast,
            Children = [child],
        };

        if (rootShape == 0)
        {
            root.WorkflowId = root.Id;
            child.WorkflowId = root.Id;
            var completion = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = root.Id,
                Function = JobContract.WorkflowCompletionFunction,
                ScheduledAt = FixedInstants.FarFuture,
            };
            await host.Persistence.AddWorkflowAsync(
                new JobWorkflowInstanceEntity
                {
                    Id = root.Id,
                    Name = "portable-cancel-expire-wf",
                    RootFunction = root.Function,
                    Status = JobWorkflowStatus.Running,
                    Revision = 1,
                    CreatedAt = storeNow,
                    ChangedAt = storeNow,
                },
                root,
                completion,
                staticCompensations: [],
                deadlineDuration: null,
                seeder: null,
                ct
            );
        }
        else if (rootShape == 1)
        {
            var join = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                JoinPolicy = JoinPolicy.AllSucceeded,
                RunCondition = RunCondition.OnSuccess,
                ScheduledAt = FixedInstants.FarFuture,
            };
            root.JoinId = join.Id;
            root.RunCondition = RunCondition.OnSuccess;
            var fanOut = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                Status = JobStatus.Succeeded,
                ScheduledAt = storeNow.AddMinutes(-5),
                ExecutedAt = storeNow.AddMinutes(-5),
                Children = [root, join],
            };
            await host.Persistence.AddTimeJobsAsync([fanOut], ct);
        }
        else
        {
            root.JoinPolicy = JoinPolicy.AllSucceeded;
            root.RunCondition = RunCondition.OnSuccess;
            var completedBranch = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                JoinId = root.Id,
                RunCondition = RunCondition.OnSuccess,
                Status = JobStatus.Succeeded,
                ScheduledAt = storeNow.AddMinutes(-5),
                ExecutedAt = storeNow.AddMinutes(-5),
            };
            var fanOut = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                Status = JobStatus.Succeeded,
                ScheduledAt = storeNow.AddMinutes(-6),
                ExecutedAt = storeNow.AddMinutes(-6),
                Children = [completedBranch, root],
            };
            await host.Persistence.AddTimeJobsAsync([fanOut], ct);
        }

        interceptor.TrackRootQuery(() => root.Id);
        var cas =
            (EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>)
                host.Services.GetRequiredService<IJobsClaimStrategy<TimeJobEntity, CronJobEntity>>();
        var cancelRecorded = false;

        // Depth-1 grant commits child, reader 1 discovers depth-2 (empty), and reader 2 reloads root.UpdatedAt.
        cas.OnFrontierBeforeLease = () =>
        {
            var claimContext = interceptor.TrackedContext;
            claimContext.Should().NotBeNull();
            interceptor.ArmOnNthReader(
                targetReaderNumber: 2,
                async (_, _) =>
                {
                    var (rootStatus, rootLease, _, _) = await fixture.ReadTimeJobDetailAsync(root.Id, ct);
                    var (childStatus, childLease, _, _) = await fixture.ReadTimeJobDetailAsync(child.Id, ct);
                    rootStatus.Should().Be((int)JobStatus.Queued);
                    rootLease.State.Should().Be(RowLeaseState.Active);
                    childStatus.Should().Be((int)JobStatus.Idle);
                    childLease.State.Should().Be(RowLeaseState.Active);

                    (await host.Persistence.RequestTimeJobCancellationAsync(root.Id, ct)).Should().BeTrue();
                    cancelRecorded = true;
                    throw new InvalidOperationException("simulated post-cancel portable-claim failure");
                },
                scopedContext: claimContext
            );
            return Task.CompletedTask;
        };

        var act = async () => await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("simulated post-cancel portable-claim failure");

        cancelRecorded.Should().BeTrue();
        cas.OnFrontierBeforeLease = null;

        var (afterRootStatus, afterRootLease, _, _) = await fixture.ReadTimeJobDetailAsync(root.Id, ct);
        var (afterChildStatus, afterChildLease, _, _) = await fixture.ReadTimeJobDetailAsync(child.Id, ct);
        afterRootStatus.Should().Be((int)JobStatus.Queued);
        afterRootLease.State.Should().Be(RowLeaseState.Active);
        afterRootLease.ExpiresAt.Should().Be(DateTimeOffset.UnixEpoch);
        afterChildStatus.Should().Be((int)JobStatus.Idle);
        afterChildLease.State.Should().Be(RowLeaseState.Released);
        JobsCoordinationFixtureExtensions.ActiveHolder(afterChildLease).Should().BeNull();

        // Neither the overdue sweep nor the main peek/claim may re-claim the cancel-requested root after its lease expired.
        (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .NotContain(x => x.Id == root.Id);
        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;",
            ct,
            ("@id", root.Id)
        );
        var peeked = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        peeked.Should().NotContain(x => x.Id == root.Id);
        var rootSnapshot = (await host.Persistence.GetTimeJobByIdAsync(root.Id, ct))!;
        (await host.Persistence.QueueTimeJobsAsync([rootSnapshot], ct).ToArrayAsync(ct)).Should().BeEmpty();

        var swept = await host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        swept.Cancelled.Should().BeGreaterThanOrEqualTo(1);

        var (settledRootStatus, _, _, _) = await fixture.ReadTimeJobDetailAsync(root.Id, ct);
        settledRootStatus.Should().Be((int)JobStatus.Cancelled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task native_claim_does_not_reclaim_expired_queued_cancel_requested_fan_out_branch_or_join_and_sweep_cancels_it(
        bool targetJoin
    )
    {
        var ct = AbortToken;
        await using var hostA = await fixture.StartHostAsync(
            "native-cancel-guard-a",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: true,
            cancellationToken: ct
        );
        await using var hostB = await fixture.StartHostAsync(
            "native-cancel-guard-b",
            waitForStampOwner: true,
            leaseDuration: TimeSpan.FromMinutes(5),
            useNativeClaims: true,
            cancellationToken: ct
        );

        var storeNow = await fixture.ReadStoreUtcNowAsync(ct);
        var joinId = Guid.NewGuid();
        var branch = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            JoinId = joinId,
            RunCondition = RunCondition.OnSuccess,
            Status = targetJoin ? JobStatus.Succeeded : JobStatus.Idle,
            ScheduledAt = targetJoin ? storeNow.AddMinutes(-5) : FixedInstants.LongPast,
            ExecutedAt = targetJoin ? storeNow.AddMinutes(-5) : null,
        };
        var join = new TimeJobEntity
        {
            Id = joinId,
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            JoinPolicy = JoinPolicy.AllSucceeded,
            RunCondition = RunCondition.OnSuccess,
            ScheduledAt = targetJoin ? FixedInstants.LongPast : FixedInstants.FarFuture,
        };
        var fanOut = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Status = JobStatus.Succeeded,
            ScheduledAt = storeNow.AddMinutes(-6),
            ExecutedAt = storeNow.AddMinutes(-6),
            Children = [branch, join],
        };
        await hostA.Persistence.AddTimeJobsAsync([fanOut], ct);

        var targetId = targetJoin ? join.Id : branch.Id;
        var initialClaim = await hostA.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        initialClaim.Select(x => x.Id).Should().Equal(targetId);

        (await hostA.Persistence.RequestTimeJobCancellationAsync(targetId, ct)).Should().BeTrue();
        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = {fixture.UtcNowOffsetSqlExpression(-60)} WHERE \"Id\" = @id;",
            ct,
            ("@id", targetId)
        );

        // Overdue fallback sweep, scheduled peek, direct claim, and immediate acquire under native claims must all refuse.
        (await hostB.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .NotContain(x => x.Id == targetId);

        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;",
            ct,
            ("@id", targetId)
        );
        (await hostB.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs.Should().NotContain(x => x.Id == targetId);

        var snapshot = (await hostB.Persistence.GetTimeJobByIdAsync(targetId, ct))!;
        (await hostB.Persistence.QueueTimeJobsAsync([snapshot], ct).ToArrayAsync(ct)).Should().BeEmpty();
        (await hostB.Persistence.AcquireImmediateTimeJobsAsync([targetId], ct)).Should().BeEmpty();

        var swept = await hostB.Persistence.ReclaimStalledTimeJobsAsync(ct);
        swept.Cancelled.Should().BeGreaterThanOrEqualTo(1);

        var (settledStatus, _, _, _) = await fixture.ReadTimeJobDetailAsync(targetId, ct);
        settledStatus.Should().Be((int)JobStatus.Cancelled);
    }

    private async Task<(
        Guid Cron1,
        Guid Cron2,
        Guid Cron3,
        Guid ExistingOccurrenceId
    )> _SeedThreeCronWaveDefinitionsAsync(DateTimeOffset scheduledAt, CancellationToken ct)
    {
        var cron1 = Guid.NewGuid();
        var cron2 = Guid.NewGuid();
        var cron3 = Guid.NewGuid();
        var existingOccId = Guid.NewGuid();

        await fixture.SeedCronJobAsync(cron1, "wave.cron.1", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(cron2, "wave.cron.2", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronJobAsync(cron3, "wave.cron.3", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            existingOccId,
            cron2,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            scheduledAt,
            ct
        );

        return (cron1, cron2, cron3, existingOccId);
    }

    private async Task<TimeJobEntity[]> _PeekRootAsync(StartedJobsHost host, Guid rootId, CancellationToken ct)
    {
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(30)} WHERE \"Id\" = @id;",
                ct,
                ("@id", rootId)
            )
        )
            .Should()
            .Be(1);

        var candidates = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        candidates.Should().Contain(x => x.Id == rootId);

        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-10)} WHERE \"Id\" = @id;",
            ct,
            ("@id", rootId)
        );

        return candidates;
    }

    private static async Task _WaitUntilCancelledAsync(CancellationToken pollToken, CancellationToken abortToken)
    {
        pollToken.CanBeCanceled.Should().BeTrue();
        if (pollToken.IsCancellationRequested)
        {
            return;
        }

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = pollToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            cancelled
        );
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), abortToken);
    }

    private sealed class PostSeamReaderGateInterceptor : DbCommandInterceptor
    {
        private Func<DbCommand, CancellationToken, Task>? _callback;
        private DbContext? _scopedContext;
        private Func<Guid>? _trackedRootId;
        private int _targetReaderNumber;
        private int _seenReaders;

        public DbContext? TrackedContext { get; private set; }

        public CancellationToken TrackedPollToken { get; private set; }

        public void TrackRootQuery(Func<Guid> rootId)
        {
            TrackedContext = null;
            TrackedPollToken = CancellationToken.None;
            _trackedRootId = rootId;
        }

        public void ArmOnNthReader(
            int targetReaderNumber,
            Func<DbCommand, CancellationToken, Task> callback,
            DbContext? scopedContext = null
        )
        {
            Volatile.Write(ref _seenReaders, 0);
            Volatile.Write(ref _targetReaderNumber, targetReaderNumber);
            Volatile.Write(ref _scopedContext, scopedContext);
            Volatile.Write(ref _callback, callback);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                _trackedRootId is { } getRootId
                && getRootId() is var rootId
                && rootId != Guid.Empty
                && _HasGuidParameter(command, rootId)
            )
            {
                TrackedContext = eventData.Context;
                if (cancellationToken.CanBeCanceled)
                {
                    TrackedPollToken = cancellationToken;
                }
            }

            var cb = Volatile.Read(ref _callback);
            if (cb is not null)
            {
                var scoped = Volatile.Read(ref _scopedContext);
                if (scoped is null || ReferenceEquals(eventData.Context, scoped))
                {
                    var count = Interlocked.Increment(ref _seenReaders);
                    if (count == Volatile.Read(ref _targetReaderNumber))
                    {
                        if (Interlocked.CompareExchange(ref _callback, null, cb) == cb)
                        {
                            await cb(command, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }

            return result;
        }

        private static bool _HasGuidParameter(DbCommand command, Guid target)
        {
            foreach (DbParameter parameter in command.Parameters)
            {
                if (parameter.Value is Guid guid && guid == target)
                {
                    return true;
                }

                if (parameter.Value is string text && Guid.TryParse(text, out var parsed) && parsed == target)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class PostWaveCommitReaderInterceptor : IDbCommandInterceptor, IDbTransactionInterceptor
    {
        private Func<Task>? _pendingOnReader;
        private Func<Task>? _onReaderAfterCommit;

        public void ArmAfterNextCommit(Func<Task> onFirstReaderAfterCommit)
        {
            Volatile.Write(ref _onReaderAfterCommit, null);
            Volatile.Write(ref _pendingOnReader, onFirstReaderAfterCommit);
        }

        public Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            var pending = Interlocked.Exchange(ref _pendingOnReader, null);
            if (pending is not null)
            {
                Volatile.Write(ref _onReaderAfterCommit, pending);
            }

            return Task.CompletedTask;
        }

        public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            var cb = Interlocked.Exchange(ref _onReaderAfterCommit, null);
            if (cb is not null)
            {
                await cb().ConfigureAwait(false);
            }

            return result;
        }
    }
}
