// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.MultiTenancy;

public sealed class JobsTenancyChainPropagationTests : TestBase
{
    private static readonly DateTimeOffset _NotDueAt = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Signal workers are never started here, but the service owns a channel and a cancellation source.
    private readonly List<JobsPostCommitSignalService> _workers = [];

    private const string _Function = "chain-tenancy-fn";

    protected override ValueTask DisposeAsyncCore()
    {
        foreach (var worker in _workers)
        {
            worker.Dispose();
        }

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task two_level_chain_inherits_the_resolved_root_tenant()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var grandChild = _Job();
        var child = _Job(children: [grandChild]);
        var root = _Job(tenantId: "t1", children: [child]);

        await manager.AddAsync(root, AbortToken);

        child.TenantId.Should().Be("t1");
        grandChild.TenantId.Should().Be("t1");
    }

    [Fact]
    public async Task a_pre_set_explicit_descendant_tenant_wins_over_root_inheritance()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var grandChild = _Job();
        var child = _Job(tenantId: "t2", children: [grandChild]);
        var root = _Job(tenantId: "t1", children: [child]);

        await manager.AddAsync(root, AbortToken);

        child.TenantId.Should().Be("t2");
        // An unset grandchild inherits the ROOT's resolved tenant, not its parent's explicit value.
        grandChild.TenantId.Should().Be("t1");
    }

    [Fact]
    public async Task a_descendant_system_job_under_an_ambient_tenant_is_rejected()
    {
        var (manager, _) = _CreateManager(ambient: "t1");
        var child = _Job(isSystemJob: true);
        var root = _Job(tenantId: "t1", children: [child]);

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task a_descendant_system_job_without_an_ambient_tenant_stays_tenantless()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job(isSystemJob: true);
        var root = _Job(tenantId: "t1", children: [child]);

        await manager.AddAsync(root, AbortToken);

        child.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task each_batch_item_resolves_its_own_chain()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var firstChild = _Job();
        var secondChild = _Job();
        var first = _Job(tenantId: "t1", children: [firstChild]);
        var second = _Job(tenantId: "t2", children: [secondChild]);

        await manager.AddBatchAsync([first, second], AbortToken);

        firstChild.TenantId.Should().Be("t1");
        secondChild.TenantId.Should().Be("t2");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task a_blank_explicit_descendant_tenant_is_rejected(string blank)
    {
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job(tenantId: blank);
        var root = _Job(tenantId: "t1", children: [child]);

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task an_over_length_explicit_descendant_tenant_is_rejected()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job(tenantId: new string('x', JobsTenancyOptions.TenantIdMaxLength + 1));
        var root = _Job(tenantId: "t1", children: [child]);

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task a_batch_aggregates_tenant_validation_and_function_errors_together()
    {
        // #278: a batch that mixes an unknown-function failure with a mid-loop tenant-validation failure must
        // surface BOTH in the aggregated JobValidationException, not just the one that threw first.
        var (manager, _) = _CreateManager(ambient: null);
        var unknownFunction = new TimeJobEntity { Function = "unknown-fn", ScheduledAt = _NotDueAt };
        var blankChild = _Job(tenantId: "   ");
        var tenantFailure = _Job(tenantId: "t1", children: [blankChild]);

        var act = () => manager.AddBatchAsync([unknownFunction, tenantFailure], AbortToken);

        var exception = (await act.Should().ThrowAsync<JobValidationException>()).Which;
        exception.Errors.Should().HaveCount(2);
        exception.Errors.Should().Contain(e => e.Contains("unknown-fn", StringComparison.Ordinal));
        exception.Errors.Should().Contain(e => e.Contains("blank", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task a_failed_batch_restores_the_captured_tenant_on_the_caller_entities()
    {
        // #278: a rejected all-or-nothing batch writes nothing, so any tenant the schedule pipeline inherited
        // onto a caller entity mid-pass must be rolled back — otherwise a retry under a different ambient treats the
        // stale value as an explicit one.
        var (manager, _) = _CreateManager(ambient: null);
        var inheritedChild = _Job(); // unset tenant — inherits the root's "t1" during resolution
        var validRoot = _Job(tenantId: "t1", children: [inheritedChild]);
        var unknownFunction = new TimeJobEntity { Function = "unknown-fn", ScheduledAt = _NotDueAt };

        var act = () => manager.AddBatchAsync([validRoot, unknownFunction], AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        inheritedChild.TenantId.Should().BeNull();
        validRoot.TenantId.Should().Be("t1");
    }

    [Fact]
    public async Task a_failed_single_add_restores_the_captured_tenant_on_the_caller_entity()
    {
        // The single-add path mirrors the batch restore — a pre-persistence failure must not leave the
        // inherited tenant on the caller's entities, or a retry treats the stale value as explicit.
        var (manager, _) = _CreateManager(ambient: null);
        var inheritedChild = _Job();
        var root = _Job(tenantId: "t1", children: [inheritedChild]);
        root.Function = "unknown-fn"; // fails after the chain walk, before persistence

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        inheritedChild.TenantId.Should().BeNull();
        root.TenantId.Should().Be("t1");
    }

    [Fact]
    public async Task a_cyclic_chain_in_a_batch_is_rejected_not_hung()
    {
        // The tenant snapshot walk runs before the stamping walk's cycle validation, so it must tolerate
        // a cyclic graph (visited set) and let the stamp reject it deterministically.
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job();
        var root = _Job(tenantId: "t1", children: [child]);
        child.Children.Add(root); // cycle

        var act = () => manager.AddBatchAsync([root], AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task a_cyclic_chain_in_update_is_rejected_not_hung()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job();
        var root = _Job(tenantId: "t1", children: [child]);
        child.Children.Add(root);

        var result = await manager.UpdateAsync(root, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeOfType<JobValidationException>();

        var selfChild = _Job();
        selfChild.Children.Add(selfChild);
        var selfRoot = _Job(tenantId: "t1", children: [selfChild]);

        var selfResult = await manager.UpdateAsync(selfRoot, AbortToken);

        selfResult.IsSucceeded.Should().BeFalse();
        selfResult.Exception.Should().BeOfType<JobValidationException>();
    }

    [Fact]
    public async Task a_cyclic_chain_in_update_batch_is_rejected_not_hung()
    {
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job();
        var root = _Job(tenantId: "t1", children: [child]);
        child.Children.Add(root);

        var result = await manager.UpdateBatchAsync([root], AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeOfType<JobValidationException>();
    }

    [Fact]
    public async Task a_cyclic_chain_in_in_memory_provider_add_or_update_is_rejected_not_hung()
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7))
            .BuildServiceProvider();
        var store = new Headless.Jobs.Provider.JobsInMemoryPersistenceProvider(provider);

        var storedRoot = _Job();
        await store.AddTimeJobsAsync([storedRoot], AbortToken);

        var updateChild = _Job();
        var cyclicUpdate = _Job();
        cyclicUpdate.Id = storedRoot.Id;
        cyclicUpdate.Children.Add(updateChild);
        updateChild.Children.Add(cyclicUpdate);

        var updateAct = () => store.UpdateTimeJobsAsync([cyclicUpdate], AbortToken);
        await updateAct.Should().ThrowAsync<JobValidationException>();

        var addChild = _Job();
        var cyclicAdd = _Job(children: [addChild]);
        addChild.Children.Add(cyclicAdd);

        var addAct = () => store.AddTimeJobsAsync([cyclicAdd], AbortToken);
        await addAct.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task a_cross_tenant_descendant_is_kept_and_only_warned_by_default()
    {
        // Lateral path default at chain level: a descendant's explicit tenant differing from ambient is kept.
        var (manager, _) = _CreateManager(ambient: "t1");
        var crossChild = _Job(tenantId: "t2");
        var root = _Job(tenantId: "t1", children: [crossChild]);

        await manager.AddAsync(root, AbortToken);

        crossChild.TenantId.Should().Be("t2");
    }

    [Fact]
    public async Task a_cross_tenant_descendant_is_rejected_when_opted_in()
    {
        var (manager, _) = _CreateManager(ambient: "t1", rejectCrossTenant: true);
        var crossChild = _Job(tenantId: "t2");
        var root = _Job(tenantId: "t1", children: [crossChild]);

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        crossChild.TenantId.Should().Be("t2", "the failed add restores the caller entity's original values");
    }

    [Fact]
    public async Task a_cron_update_carrying_a_tenant_is_rejected()
    {
        // Updates bypass the schedule middleware, so the cron system-scope rule must hold on the
        // update paths too — otherwise providers diverge on whether the tenant lands.
        var (manager, persistence) = _CreateManager(ambient: null);
        var cronManager = (ICronJobManager)manager;
        var cron = new CronJobEntity
        {
            Function = _Function,
            Expression = "* * * * *",
            TenantId = "t1",
        };

        var result = await cronManager.UpdateAsync(cron, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeOfType<JobValidationException>();
        await persistence
            .DidNotReceive()
            .UpdateCronJobsAtomicallyAsync(
                Arg.Any<CronJobAtomicUpdate[]>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task update_with_a_new_unset_descendant_inherits_the_stored_root_tenant()
    {
        // #278: a descendant appended through UpdateAsync bypasses the Add path's resolution, so it must
        // inherit the STORED root tenant (immutable after schedule) even when the update payload omits the root tenant.
        var (manager, persistence) = _CreateManager(ambient: null);
        var storedRoot = _Job(tenantId: "t-stored");
        storedRoot.Id = Guid.NewGuid();
        persistence.GetTimeJobByIdAsync(storedRoot.Id, Arg.Any<CancellationToken>()).Returns(storedRoot);
        persistence.UpdateTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>()).Returns(1);

        var newChild = _Job(); // appended child, unset tenant
        var update = _Job(children: [newChild]); // payload omits the root tenant
        update.Id = storedRoot.Id;

        var result = await manager.UpdateAsync(update, AbortToken);

        result.IsSucceeded.Should().BeTrue();
        newChild.TenantId.Should().Be("t-stored");
    }

    [Fact]
    public async Task update_with_an_invalid_explicit_descendant_is_rejected_before_persistence()
    {
        // #278: an explicit but invalid (blank) descendant tenant on an update is rejected exactly like the
        // Add path, before the row is written.
        var (manager, persistence) = _CreateManager(ambient: null);
        var storedRoot = _Job(tenantId: "t-stored");
        storedRoot.Id = Guid.NewGuid();
        persistence.GetTimeJobByIdAsync(storedRoot.Id, Arg.Any<CancellationToken>()).Returns(storedRoot);

        var blankChild = _Job(tenantId: "   ");
        var update = _Job(children: [blankChild]);
        update.Id = storedRoot.Id;

        var result = await manager.UpdateAsync(update, AbortToken);

        result.IsSucceeded.Should().BeFalse();
        result.Exception.Should().BeOfType<JobValidationException>();
        await persistence.DidNotReceive().UpdateTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task update_without_children_does_no_stored_root_read()
    {
        // #278: the childless update hot path must not pay for the stored-root read the chain resolution
        // needs.
        var (manager, persistence) = _CreateManager(ambient: null);
        persistence.UpdateTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>()).Returns(1);
        var update = _Job(tenantId: "t1");
        update.Id = Guid.NewGuid();

        await manager.UpdateAsync(update, AbortToken);

        await persistence.DidNotReceive().GetTimeJobByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("leading-space")]
    [InlineData("trailing-space")]
    [InlineData("leading-tab")]
    [InlineData("nul")]
    [InlineData("newline")]
    [InlineData("high-surrogate")]
    [InlineData("low-surrogate")]
    public async Task a_chain_descendant_with_non_portable_tenant_is_rejected(string kind)
    {
        var badTenant = _BadTenant(kind);
        var (manager, _) = _CreateManager(ambient: null);
        var child = _Job(tenantId: badTenant);
        var root = _Job(tenantId: "t1", children: [child]);

        var act = () => manager.AddAsync(root, AbortToken);

        var ex = await act.Should().ThrowAsync<JobValidationException>();
        ex.Which.Message.Should().NotContain(badTenant);
    }

    [Theory]
    [InlineData("leading-space")]
    [InlineData("trailing-space")]
    [InlineData("leading-tab")]
    [InlineData("nul")]
    [InlineData("newline")]
    [InlineData("high-surrogate")]
    [InlineData("low-surrogate")]
    public async Task a_schedule_middleware_setting_a_non_portable_tenant_is_rejected_after_pipeline(string kind)
    {
        var badTenant = _BadTenant(kind);
        var (manager, _) = _CreateManager(ambient: null, mutateTenantInMiddleware: job => job.TenantId = badTenant);
        var root = _Job();

        var act = () => manager.AddAsync(root, AbortToken);

        var ex = await act.Should().ThrowAsync<JobValidationException>();
        ex.Which.Message.Should().NotContain(badTenant);
    }

    private static string _BadTenant(string kind) =>
        kind switch
        {
            "leading-space" => " acme",
            "trailing-space" => "acme ",
            "leading-tab" => "\tacme",
            "nul" => "acme\0",
            "newline" => "ac\nme",
            "high-surrogate" => "acme\uD800",
            "low-surrogate" => "acme\uDC00",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    [Theory]
    [InlineData("acme corp")]
    [InlineData("شركة-αβγ")]
    [InlineData(null)]
    public async Task valid_tenants_pass_on_chain_steps_and_schedule_middleware(string? candidate)
    {
        var tenantId = candidate ?? new string('a', JobsTenancyOptions.TenantIdMaxLength);
        var (manager, _) = _CreateManager(ambient: null, mutateTenantInMiddleware: job => job.TenantId = tenantId);
        var child = _Job(tenantId: tenantId);
        var root = _Job(children: [child]);

        await manager.AddAsync(root, AbortToken);

        root.TenantId.Should().Be(tenantId);
        child.TenantId.Should().Be(tenantId);
    }

    [Fact]
    public async Task a_schedule_middleware_giving_a_system_job_a_tenant_is_rejected_after_pipeline()
    {
        var (manager, persistence) = _CreateManager(ambient: null, mutateTenantInMiddleware: static job =>
            job.TenantId = "t1"
        );
        var root = _Job(isSystemJob: true);

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        persistence.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task a_schedule_middleware_marking_a_system_job_is_rejected_when_an_ambient_tenant_is_present()
    {
        var (manager, persistence) = _CreateManager(ambient: "t1", mutateTenantInMiddleware: static job =>
            job.IsSystemJob = true
        );
        var root = _Job();

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        persistence.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task a_schedule_middleware_setting_another_tenant_is_rejected_when_opted_in()
    {
        var (manager, persistence) = _CreateManager(
            ambient: "t1",
            rejectCrossTenant: true,
            mutateTenantInMiddleware: static job => job.TenantId = "t2"
        );
        var root = _Job(tenantId: "t1");

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        persistence.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task a_schedule_middleware_setting_another_tenant_is_kept_by_default()
    {
        var (manager, _) = _CreateManager(ambient: "t1", mutateTenantInMiddleware: static job => job.TenantId = "t2");
        var root = _Job(tenantId: "t1");

        await manager.AddAsync(root, AbortToken);

        root.TenantId.Should().Be("t2");
    }

    [Fact]
    public async Task a_schedule_middleware_removing_the_tenant_is_rejected_when_a_tenant_is_required()
    {
        var (manager, persistence) = _CreateManager(
            ambient: "t1",
            requireTenant: true,
            mutateTenantInMiddleware: static job => job.TenantId = null
        );
        var root = _Job(tenantId: "t1");

        var act = () => manager.AddAsync(root, AbortToken);

        await act.Should().ThrowAsync<MissingTenantContextException>();
        persistence.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task a_system_job_needs_no_tenant_when_a_tenant_is_required()
    {
        var (manager, _) = _CreateManager(ambient: null, requireTenant: true);
        var root = _Job(isSystemJob: true);

        await manager.AddAsync(root, AbortToken);

        root.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task update_on_a_reread_in_memory_chain_with_a_system_job_child_succeeds_under_an_ambient_tenant()
    {
        var clock = new FakeTimeProvider(_NotDueAt.AddDays(-1));
        var guidGenerator = new SequentialGuidGenerator(SequentialGuidType.Version7);
        using var providerServices = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IGuidGenerator>(guidGenerator)
            .AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" })
            .BuildServiceProvider();
        var persistence = new JobsInMemoryPersistenceProvider(providerServices);

        string? currentAmbient = null;
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(_ => currentAmbient);

        var dispatcher = Substitute.For<IJobsDispatcher>();
        dispatcher.IsEnabled.Returns(false);

        var signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            clock,
            Substitute.For<ILogger<JobsPostCommitSignalService>>()
        );
        _workers.Add(signals);

        ITimeJobManager manager = new JobsManagerFacade(
            new JobsManager(
                persistence,
                Substitute.For<IJobsHostScheduler>(),
                clock,
                guidGenerator,
                Substitute.For<IJobsNotificationHubSender>(),
                new JobsExecutionContext(),
                dispatcher,
                new CronScheduleCache(TimeZoneInfo.Utc),
                signals,
                _Registry(),
                Substitute.For<ILogger<JobsManager>>(),
                currentTenant: tenant,
                tenancyOptions: Options.Create(new JobsTenancyOptions())
            )
        );

        var child = _Job(isSystemJob: true);
        child.RunCondition = RunCondition.OnSuccess;
        var root = _Job(tenantId: "t1", children: [child]);

        var added = await manager.AddAsync(root, AbortToken);
        var loaded = (await persistence.GetTimeJobByIdAsync(added.Id, AbortToken))!;
        loaded.Children.Should().ContainSingle().Which.IsSystemJob.Should().BeFalse();

        currentAmbient = "t1";
        loaded.Description = "edited";

        var updated = await manager.UpdateAsync(loaded, AbortToken);

        updated.IsSucceeded.Should().BeTrue();
    }

    private static TimeJobEntity _Job(
        string? tenantId = null,
        bool isSystemJob = false,
        ICollection<TimeJobEntity>? children = null
    )
    {
        return new TimeJobEntity
        {
            Function = _Function,
            ScheduledAt = _NotDueAt,
            TenantId = tenantId,
            IsSystemJob = isSystemJob,
            Children = children ?? [],
        };
    }

    private (ITimeJobManager Manager, IJobPersistenceProvider Persistence) _CreateManager(
        string? ambient,
        bool rejectCrossTenant = false,
        bool requireTenant = false,
        Action<BaseJobEntity>? mutateTenantInMiddleware = null
    )
    {
        var persistence = Substitute.For<IJobPersistenceProvider>();
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(ambient);
        var dispatcher = Substitute.For<IJobsDispatcher>();
        dispatcher.IsEnabled.Returns(false);

        var signals = new JobsPostCommitSignalService(
            TestActivationBarrier.Opened(),
            TimeProvider.System,
            Substitute.For<ILogger<JobsPostCommitSignalService>>()
        );
        _workers.Add(signals);

        var manager = new JobsManager(
            persistence,
            Substitute.For<IJobsHostScheduler>(),
            TimeProvider.System,
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            Substitute.For<IJobsNotificationHubSender>(),
            new JobsExecutionContext(),
            dispatcher,
            new CronScheduleCache(TimeZoneInfo.Utc),
            signals,
            _Registry(mutateTenantInMiddleware),
            Substitute.For<ILogger<JobsManager>>(),
            currentTenant: tenant,
            tenancyOptions: Options.Create(
                new JobsTenancyOptions
                {
                    RejectCrossTenantEnqueue = rejectCrossTenant,
                    TenantContextRequired = requireTenant,
                }
            )
        );

        // These scenarios exercise ambient-tenant validation on the Add path through the autonomous facade (no
        // unit) — the "no unit of work" branch of the guarantee matrix.
        var facade = new JobsManagerFacade(manager);

        return (facade, persistence);
    }

    private static JobFunctionRegistry _Registry(Action<BaseJobEntity>? mutateTenantInMiddleware = null)
    {
        var catalog = new JobsCatalogBuilder();
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [_Function] = new JobFunctionRegistration
                {
                    CronExpression = "",
                    Priority = Headless.Jobs.JobPriority.Normal,
                    Delegate = (_, _, _) => Task.FromResult(Result.Success),
                    MaxConcurrency = 0,
                },
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [_Function] = new(_Function, null, "", Headless.Jobs.JobPriority.Normal, 0),
            }
        );

        if (mutateTenantInMiddleware is not null)
        {
            catalog.AddScheduleMiddleware(
                "test:MutateTenant",
                function: null,
                JobMiddlewarePriority.Default,
                (ctx, next, ct) =>
                {
                    mutateTenantInMiddleware(ctx.Job);
                    return next(ct);
                }
            );
        }

        return catalog.Build([], [], configuration: null, defaultFailurePolicy: FailurePolicyDefinition.None);
    }
}
