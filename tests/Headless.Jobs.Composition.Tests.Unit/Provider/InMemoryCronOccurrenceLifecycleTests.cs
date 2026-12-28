// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

public sealed class InMemoryCronOccurrenceLifecycleTests : TestBase
{
    private const string _NodeA = "node-a";
    private const string _NodeB = "node-b";
    private static readonly DateTimeOffset _Now = new(2026, 8, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task reseeding_with_a_new_registered_version_preserves_the_stored_payload_contract(
        bool changeExpression
    )
    {
        using var fixture = new Fixture();
        var provider = fixture.Provider;
        var seed = _CronSeed("seeded.contract", "* * * * *", "1");
        await provider.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, [seed], AbortToken);
        var definitionId = (await provider.GetAllCronJobExpressionsAsync(AbortToken)).Single().Id;
        var definition = (await provider.GetCronJobByIdAsync(definitionId, AbortToken))!;
        definition.Request = [1, 2, 3];
        await provider.UpdateCronJobsAsync([definition], AbortToken);

        var upgradedSeed = seed with
        {
            ContractVersion = "2",
            Expression = changeExpression ? "*/2 * * * *" : seed.Expression,
        };
        await provider.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [upgradedSeed, _CronSeed("new.contract", upgradedSeed.Expression, "2")],
            AbortToken
        );

