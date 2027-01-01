// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Coordination;
using Headless.Jobs.Internal;
using Headless.Primitives;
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
        SchedulerOptionsBuilder? options = null,
        IDistributedLock? lockProvider = null,
        CancellationToken? cancellationToken = null,
        JobFunctionRegistry? functionRegistry = null,
        TimeSpan? seedLockWait = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton(new CronScheduleCache(TimeZoneInfo.Utc));
        services.AddSingleton(_StoreWithoutPolicies());
        // Register the lock under the Jobs-scoped keyed slot — production resolves it lazily from this same slot
        // (NullDistributedLock fallback included) inside the seed guard's try/catch.
        services.AddKeyedSingleton(JobsKeys.LockProvider, lockProvider ?? Substitute.For<IDistributedLock>());

        await using var sp = services.BuildServiceProvider();

        // Drive the seed guard directly, without StartAsync, so the test controls the registry it seeds from.
        var seeder = new JobsSeeder(
            sp,
            functionRegistry ?? _EmptyRegistry,
            NullLogger<JobsSeeder>.Instance,
            seedLockWait
        );

        await seeder.SeedDefinedCronJobsAsync(
            options ?? new SchedulerOptionsBuilder { UseStorageLock = false },
            options: null,
            cancellationToken ?? AbortToken
        );
    }

    private static IJobPersistenceProvider _StoreWithoutPolicies()
    {
        var store = Substitute.For<IJobPersistenceProvider>();
        store
            .GetSchedulePoliciesAsync(Arg.Any<CancellationToken>())
            .Returns(new SchedulePolicySnapshot { Policies = [], StoreNow = DateTimeOffset.UnixEpoch });

        return store;
    }

    private static IDistributedLock _FaultingLock(Exception exception)
    {
        var faultingLock = Substitute.For<IDistributedLock>();
        faultingLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(exception);
        return faultingLock;
    }

    [Fact]
    public async Task seed_uses_the_host_registry_resolved_cron_expression()
    {
        const string functionName = "host-seeded";
        const string resolvedCron = "0 */7 * * * *";
        var manager = Substitute.For<IInternalJobManager>();

        await _InvokeSeedAsync(manager, functionRegistry: _CronRegistry(functionName, resolvedCron));

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(
                Arg.Any<string>(),
                Arg.Is<CronSeedDefinition[]>(functions =>
                    functions.Length == 1
                    && string.Equals(functions[0].Function, functionName, StringComparison.Ordinal)
                    && string.Equals(functions[0].Expression, resolvedCron, StringComparison.Ordinal)
                ),
                AbortToken
            );
    }

    [Fact]
    public async Task seed_carries_the_declared_time_zone_onto_the_definition()
    {
        var manager = Substitute.For<IInternalJobManager>();

        await _InvokeSeedAsync(
            manager,
            functionRegistry: _CronRegistry("billing.close-day", "0 0 0 * * *", timeZoneId: "Africa/Cairo")
        );

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(
                Arg.Any<string>(),
                Arg.Is<CronSeedDefinition[]>(functions =>
                    functions.Length == 1
                    && string.Equals(functions[0].TimeZoneId, "Africa/Cairo", StringComparison.Ordinal)
                ),
                AbortToken
            );
    }

    [Theory]
    [InlineData(0, null, null, null, null, "*greater than zero*")]
    [InlineData(-1, null, null, null, null, "*greater than zero*")]
    [InlineData(null, 999, null, null, null, "*not defined*")]
    [InlineData(null, null, 999, null, null, "*Overlap policy*not defined*")]
    [InlineData(null, null, null, 999, null, "*not defined*recovery-validation*")]
    [InlineData(null, null, null, null, -1, "*greater than zero*recovery-validation*")]
    public async Task seed_rejects_invalid_recovery_and_overlap_configuration(
        int? defaultGrace,
        int? defaultMissedRun,
        int? regOverlap,
        int? regMissedRun,
        int? regGrace,
        string expectedMessage
    )
    {
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = false };
        if (defaultGrace.HasValue)
        {
            options.DefaultMissedRunGraceSeconds = defaultGrace.Value;
        }

        if (defaultMissedRun.HasValue)
        {
            options.DefaultMissedRunPolicy = (MissedRunPolicy)defaultMissedRun.Value;
        }

        var registry = _CronRegistry(
            onMissedRun: (MissedRunPolicy?)regMissedRun,
            missedRunGraceSeconds: regGrace,
            onOverlap: (CronOverlapPolicy?)regOverlap
        );

        var act = () => _InvokeSeedAsync(manager, options, functionRegistry: registry);

        (await act.Should().ThrowAsync<JobValidationException>()).WithMessage(expectedMessage);
        await manager.DidNotReceiveWithAnyArgs().MigrateDefinedCronJobs(default!, default!, AbortToken);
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

        await _InvokeSeedAsync(manager, options, functionRegistry: _CronRegistry(onOverlap: fromAttribute));

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(
                Arg.Any<string>(),
                Arg.Is<CronSeedDefinition[]>(functions => functions.Length == 1 && functions[0].OnOverlap == expected),
                AbortToken
            );
    }

    [Fact]
    public async Task seed_with_lock_disabled_runs_body_once_and_never_queries_lock()
    {
        var manager = Substitute.For<IInternalJobManager>();
        var spyLock = Substitute.For<IDistributedLock>();

        await _InvokeSeedAsync(manager, lockProvider: spyLock);

        await manager
            .Received(1)
            .MigrateDefinedCronJobs(Arg.Any<string>(), Arg.Any<CronSeedDefinition[]>(), Arg.Any<CancellationToken>());
        await spyLock.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default, AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task seed_with_free_lock_runs_body_and_always_releases_lease(bool bodyThrows)
    {
        var storage = new InMemoryDistributedLockStorage(TimeProvider.System);
        var lockProvider = _CreateLock(storage);
        var manager = Substitute.For<IInternalJobManager>();
        if (bodyThrows)
        {
            manager
                .MigrateDefinedCronJobs(
                    Arg.Any<string>(),
                    Arg.Any<CronSeedDefinition[]>(),
                    Arg.Any<CancellationToken>()
                )
                .ThrowsAsync(new InvalidOperationException("seed boom"));
        }

        var options = new SchedulerOptionsBuilder { UseStorageLock = true };
        var act = () => _InvokeSeedAsync(manager, options, lockProvider);

        if (bodyThrows)
        {
            await act.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            await act();
            await manager
                .Received(1)
                .MigrateDefinedCronJobs(
                    Arg.Any<string>(),
                    Arg.Any<CronSeedDefinition[]>(),
                    Arg.Any<CancellationToken>()
                );
        }

        // The `await using` must release the lease on both normal completion and throw, so the resource is free.
        (await lockProvider.IsLockedAsync(JobsKeys.CronSeedMigrationResource, AbortToken)).Should().BeFalse();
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
        var act = () => _InvokeSeedAsync(manager, options, nodeB, seedLockWait: TimeSpan.FromMilliseconds(200));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*'{JobsKeys.CronSeedMigrationResource}' lock was still held*");
        await manager.DidNotReceiveWithAnyArgs().MigrateDefinedCronJobs(default!, default!, AbortToken);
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
        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };

        // Nothing retries a skipped seed, so a lock-store fault fails it instead of reporting success.
        var act = () =>
            _InvokeSeedAsync(manager, options, _FaultingLock(new InvalidOperationException("lock store down")));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("lock store down");
        await manager.DidNotReceiveWithAnyArgs().MigrateDefinedCronJobs(default!, default!, AbortToken);
    }

    [Theory]
    [InlineData(true)] // real pre-cancelled caller token -> host-shutdown cancellation propagates
    [InlineData(false)] // provider-internal timeout surfaced as OCE while caller token is live -> acquire fault
    public async Task seed_propagates_operation_canceled_from_acquire_regardless_of_caller_token(bool callerCancelled)
    {
        using var cts = new CancellationTokenSource();
        if (callerCancelled)
        {
            await cts.CancelAsync();
        }

        var manager = Substitute.For<IInternalJobManager>();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };
        var token = callerCancelled ? cts.Token : AbortToken;

        var act = () => _InvokeSeedAsync(manager, options, _FaultingLock(new OperationCanceledException()), token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await manager.DidNotReceiveWithAnyArgs().MigrateDefinedCronJobs(default!, default!, AbortToken);
    }

    [Fact]
    public async Task seed_fails_when_lock_factory_throws_at_resolution()
    {
        // A consumer factory that throws when DI resolves the keyed lock is an acquire fault: the seed fails with it.
        var manager = Substitute.For<IInternalJobManager>();
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddKeyedSingleton<IDistributedLock>(JobsKeys.LockProvider, (_, _) =>
            throw new InvalidOperationException("no IDistributedLock registered")
        );
        await using var sp = services.BuildServiceProvider();
        var options = new SchedulerOptionsBuilder { UseStorageLock = true };
        var seeder = new JobsSeeder(sp, _EmptyRegistry, NullLogger<JobsSeeder>.Instance);

        var act = () => seeder.SeedDefinedCronJobsAsync(options, options: null, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("no IDistributedLock registered");
        await manager.DidNotReceiveWithAnyArgs().MigrateDefinedCronJobs(default!, default!, AbortToken);
    }

    [Fact]
    public async Task seed_run_fails_when_the_jobs_seeder_cannot_acquire_the_lock()
    {
        // given — the whole seed run, as the seed verb and AddDeployStepsOnStartup run it
        var act = () =>
            _RunSeedAsync(
                Substitute.For<IInternalJobManager>(),
                lockProvider: _FaultingLock(new InvalidOperationException("lock store down")),
                useStorageLock: true,
                registry: _EmptyRegistry
            );

        // then — the run names the seeder and keeps the lock store's own error as the cause.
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
        IInternalJobManager[] managers = [first, second];
        foreach (var manager in managers)
        {
            await manager
                .Received(1)
                .MigrateDefinedCronJobs(
                    expectedOwner,
                    Arg.Is<CronSeedDefinition[]>(entries =>
                        entries.Length == 1
                        && string.Equals(entries[0].Marker, expectedMarker, StringComparison.Ordinal)
                        && entries[0].Id == JobsSeedId.ForCronSeed(expectedOwner, "recovery-validation")
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    private async Task _RunSeedAsync(
        IInternalJobManager manager,
        string? configuredOwner = null,
        IDistributedLock? lockProvider = null,
        bool useStorageLock = false,
        JobFunctionRegistry? registry = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(manager);
        services.AddSingleton(new CronScheduleCache(TimeZoneInfo.Utc));
        services.AddSingleton(_StoreWithoutPolicies());
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder { UseStorageLock = useStorageLock };
        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, services);
        if (configuredOwner is not null)
        {
            builder.SeedOwner(configuredOwner);
        }

        if (lockProvider is not null)
        {
            services.AddKeyedSingleton(JobsKeys.LockProvider, lockProvider);
        }

        services.AddSingleton(executionContext);
        services.AddSingleton(schedulerOptions);
        var effectiveRegistry = registry ?? _CronRegistry();
        services.AddSeeder(sp => new JobsSeeder(sp, effectiveRegistry, NullLogger<JobsSeeder>.Instance));
        await using var sp = services.BuildServiceProvider();

        await sp.SeedAsync(cancellationToken: AbortToken);
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Dead-node reclaim (intentionally unguarded — bridge-retry contract, #267)
    // ----------------------------------------------------------------------------------------------------------------

    private static JobFunctionRegistry _CronRegistry(
        string functionName = "recovery-validation",
        string cronExpression = "0 * * * * *",
        string? timeZoneId = null,
        MissedRunPolicy? onMissedRun = null,
        int? missedRunGraceSeconds = null,
        CronOverlapPolicy? onOverlap = null
    ) =>
        JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    functionName,
                    new()
                    {
                        CronExpression = cronExpression,
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 0,
                        TimeZoneId = timeZoneId,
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
        var reclaimer = new JobsDeadOwnerReclaimer(manager, new SchedulerOptionsBuilder());
        string[] expectedOwners = ["node-a@1", "node-b@2"];

        await reclaimer.ReclaimAsync(expectedOwners, CancellationToken.None);

        // The reclaimer must call the batch release with CancellationToken.None (not the incoming token) so a
        // reclaim racing host shutdown still completes. Assert the exact token, not Arg.Any, to enforce that.
        await manager
            .Received(1)
            .ReleaseDeadNodeResources(
                Arg.Is<IReadOnlyCollection<string>>(owners => owners.SequenceEqual(expectedOwners)),
                Arg.Is<CancellationToken>(ct => ct == CancellationToken.None)
            );
    }

    [Fact]
    public async Task reclaim_propagates_when_release_throws_so_the_bridge_retries()
    {
        // The reclaimer must NOT swallow a failure. The shared DeadOwnerRecoveryBridge marks each owner reclaimed
        // *before* calling us and only un-marks it (→ retries on the next reconcile tick) when ReclaimAsync throws.
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReleaseDeadNodeResources(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("release boom"));
        var reclaimer = new JobsDeadOwnerReclaimer(manager, new SchedulerOptionsBuilder());

        var act = () => reclaimer.ReclaimAsync(["node-a@1"], CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
