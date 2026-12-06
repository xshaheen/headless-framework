// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Coordination;
using Headless.Jobs.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Tests;

/// <summary>
/// Behavior of the cron-seed migration guard (<see cref="JobsSeeder"/>) — a bounded wait that fails on contention,
/// unchanged no-lock default, and lease release on the success and throw paths — plus the dead-node reclaim contract
/// (<see cref="JobsDeadOwnerReclaimer"/>). The reclaim path is intentionally <em>not</em> lock-guarded (#267 review):
/// the shared <c>DeadOwnerRecoveryBridge</c> marks owners reclaimed before the call and only retries on a thrown
/// failure, so the reclaimer must propagate (not swallow) to avoid stranding dead-owner InProgress rows. The seed guard
/// is provider-agnostic Core logic, so these are unit tests over the real in-memory lock provider shared between two
/// simulated nodes — no Docker, no DB.
/// </summary>
public sealed class JobsDistributedLockGuardTests : TestBase
{
    private static readonly JobFunctionRegistry _EmptyRegistry = JobFunctionRegistryBuilder.Build([], [], []);

    private static readonly DistributedLockAcquireOptions _HoldOptions = new()
    {
        AcquireTimeout = TimeSpan.Zero,
        TimeUntilExpires = TimeSpan.FromMinutes(5),
    };