        var stored = (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!;
        stored.Function.Should().Be(seed.Function);
        stored.ContractVersion.Should().Be("1");
        stored.Request.Should().Equal(1, 2, 3);
        stored.Expression.Should().Be(upgradedSeed.Expression);
        (await provider.GetAllCronJobExpressionsAsync(AbortToken))
            .Single(x => string.Equals(x.Function, "new.contract", StringComparison.Ordinal))
            .ContractVersion.Should()
            .Be("2");

        var occurrence = fixture.Occurrence(stored, JobStatus.Idle);
        await provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
        occurrence.Function.Should().Be(seed.Function);
        occurrence.ContractVersion.Should().Be("1");
        (await provider.GetCronJobOccurrenceRequestAsync(occurrence.Id, AbortToken)).Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("replacement-lineage")]
    public async Task ordinary_job_edits_preserve_captured_lineage(string? incomingLineage)
    {
        using var fixture = new Fixture();
        var provider = fixture.Provider;
        var timeJob = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "causal.time",
            CorrelationId = "root",
            CausationId = "parent",
            TenantId = "tenant",
        };
        await provider.AddTimeJobsAsync([timeJob], AbortToken);
        await provider.UpdateTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = timeJob.Id,
                    Function = timeJob.Function,
                    Description = "Edited in dashboard",
                    Retries = 4,
                    CorrelationId = incomingLineage,
                    CausationId = incomingLineage,
                },
            ],
            AbortToken
        );
        var storedTime = (await provider.GetTimeJobByIdAsync(timeJob.Id, AbortToken))!;
        storedTime.Description.Should().Be("Edited in dashboard");
        storedTime.Retries.Should().Be(4);
        storedTime.CorrelationId.Should().Be("root");
        storedTime.CausationId.Should().Be("parent");
        storedTime.TenantId.Should().Be("tenant");

        var definition = fixture.CronJob(isPaused: false);
        definition.CorrelationId = "root";
        definition.CausationId = "parent";
        await provider.InsertCronJobsAsync([definition], AbortToken);
        foreach (var atomic in new[] { false, true })
        {
            var edit = new CronJobEntity
            {
                Id = definition.Id,
                Function = definition.Function,
                Expression = definition.Expression,
                Description = atomic ? "Atomic dashboard edit" : "Generic dashboard edit",
                Retries = atomic ? 5 : 4,
                CorrelationId = incomingLineage,
                CausationId = incomingLineage,
            };
            if (atomic)
            {
                var result = await provider.UpdateCronJobsAtomicallyAsync(
                    [new(edit, definition.ScheduleRevision, null)],
                    _Now,
                    AbortToken
                );
                result.Should().ContainSingle();
                result![0].CorrelationId.Should().Be("root");
                result[0].CausationId.Should().Be("parent");
            }
            else
            {
                (await provider.UpdateCronJobsAsync([edit], AbortToken)).Should().Be(1);
            }

            var storedCron = (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!;
            storedCron.Description.Should().Be(edit.Description);
            storedCron.Retries.Should().Be(edit.Retries);
            storedCron.CorrelationId.Should().Be("root");
            storedCron.CausationId.Should().Be("parent");
            var occurrence = fixture.Occurrence(storedCron, JobStatus.Idle);
            occurrence.ScheduledAt = _Now.AddMinutes(atomic ? 2 : 1);
            await provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
            occurrence.CorrelationId.Should().Be("root");
            occurrence.CausationId.Should().Be("parent");
        }
    }

    [Fact]
    public async Task materialization_owns_bytes_and_ignores_a_stale_caller_tuple()
    {
        using var fixture = new Fixture();
        var definition = fixture.CronJob(isPaused: false);
        definition.Request = [1, 2, 3];
        await fixture.Provider.InsertCronJobsAsync([definition], AbortToken);
        var occurrence = fixture.Occurrence(definition, JobStatus.Idle);
        occurrence.Function = "stale";
        occurrence.ContractVersion = "old";
        occurrence.Request = [9];
        await fixture.Provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
        occurrence.Function.Should().Be(definition.Function);
        occurrence.ContractVersion.Should().Be("1");
        occurrence.Request.Should().Equal(1, 2, 3);

        definition.Request[0] = 8;
        occurrence.Request![1] = 8;
        var loaded = (
            await fixture.Provider.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, AbortToken)
        ).Single();
        loaded.Request![2] = 8;
        var request = await fixture.Provider.GetCronJobOccurrenceRequestAsync(occurrence.Id, AbortToken);
        request.Should().Equal(1, 2, 3);
        request[0] = 9;
        (await fixture.Provider.GetCronJobOccurrenceRequestAsync(occurrence.Id, AbortToken)).Should().Equal(1, 2, 3);

        definition.ContractVersion = "2";
        await fixture.Provider.UpdateCronJobsAsync([definition], AbortToken);
        var pending = (
            await fixture.Provider.AcquireImmediateCronOccurrencesAsync([occurrence.Id], AbortToken)
        ).Single();
        var registry = JobFunctionRegistryBuilder.Build(
            [],
            [],
            [
                new KeyValuePair<string, JobFunctionDescriptor>(
                    definition.Function,
                    new(definition.Function, null, "", JobPriority.Normal, 0, "2")
                ),
            ]
        );
        var execution = new JobExecutionState
        {
            FunctionName = pending.Function,
            ContractVersion = pending.ContractVersion,
        };
        JobsExecutionContext.CacheFunctionReferences(execution, registry);
        execution.CachedDelegate.Should().BeNull();
        execution
            .ContractVersionError.Should()
            .Contain("version '1'")
            .And.Contain("registers '2'")
            .And.Contain("not deserialized");
    }

    [Fact]
    public async Task should_claim_only_eligible_occurrences_and_honor_cancellation_when_acquiring_immediately()
    {
        using var fixture = new Fixture();
        var active = fixture.CronJob(isPaused: false);
        var paused = fixture.CronJob(isPaused: true);
        await fixture.Provider.InsertCronJobsAsync([active, paused], AbortToken);

        var eligible = fixture.Occurrence(active, JobStatus.Idle);
        var pausedOccurrence = fixture.Occurrence(paused, JobStatus.Idle);
        var liveForeignClaim = fixture.Occurrence(
            active,
            JobStatus.Queued,
            ownerId: _NodeB,
            lockedUntil: _Now.AddMinutes(1)
        );
        var terminal = fixture.Occurrence(active, JobStatus.Succeeded);
        await fixture.Provider.InsertCronJobOccurrencesAsync(
            [eligible, pausedOccurrence, liveForeignClaim, terminal],
            AbortToken
        );

        var acquired = await fixture.Provider.AcquireImmediateCronOccurrencesAsync(
            [eligible.Id, pausedOccurrence.Id, liveForeignClaim.Id, terminal.Id, Guid.NewGuid()],
            AbortToken
        );

        var claimed = acquired.Should().ContainSingle().Subject;
        claimed.Id.Should().Be(eligible.Id);
        claimed.Status.Should().Be(JobStatus.InProgress);
        claimed.Lease.Holder.Should().Be(_NodeA);
        claimed.Lease.ExpiresAt.Should().Be(_Now.Add(_Lease));
        claimed.CronJob.Should().NotBeNull().And.Match<CronJobEntity>(job => job.Id == active.Id);

        (await fixture.Provider.AcquireImmediateCronOccurrencesAsync([eligible.Id], AbortToken)).Should().BeEmpty();

        var cancelled = async () =>
            await fixture.Provider.AcquireImmediateCronOccurrencesAsync(
                [pausedOccurrence.Id],
                new CancellationToken(canceled: true)
            );
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_apply_each_death_policy_when_an_in_progress_lease_has_lapsed()
    {
        using var fixture = new Fixture();
        var cron = fixture.CronJob(isPaused: false);
        await fixture.Provider.InsertCronJobsAsync([cron], AbortToken);

        var lapsed = _Now.AddSeconds(-1);
        var queued = fixture.Occurrence(cron, JobStatus.Queued, ownerId: _NodeA, retryCount: 2);
        var retry = fixture.Occurrence(
            cron,
            JobStatus.InProgress,
            NodeDeathPolicy.Retry,
            _NodeA,
            lapsed,
            retryCount: 2
        );
        var markFailed = fixture.Occurrence(cron, JobStatus.InProgress, NodeDeathPolicy.MarkFailed, _NodeA, lapsed);
        var skip = fixture.Occurrence(cron, JobStatus.InProgress, NodeDeathPolicy.Skip, _NodeA, lapsed);
        var healthy = fixture.Occurrence(cron, JobStatus.InProgress, NodeDeathPolicy.Retry, _NodeA, _Now.AddMinutes(1));
        var otherOwner = fixture.Occurrence(cron, JobStatus.Idle, ownerId: _NodeB);
        await fixture.Provider.InsertCronJobOccurrencesAsync(
            [queued, retry, markFailed, skip, healthy, otherOwner],
            AbortToken
        );

        var affected = await fixture.Provider.ReleaseDeadNodeOccurrenceResourcesAsync(_NodeA, AbortToken);

        affected
            .Should()
            .Be(
                new JobReclaimCounts
                {
                    Released = 2,
                    MarkedFailed = 1,
                    Skipped = 1,
                }
            );
        var stored = (await fixture.Provider.GetAllCronJobOccurrencesAsync(predicate: null, AbortToken)).ToDictionary(
            x => x.Id
        );

        stored[queued.Id].Status.Should().Be(JobStatus.Idle);
        stored[queued.Id].Lease.State.Should().NotBe(RowLeaseState.Active);
        stored[queued.Id].RetryCount.Should().Be(2);

        stored[retry.Id].Status.Should().Be(JobStatus.Idle);
        stored[retry.Id].Lease.State.Should().NotBe(RowLeaseState.Active);
        stored[retry.Id].RetryCount.Should().Be(3);

        stored[markFailed.Id].Status.Should().Be(JobStatus.Failed);
        stored[markFailed.Id].Lease.State.Should().NotBe(RowLeaseState.Active);
        stored[markFailed.Id].ExceptionMessage.Should().Be("Node is not alive!");
        stored[markFailed.Id].ExecutedAt.Should().Be(_Now);

        stored[skip.Id].Status.Should().Be(JobStatus.Skipped);
        stored[skip.Id].Lease.State.Should().NotBe(RowLeaseState.Active);
        stored[skip.Id].SkippedReason.Should().Be("Node is not alive!");
        stored[skip.Id].ExecutedAt.Should().Be(_Now);

        stored[healthy.Id].Status.Should().Be(JobStatus.InProgress);
        stored[healthy.Id].Lease.Holder.Should().Be(_NodeA);
        stored[otherOwner.Id].Lease.Holder.Should().Be(_NodeB);
    }

    [Fact]
    public async Task get_earliest_available_cron_occurrence_skips_saturated_cluster_concurrency_functions()
    {
        var clusterConcurrency = JobsClusterConcurrency.Create(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                ["cron.limited"] = new()
                {
                    CronExpression = "0 * * * * *",
                    Priority = JobPriority.Normal,
                    Delegate = static (_, _, _) => Task.CompletedTask,
                    MaxConcurrency = 0,
                    ClusterMaxConcurrency = 1,
                },
            }
        );

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA, LeaseDuration = _Lease });
        services.AddSingleton(clusterConcurrency);
        await using var sp = services.BuildServiceProvider();
        var provider = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(sp);

        var limitedCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.limited",
            Expression = "0 * * * * *",
        };
        var unlimitedCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.unlimited",
            Expression = "0 * * * * *",
        };
        await provider.InsertCronJobsAsync([limitedCron, unlimitedCron], AbortToken);

        var runningLimited = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = limitedCron.Id,
            CronJob = limitedCron,
            Function = limitedCron.Function,
            ScheduledAt = _Now.AddSeconds(-30),
            Status = JobStatus.InProgress,
            Lease = TestLeases.Held(_NodeA, _Now.AddMinutes(5)),
        };
        var dueLimited = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = limitedCron.Id,
            CronJob = limitedCron,
            Function = limitedCron.Function,
            ScheduledAt = _Now,
            Status = JobStatus.Idle,
        };
        var dueUnlimited = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = unlimitedCron.Id,
            CronJob = unlimitedCron,
            Function = unlimitedCron.Function,
            ScheduledAt = _Now.AddSeconds(5),
            Status = JobStatus.Idle,
        };
        await provider.InsertCronJobOccurrencesAsync([runningLimited, dueLimited, dueUnlimited], AbortToken);

        var peek = await provider.GetEarliestAvailableCronOccurrenceAsync([], AbortToken);

        peek.Should().NotBeNull();
        peek.Id.Should()
            .Be(dueUnlimited.Id, "saturated cluster-concurrency functions must be skipped during cron peek");
    }

    [Fact]
    public async Task queue_timed_out_cron_occurrences_skips_occurrence_whose_definition_was_paused_during_sweep()
    {
        var clock = new HookedTimeProvider(_Now);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA, LeaseDuration = _Lease });
        await using var sp = services.BuildServiceProvider();
        var provider = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(sp);

        var cronA = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.active",
            Expression = "0 * * * * *",
            ScheduleRevision = 1,
        };
        var cronB = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.paused.race",
            Expression = "0 * * * * *",
            ScheduleRevision = 1,
        };
        await provider.InsertCronJobsAsync([cronA, cronB], AbortToken);
        var overdueFirst = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cronA.Id,
            CronJob = cronA,
            Function = cronA.Function,
            ScheduledAt = _Now.AddSeconds(-20),
            Status = JobStatus.Idle,
        };
        var overdueSecond = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cronB.Id,
            CronJob = cronB,
            Function = cronB.Function,
            ScheduledAt = _Now.AddSeconds(-10),
            Status = JobStatus.Idle,
        };
        await provider.InsertCronJobOccurrencesAsync([overdueFirst, overdueSecond], AbortToken);

        // Read 1 is `var now = _timeProvider.GetUtcNow();` at sweep start. Read 2 is inside _NextChangeMarker() while
        // claiming overdueFirst. Pausing cronB via UpdateCronJobsAsync there leaves overdueSecond Idle in the map, so
        // only re-checking the definition under _GetCronDefinitionLock skips overdueSecond.
        clock.ArmOnRead(2, () =>
        {
            var pausedB = provider.GetCronJobByIdAsync(cronB.Id, AbortToken).Result!;
            pausedB.IsPaused = true;
            var updateTask = provider.UpdateCronJobsAsync([pausedB], AbortToken);
            updateTask.IsCompletedSuccessfully.Should().BeTrue();
            updateTask.Result.Should().Be(1);
        });

        var claimed = await provider.QueueTimedOutCronJobOccurrencesAsync(AbortToken).ToArrayAsync(AbortToken);

        claimed
            .Select(x => x.Id)
            .Should()
            .Equal(
                [overdueFirst.Id],
                "once cronB is paused, its overdue occurrence already in the sweep snapshot must not be claimed"
            );
    }

    [Fact]
    public async Task update_cron_occurrences_with_unified_context_retries_cas_on_concurrent_renewal()
    {
        var clock = new HookedTimeProvider(_Now);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA, LeaseDuration = _Lease });
        await using var sp = services.BuildServiceProvider();
        var provider = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(sp);

        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.cas.retry",
            Expression = "0 * * * * *",
        };
        await provider.InsertCronJobsAsync([cron], AbortToken);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            ScheduledAt = _Now,
            Status = JobStatus.InProgress,
            Lease = TestLeases.Held(_NodeA, _Now.AddMinutes(5)),
        };
        await provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var row = JobsLeaseTables.CronOccurrence(occurrence.Id, 1);
        var finishState = new JobExecutionState
        {
            JobId = occurrence.Id,
            FunctionName = cron.Function,
            Status = JobStatus.Succeeded,
            ClaimOwner = _NodeA,
            ClaimGeneration = 1,
        };
        finishState.SetProperty(x => x.Status, JobStatus.Succeeded);

        // Read 1 is `var now = _timeProvider.GetUtcNow();` at entry; Read 2 is inside _NextChangeMarker() right before
        // _TryUpdateCronOccurrence. Renew the lease on Read 2 so the first CAS loses to a concurrent non-fencing write.
        clock.ArmOnRead(2, () =>
        {
            var renewTask = provider.RenewCronJobOccurrenceLeaseAsync(row, _NodeA, cancellationToken: AbortToken);
            renewTask.IsCompletedSuccessfully.Should().BeTrue();
            renewTask.Result.Should().Be(JobLeaseRenewalResult.Active);
        });

        var updated = await provider.UpdateCronJobOccurrencesWithUnifiedContextAsync([row], finishState, AbortToken);

        updated.Should().Equal(occurrence.Id);
        var stored = (await provider.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, AbortToken)).Single();
        stored.Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task release_acquired_cron_occurrences_retries_cas_on_concurrent_renewal()
    {
        var clock = new HookedTimeProvider(_Now);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA, LeaseDuration = _Lease });
        await using var sp = services.BuildServiceProvider();
        var provider = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(sp);

        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.release.retry",
            Expression = "0 * * * * *",
        };
        await provider.InsertCronJobsAsync([cron], AbortToken);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            ScheduledAt = _Now,
            Status = JobStatus.Queued,
            Lease = TestLeases.Held(_NodeA, _Now.AddMinutes(5)),
        };
        await provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var row = JobsLeaseTables.CronOccurrence(occurrence.Id, 1);

        // Read 1 is `var now = _timeProvider.GetUtcNow();` at entry; Read 2 is inside _NextChangeMarker() right before
        // _TryUpdateCronOccurrence. A concurrent non-fencing write replaces the reference while keeping it Queued.
        clock.ArmOnRead(2, () =>
        {
            var concurrentUpdate = new JobExecutionState
            {
                JobId = occurrence.Id,
                FunctionName = cron.Function,
                ClaimOwner = _NodeA,
                ClaimGeneration = 1,
                RetryCount = 1,
            };
            concurrentUpdate.SetProperty(x => x.RetryCount, 1);
            var updateTask = provider.UpdateCronJobOccurrenceAsync(concurrentUpdate, AbortToken);
            updateTask.IsCompletedSuccessfully.Should().BeTrue();
            updateTask.Result.Should().Be(1);
        });

        await provider.ReleaseAcquiredCronJobOccurrencesAsync([row], _NodeA, AbortToken);

        var stored = (await provider.GetAllCronJobOccurrencesAsync(x => x.Id == occurrence.Id, AbortToken)).Single();
        stored
            .Status.Should()
            .Be(JobStatus.Idle, "a cron release that loses a CAS race must retry and release the row");
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    private sealed class HookedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private int _reads;
        private int _triggerRead;
        private Action? _onTrigger;

        public void ArmOnRead(int readNumber, Action onTrigger)
        {
            _reads = 0;
            _triggerRead = readNumber;
            _onTrigger = onTrigger;
        }

        public override DateTimeOffset GetUtcNow()
        {
            var read = Interlocked.Increment(ref _reads);
            if (_triggerRead > 0 && read == _triggerRead)
            {
                var action = Interlocked.Exchange(ref _onTrigger, null);
                action?.Invoke();
            }

            return now;
        }
    }

    private static CronSeedDefinition _CronSeed(string function, string expression, string contractVersion) =>
        CronSeedDefinition.ForCronFunction(
            JobsSeedId.DefaultOwner,
            function,
            expression,
            MissedRunPolicy.Skip,
            60,
            CronOverlapPolicy.Allow,
            contractVersion: contractVersion
        );

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;

        public Fixture()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
            services.AddHeadlessGuidGenerator();
            services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA, LeaseDuration = _Lease });
            _services = services.BuildServiceProvider();
            Provider = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(_services);
        }

        public JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> Provider { get; }

        public CronJobEntity CronJob(bool isPaused) =>
            new()
            {
                Id = Guid.NewGuid(),
                Function = "cron-job",
                Expression = "* * * * *",
                IsPaused = isPaused,
            };

        public CronJobOccurrenceEntity<CronJobEntity> Occurrence(
            CronJobEntity cron,
            JobStatus status,
            NodeDeathPolicy policy = NodeDeathPolicy.Retry,
            string? ownerId = null,
            DateTimeOffset? lockedUntil = null,
            int retryCount = 0
        ) =>
            new()
            {
                Id = Guid.NewGuid(),
                CronJobId = cron.Id,
                CronJob = cron,
                ScheduledAt = _Now,
                Status = status,
                OnNodeDeath = policy,
                Lease = TestLeases.Held(ownerId, lockedUntil),
                RetryCount = retryCount,
            };

        public void Dispose() => _services.Dispose();
    }
}