    /// <summary>A real lock over in-memory storage. Two calls sharing one storage instance simulate two nodes.</summary>
    private static IDistributedLock _CreateLock(InMemoryDistributedLockStorage storage, TimeProvider? clock = null)
    {
        return new DistributedLock(
            storage,
            Substitute.For<IDistributedLockReleaseSignal>(), // lock-released notifications are not needed for these guard tests
            new DistributedLockOptions(),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            clock ?? TimeProvider.System,
            NullLogger<DistributedLock>.Instance
        );
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Cron-seed migration guard
    // ----------------------------------------------------------------------------------------------------------------

    private static async Task _InvokeSeedAsync(
        IInternalJobManager manager,
        SchedulerOptionsBuilder options,
        IDistributedLock lockProvider,
        CancellationToken cancellationToken,
        JobFunctionRegistry? functionRegistry = null,
        TimeSpan? seedLockWait = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(new CronScheduleCache(TimeZoneInfo.Utc));
        // Register the lock under the Jobs-scoped keyed slot — production resolves it lazily from this same slot
        // (NullDistributedLock fallback included) inside the seed guard's try/catch.
        services.AddKeyedSingleton(JobsKeys.LockProvider, lockProvider);

        await using var sp = services.BuildServiceProvider();

        // Drive the seed guard directly, without StartAsync, so the test controls the registry it seeds from. A rename
        // breaks the build, not at runtime.
        var seeder = new JobsSeeder(
            sp,
            functionRegistry ?? _EmptyRegistry,
            NullLogger<JobsSeeder>.Instance,
            seedLockWait
        );

        await seeder.SeedDefinedCronJobsAsync(options, options: null, cancellationToken);
    }

    [Fact]
    public async Task seed_uses_the_host_registry_resolved_cron_expression()
    {
        const string functionName = "host-seeded";
        const string resolvedCron = "0 */7 * * * *";
        var manager = Substitute.For<IInternalJobManager>();
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    functionName,
                    new()
                    {
                        CronExpression = resolvedCron,
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                    }
                ),
            ],
            [],
            []
        );

        await _InvokeSeedAsync(
            manager,
            new SchedulerOptionsBuilder { UseStorageLock = false },
            Substitute.For<IDistributedLock>(),
            AbortToken,
            registry
        );

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(
                Arg.Any<string>(),
                Arg.Is<CronSeedDefinition[]>(functions =>
                    functions.Length == 1
                    && functions[0].Function == functionName
                    && functions[0].Expression == resolvedCron
                ),
                AbortToken
            );
    }

    [Fact]
    public async Task seed_carries_the_declared_time_zone_onto_the_definition()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    "billing.close-day",
                    new()
                    {
                        CronExpression = "0 0 0 * * *",
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                        TimeZoneId = "Africa/Cairo",
                    }
                ),
            ],
            [],
            []
        );

        await _InvokeSeedAsync(
            manager,
            new SchedulerOptionsBuilder { UseStorageLock = false },
            Substitute.For<IDistributedLock>(),
            AbortToken,
            registry
        );

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(
                Arg.Any<string>(),
                Arg.Is<CronSeedDefinition[]>(functions =>
                    functions.Length == 1 && functions[0].TimeZoneId == "Africa/Cairo"
                ),
                AbortToken
            );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task seed_rejects_non_positive_default_missed_run_grace(int graceSeconds)
    {
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder
        {
            UseStorageLock = false,
            DefaultMissedRunGraceSeconds = graceSeconds,
        };

        var act = () =>
            _InvokeSeedAsync(manager, options, Substitute.For<IDistributedLock>(), AbortToken, _CronRegistry());

        (await act.Should().ThrowAsync<JobValidatorException>()).WithMessage("*greater than zero*");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_rejects_an_undefined_default_missed_run_policy()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder
        {
            UseStorageLock = false,
            DefaultMissedRunPolicy = (MissedRunPolicy)999,
        };

        var act = () =>
            _InvokeSeedAsync(manager, options, Substitute.For<IDistributedLock>(), AbortToken, _CronRegistry());

        (await act.Should().ThrowAsync<JobValidatorException>()).WithMessage("*not defined*");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, CronOverlapPolicy.Allow, CronOverlapPolicy.Allow)]
    [InlineData(null, CronOverlapPolicy.Skip, CronOverlapPolicy.Skip)]
    [InlineData(CronOverlapPolicy.Skip, CronOverlapPolicy.Allow, CronOverlapPolicy.Skip)]
    [InlineData(CronOverlapPolicy.Allow, CronOverlapPolicy.Skip, CronOverlapPolicy.Allow)]
    public async Task seed_resolves_the_overlap_policy_from_the_attribute_then_the_scheduler_default(
        CronOverlapPolicy? fromAttribute,
        CronOverlapPolicy schedulerDefault,
        CronOverlapPolicy expected
    )
    {
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = false, DefaultOverlapPolicy = schedulerDefault };

        await _InvokeSeedAsync(
            manager,
            options,
            Substitute.For<IDistributedLock>(),
            AbortToken,
            _CronRegistry(onOverlap: fromAttribute)
        );

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(
                Arg.Any<string>(),
                Arg.Is<CronSeedDefinition[]>(functions => functions.Length == 1 && functions[0].OnOverlap == expected),
                AbortToken
            );
    }

    [Fact]
    public async Task seed_rejects_an_undefined_overlap_policy()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var act = () =>
            _InvokeSeedAsync(
                manager,
                new SchedulerOptionsBuilder { UseStorageLock = false },
                Substitute.For<IDistributedLock>(),
                AbortToken,
                _CronRegistry(onOverlap: (CronOverlapPolicy)999)
            );

        (await act.Should().ThrowAsync<JobValidatorException>()).WithMessage("*Overlap policy*not defined*");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_rejects_an_invalid_manually_registered_recovery_policy()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var act = () =>
            _InvokeSeedAsync(
                manager,
                new SchedulerOptionsBuilder { UseStorageLock = false },
                Substitute.For<IDistributedLock>(),
                AbortToken,
                _CronRegistry(onMissedRun: (MissedRunPolicy)999)
            );

        (await act.Should().ThrowAsync<JobValidatorException>()).WithMessage("*not defined*recovery-validation*");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_rejects_an_invalid_manually_registered_recovery_grace()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var act = () =>
            _InvokeSeedAsync(
                manager,
                new SchedulerOptionsBuilder { UseStorageLock = false },
                Substitute.For<IDistributedLock>(),
                AbortToken,
                _CronRegistry(missedRunGraceSeconds: -1)
            );

        (await act.Should().ThrowAsync<JobValidatorException>()).WithMessage("*greater than zero*recovery-validation*");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_with_lock_disabled_runs_body_once_and_never_queries_lock()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var spyLock = Substitute.For<IDistributedLock>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = false };

        await _InvokeSeedAsync(manager, options, spyLock, AbortToken);

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
        await spyLock
            .DidNotReceive()
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_with_free_lock_runs_body_once_and_releases_lease()
    {
        var storage = new InMemoryDistributedLockStorage(TimeProvider.System);
        var lockProvider = _CreateLock(storage);
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        await _InvokeSeedAsync(manager, options, lockProvider, AbortToken);

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
        // Lease released on completion → the resource is free again for the next boot.
        (await lockProvider.IsLockedAsync(JobsKeys.CronSeedMigrationResource, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task seed_releases_lease_when_body_throws()
    {
        var storage = new InMemoryDistributedLockStorage(TimeProvider.System);
        var lockProvider = _CreateLock(storage);
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("seed boom"));
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        var act = async () => await _InvokeSeedAsync(manager, options, lockProvider, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        // The `await using` must release the lease even when the body throws, so the resource is free for the next boot
        // rather than wedged until the TTL expires.
        (await lockProvider.IsLockedAsync(JobsKeys.CronSeedMigrationResource, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task seed_fails_naming_the_lock_when_another_node_holds_it_past_the_wait()
    {
        var storage = new InMemoryDistributedLockStorage(TimeProvider.System);

        // Node A holds the seed lock.
        var nodeA = _CreateLock(storage);
        await using var held = await nodeA.TryAcquireAsync(
            JobsKeys.CronSeedMigrationResource,
            _HoldOptions,
            AbortToken
        );
        held.Should().NotBeNull("pre-condition: the seed lock must be acquirable on an empty store");

        // Node B (same storage) attempts the guarded seed.
        var nodeB = _CreateLock(storage);
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        // A deploy step runs once, so a seed that skipped would report success over stale cron rows.
        var act = () =>
            _InvokeSeedAsync(manager, options, nodeB, AbortToken, seedLockWait: TimeSpan.FromMilliseconds(200));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*'{JobsKeys.CronSeedMigrationResource}' lock was still held*");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_waits_out_a_lease_released_during_the_wait_and_runs()
    {
        var storage = new InMemoryDistributedLockStorage(TimeProvider.System);
        var nodeBClock = new TimerSignalingFakeTimeProvider();
        var nodeA = _CreateLock(storage);
        var held = await nodeA.TryAcquireAsync(JobsKeys.CronSeedMigrationResource, _HoldOptions, AbortToken);
        held.Should().NotBeNull();
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        // when node A releases while node B waits
        var seeding = _InvokeSeedAsync(
            manager,
            options,
            _CreateLock(storage, nodeBClock),
            AbortToken,
            seedLockWait: TimeSpan.FromSeconds(10)
        );

        // Node B arms its acquire timeout, then its backoff delay once the first attempt found the lock held.
        await nodeBClock.WaitForTimerAsync(AbortToken);
        var backoff = await nodeBClock.WaitForTimerAsync(AbortToken);
        await held!.DisposeAsync();
        nodeBClock.Advance(backoff);
        await seeding.Bounded();

        // then
        await manager
            .Received(1)
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_fails_when_acquire_faults()
    {
        var faultingLock = Substitute.For<IDistributedLock>();
        faultingLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("lock store down"));
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        // Nothing retries a skipped seed, so a lock-store fault fails it instead of reporting success.
        var act = () => _InvokeSeedAsync(manager, options, faultingLock, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("lock store down");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_propagates_cancellation_when_caller_token_is_cancelled()
    {
        // Real pre-cancelled caller token: a host-shutdown / caller cancellation must propagate out of StartAsync.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var cancelingLock = Substitute.For<IDistributedLock>();
        cancelingLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        var act = async () => await _InvokeSeedAsync(manager, options, cancelingLock, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_fails_when_acquire_throws_oce_but_caller_token_not_cancelled()
    {
        // A provider that surfaces its own internal timeout as an OperationCanceledException while the caller token is
        // NOT cancelled is an acquire fault: the seed fails with it.
        var faultingLock = Substitute.For<IDistributedLock>();
        faultingLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        var act = () => _InvokeSeedAsync(manager, options, faultingLock, AbortToken);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_fails_when_lock_factory_throws_at_resolution()
    {
        // A consumer factory that throws when DI resolves the keyed lock (e.g. a required service is missing) is an
        // acquire fault: the seed fails with it.
        var manager = Substitute.For<IInternalJobManager>();
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddKeyedSingleton<IDistributedLock>(
            JobsKeys.LockProvider,
            (_, _) => throw new InvalidOperationException("no IDistributedLock registered")
        );
        await using var sp = services.BuildServiceProvider();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };
        var seeder = new JobsSeeder(sp, _EmptyRegistry, NullLogger<JobsSeeder>.Instance);

        var act = () => seeder.SeedDefinedCronJobsAsync(options, options: null, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("no IDistributedLock registered");
        await manager
            .DidNotReceive()
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task seed_run_fails_when_the_jobs_seeder_cannot_acquire_the_lock()
    {
        // given — the whole seed run, as the seed verb and AddDeployStepsOnStartup run it
        var faultingLock = Substitute.For<IDistributedLock>();
        faultingLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("lock store down"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IInternalJobManager>());
        services.AddSingleton(new CronScheduleCache(TimeZoneInfo.Utc));
        services.AddSingleton(new JobsExecutionContext());
        services.AddSingleton(new SchedulerOptionsBuilder { UseStorageLock = true });
        services.AddKeyedSingleton(JobsKeys.LockProvider, faultingLock);
        services.AddSeeder(static sp => new JobsSeeder(sp, _EmptyRegistry, NullLogger<JobsSeeder>.Instance));
        await using var sp = services.BuildServiceProvider();

        // when
        var act = () => sp.SeedAsync(cancellationToken: AbortToken);

        // then
        // The run names the seeder and keeps the lock store's own error as the cause.
        (
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("Seeder Jobs failed: lock store down*")
        )
            .WithInnerException<InvalidOperationException>()
            .WithMessage("lock store down");
    }

    [Theory]
    [InlineData(null, "default")]
    [InlineData("billing-app", "billing-app")]
    public async Task seed_run_seeds_under_the_configured_owner_else_the_shared_default(
        string? configuredOwner,
        string expectedOwner
    )
    {
        // given — two hosts of one app, as the seed verb runs them, each with its own container and options
        var first = Substitute.For<IInternalJobManager>();
        var second = Substitute.For<IInternalJobManager>();

        // when
        await _RunSeedAsync(first, configuredOwner);
        await _RunSeedAsync(second, configuredOwner);

        // then — both hosts send the same owner and the same row identity, so their rows converge
        var expectedMarker = $"headless.jobs.seed:{expectedOwner}:cron:recovery-validation";
        foreach (var manager in new[] { first, second })
        {
            await manager
                .Received(1)
                .MigrateDefinedCronJobs(
                    expectedOwner,
                    Arg.Is<CronSeedDefinition[]>(entries =>
                        entries.Length == 1
                        && entries[0].Marker == expectedMarker
                        && entries[0].Id == JobsSeedId.ForCronSeed(expectedOwner, "recovery-validation")
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    private async Task _RunSeedAsync(IInternalJobManager manager, string? configuredOwner)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(manager);
        services.AddSingleton(new CronScheduleCache(TimeZoneInfo.Utc));
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder { UseStorageLock = false };
        var builder = new JobsOptionsBuilder<TimeJobEntity, CronJobEntity>(
            executionContext,
            schedulerOptions,
            services
        );
        if (configuredOwner is not null)
        {
            builder.SeedOwner(configuredOwner);
        }

        services.AddSingleton(executionContext);
        services.AddSingleton(schedulerOptions);
        var registry = _CronRegistry();
        services.AddSeeder(sp => new JobsSeeder(sp, registry, NullLogger<JobsSeeder>.Instance));
        await using var sp = services.BuildServiceProvider();

        await sp.SeedAsync(cancellationToken: AbortToken);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Dead-node reclaim (intentionally unguarded — bridge-retry contract, #267)
    // ----------------------------------------------------------------------------------------------------------------

    private static JobsDeadOwnerReclaimer _CreateReclaimer(IInternalJobManager manager, SchedulerOptionsBuilder options)
    {
        return new(manager, options);
    }

    private static JobFunctionRegistry _CronRegistry(
        MissedRunPolicy? onMissedRun = null,
        int? missedRunGraceSeconds = null,
        CronOverlapPolicy? onOverlap = null
    ) =>
        JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    "recovery-validation",
                    new()
                    {
                        CronExpression = "0 * * * * *",
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        MaxConcurrency = 0,
                        OnMissedRun = onMissedRun,
                        MissedRunGraceSeconds = missedRunGraceSeconds,
                        OnOverlap = onOverlap,
                    }
                ),
            ],
            [],
            []
        );

    [Fact]
    public async Task reclaim_processes_every_owner_in_the_batch()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder();
        var reclaimer = _CreateReclaimer(manager, options);

        await reclaimer.ReclaimAsync(["node-a@1", "node-b@2"], CancellationToken.None);

        // The reclaimer must call the batch release with CancellationToken.None (not the incoming token) so a
        // reclaim racing host shutdown still completes. Assert the exact token, not Arg.Any, to enforce that.
        await manager
            .Received(1)
            .ReleaseDeadNodeResources(
                Arg.Is<IReadOnlyCollection<string>>(owners => owners.SequenceEqual(new[] { "node-a@1", "node-b@2" })),
                Arg.Is<CancellationToken>(ct => ct == CancellationToken.None)
            );
    }

    [Fact]
    public async Task reclaim_propagates_when_release_throws_so_the_bridge_retries()
    {
        // The reclaimer must NOT swallow a failure. The shared DeadOwnerRecoveryBridge marks each owner reclaimed
        // *before* calling us and only un-marks it (→ retries on the next reconcile tick) when ReclaimAsync throws. A
        // normal return on failure would pin the owner and strand its dead-node InProgress rows — the sole reason this
        // path stays lock-free (a skip-on-contention that returned normally would do exactly that).
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReleaseDeadNodeResources(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("release boom"));
        var options = new SchedulerOptionsBuilder();
        var reclaimer = _CreateReclaimer(manager, options);

        var act = async () => await reclaimer.ReclaimAsync(["node-a@1"], CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
