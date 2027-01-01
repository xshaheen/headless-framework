// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Tests.MultiTenancy;

namespace Tests.Culture;

public sealed class JobCulturePropagationTests : TestBase
{
    private const string _Function = "culture-fn";
    private static readonly JobFunctionDescriptor _Descriptor = new(_Function, null, "", JobPriority.Normal, 0);
    private readonly List<JobsPostCommitSignalService> _workers = [];

    protected override ValueTask DisposeAsyncCore()
    {
        foreach (var worker in _workers)
        {
            worker.Dispose();
        }

        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task schedule_middleware_captures_ambient_formatting_and_ui_culture_by_default()
    {
        var job = new TimeJobEntity { Function = _Function };

        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            await _InvokeScheduleAsync(job, propagate: true);
        }

        job.Culture.Should().Be("fr-FR");
        job.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task schedule_middleware_applies_explicit_culture_to_both_when_ui_culture_is_omitted()
    {
        var job = new TimeJobEntity { Function = _Function, Culture = "de-DE" };

        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            await _InvokeScheduleAsync(job, propagate: true);
        }

        job.Culture.Should().Be("de-DE");
        job.UICulture.Should().Be("de-DE");
    }

    [Fact]
    public async Task schedule_middleware_keeps_explicit_ui_culture_and_captures_ambient_culture_when_enabled()
    {
        var job = new TimeJobEntity { Function = _Function, UICulture = "ar-EG" };

        using (CultureHelper.Use("fr-FR", "en-US"))
        {
            await _InvokeScheduleAsync(job, propagate: true);
        }

        job.Culture.Should().Be("fr-FR");
        job.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task schedule_middleware_keeps_explicit_ui_culture_without_ambient_when_propagation_disabled()
    {
        var job = new TimeJobEntity { Function = _Function, UICulture = "ar-EG" };

        using (CultureHelper.Use("fr-FR", "en-US"))
        {
            await _InvokeScheduleAsync(job, propagate: false);
        }

        job.Culture.Should().BeNull();
        job.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task schedule_middleware_skips_ambient_capture_when_propagation_disabled()
    {
        var job = new TimeJobEntity { Function = _Function };

        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            await _InvokeScheduleAsync(job, propagate: false);
        }

        job.Culture.Should().BeNull();
        job.UICulture.Should().BeNull();
    }

    [Fact]
    public async Task schedule_middleware_skips_ambient_capture_for_system_jobs_but_honors_explicit_culture()
    {
        var ambientSystemJob = new TimeJobEntity { Function = _Function, IsSystemJob = true };
        var explicitSystemJob = new TimeJobEntity
        {
            Function = _Function,
            IsSystemJob = true,
            Culture = "es-ES",
        };

        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            await _InvokeScheduleAsync(ambientSystemJob, propagate: true);
            await _InvokeScheduleAsync(explicitSystemJob, propagate: true);
        }

        ambientSystemJob.Culture.Should().BeNull();
        ambientSystemJob.UICulture.Should().BeNull();
        explicitSystemJob.Culture.Should().Be("es-ES");
        explicitSystemJob.UICulture.Should().Be("es-ES");
    }

    [Fact]
    public async Task schedule_middleware_skips_invariant_ambient_culture()
    {
        var job = new TimeJobEntity { Function = _Function };

        using (CultureHelper.Use(CultureInfo.InvariantCulture, CultureInfo.InvariantCulture))
        {
            await _InvokeScheduleAsync(job, propagate: true);
        }

        job.Culture.Should().BeNull();
        job.UICulture.Should().BeNull();
    }

    [Fact]
    public async Task schedule_middleware_never_captures_ambient_culture_on_cron_definitions()
    {
        var cronWithoutExplicit = new CronJobEntity { Function = _Function, Expression = "0 * * * * *" };
        var cronWithExplicit = new CronJobEntity
        {
            Function = _Function,
            Expression = "0 * * * * *",
            Culture = "de-DE",
            UICulture = "ar-EG",
        };

        using (CultureHelper.Use("fr-FR", "ja-JP"))
        {
            await _InvokeScheduleAsync(cronWithoutExplicit, propagate: true);
            await _InvokeScheduleAsync(cronWithExplicit, propagate: true);
        }

        cronWithoutExplicit.Culture.Should().BeNull();
        cronWithoutExplicit.UICulture.Should().BeNull();
        cronWithExplicit.Culture.Should().Be("de-DE");
        cronWithExplicit.UICulture.Should().Be("ar-EG");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" fr-FR")]
    [InlineData("not-a-real-culture-zzzz")]
    public async Task schedule_middleware_rejects_invalid_explicit_culture_tags(string invalidTag)
    {
        var job = new TimeJobEntity { Function = _Function, Culture = invalidTag };

        var act = () => _InvokeScheduleAsync(job, propagate: false);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task schedule_middleware_rejects_over_length_explicit_culture_tag()
    {
        var job = new TimeJobEntity
        {
            Function = _Function,
            UICulture = new string('a', JobContract.CultureMaxLength + 1),
        };

        var act = () => _InvokeScheduleAsync(job, propagate: false);

        await act.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task execute_middleware_restores_split_cultures_and_reverts_after_completion()
    {
        var middleware = new CultureRestoreExecuteMiddleware();
        string? observedCulture = null;
        string? observedUICulture = null;

        using (CultureHelper.Use("en-US", "en-GB"))
        {
            (
                await middleware.InvokeAsync(
                    _ExecuteContext("fr-FR", "ar-EG"),
                    _ =>
                    {
                        observedCulture = CultureInfo.CurrentCulture.Name;
                        observedUICulture = CultureInfo.CurrentUICulture.Name;
                        return ValueTask.FromResult(Result.Success);
                    },
                    AbortToken
                )
            ).ThrowIfFailed();

            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-GB");
        }

        observedCulture.Should().Be("fr-FR");
        observedUICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task execute_middleware_leaves_ambient_untouched_when_no_culture_stored()
    {
        var middleware = new CultureRestoreExecuteMiddleware();
        string? observedCulture = null;
        string? observedUICulture = null;

        using (CultureHelper.Use("es-ES", "it-IT"))
        {
            (
                await middleware.InvokeAsync(
                    _ExecuteContext(null, null),
                    _ =>
                    {
                        observedCulture = CultureInfo.CurrentCulture.Name;
                        observedUICulture = CultureInfo.CurrentUICulture.Name;
                        return ValueTask.FromResult(Result.Success);
                    },
                    AbortToken
                )
            ).ThrowIfFailed();
        }

        observedCulture.Should().Be("es-ES");
        observedUICulture.Should().Be("it-IT");
    }

    [Fact]
    public async Task execute_middleware_reverts_culture_when_handler_throws_or_cancels()
    {
        var middleware = new CultureRestoreExecuteMiddleware();

        using (CultureHelper.Use("en-US", "en-GB"))
        {
            var faultAct = () =>
                middleware
                    .InvokeAsync(
                        _ExecuteContext("fr-FR", "ar-EG"),
                        _ => ValueTask.FromException<Result>(new InvalidOperationException("boom")),
                        AbortToken
                    )
                    .AsTask();

            await faultAct.Should().ThrowAsync<InvalidOperationException>();
            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-GB");

            var cancelAct = () =>
                middleware
                    .InvokeAsync(
                        _ExecuteContext("de-DE", "ja-JP"),
                        _ => ValueTask.FromCanceled<Result>(new CancellationToken(canceled: true)),
                        AbortToken
                    )
                    .AsTask();

            await cancelAct.Should().ThrowAsync<OperationCanceledException>();
            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-GB");
        }
    }

    [Fact]
    public async Task execute_middleware_falls_back_to_host_culture_and_logs_warning_for_invalid_stored_tag()
    {
        var logger = Substitute.For<ILogger<CultureRestoreExecuteMiddleware>>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        var middleware = new CultureRestoreExecuteMiddleware(logger);
        string? observedCulture = null;
        string? observedUICulture = null;

        using (CultureHelper.Use("en-US", "en-GB"))
        {
            (
                await middleware.InvokeAsync(
                    _ExecuteContext("not-a-valid-culture-zzz", "ar-EG"),
                    _ =>
                    {
                        observedCulture = CultureInfo.CurrentCulture.Name;
                        observedUICulture = CultureInfo.CurrentUICulture.Name;
                        return ValueTask.FromResult(Result.Success);
                    },
                    AbortToken
                )
            ).ThrowIfFailed();
        }

        observedCulture.Should().Be("en-US");
        observedUICulture.Should().Be("ar-EG");
        logger.ReceivedWithAnyArgs(1).Log<object>(default, default, default!, default, default!);
    }

    [Fact]
    public void scheduling_policy_rejects_culture_and_ui_culture_as_startup_defaults()
    {
        var withCulture = () => JobOptionsRules.Snapshot(new JobOptions { Culture = "fr-FR" });
        var withUICulture = () => JobOptionsRules.Snapshot(new JobOptions { UICulture = "ar-EG" });

        withCulture.Should().Throw<ArgumentException>();
        withUICulture.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task execution_task_handler_restores_culture_for_legacy_delegate_and_failure_callbacks()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JobLeaseRenewalResult.Active));
        manager
            .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));
        manager
            .IsTimeJobCancellationRequestedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(false));

        (string Culture, string UICulture)? observedInDelegate = null;
        (string? ContextCulture, string? ContextUICulture)? observedContext = null;
        (string Culture, string UICulture)? observedInExceptionHandler = null;
        (string Culture, string UICulture)? observedInExhausted = null;

        var services = new ServiceCollection();
        services.AddSingleton<IJobExceptionHandler>(
            new CapturingExceptionHandler(() =>
                observedInExceptionHandler = (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name)
            )
        );
        await using var serviceProvider = services.BuildServiceProvider();

        var retryOptions = new JobsRetryOptions
        {
            OnExhausted = (_, _) =>
            {
                observedInExhausted = (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name);
                return Task.CompletedTask;
            },
        };

        var handler = new JobsExecutionTaskHandler(
            serviceProvider,
            TimeProvider.System,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            JobFunctionRegistryBuilder.Build([], [], []),
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(JobFunctionRegistryBuilder.Build([], [], [])),
            retryOptions
        );

        var job = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = "failing-culture-fn",
            Type = JobType.TimeJob,
            ScheduledAt = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero),
            Retries = 0,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            Culture = "fr-FR",
            UICulture = "ar-EG",
            CachedDelegate = (_, ctx, _) =>
            {
                observedInDelegate = (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name);
                observedContext = (ctx.Culture, ctx.UICulture);
                return Task.FromException<Result>(new InvalidOperationException("boom"));
            },
        };

        using (CultureHelper.Use("en-US", "en-GB"))
        {
            await handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: AbortToken);

            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-GB");
        }

        observedInDelegate.Should().Be(("fr-FR", "ar-EG"));
        observedContext.Should().Be(("fr-FR", "ar-EG"));
        observedInExceptionHandler.Should().Be(("fr-FR", "ar-EG"));
        observedInExhausted.Should().Be(("fr-FR", "ar-EG"));
    }

    [Fact]
    public async Task chain_descendants_inherit_root_culture_respect_overrides_and_restore_on_failed_batch()
    {
        var (manager, _) = _CreateManager();
        var grandChild = _Job();
        var overrideChild = _Job(culture: "de-DE", children: [grandChild]);
        var inheritedChild = _Job();
        var root = _Job(culture: "fr-FR", uiCulture: "ar-EG", children: [inheritedChild, overrideChild]);

        await manager.AddAsync(root, AbortToken);

        inheritedChild.Culture.Should().Be("fr-FR");
        inheritedChild.UICulture.Should().Be("ar-EG");
        overrideChild.Culture.Should().Be("de-DE");
        overrideChild.UICulture.Should().Be("de-DE");
        grandChild.Culture.Should().Be("fr-FR");
        grandChild.UICulture.Should().Be("ar-EG");

        // Failed batch must roll back inherited cultures on caller entities.
        var rollbackChild = _Job();
        var validRoot = _Job(culture: "fr-FR", uiCulture: "ar-EG", children: [rollbackChild]);
        var invalidRoot = new TimeJobEntity
        {
            Function = "unknown-fn",
            ScheduledAt = new DateTimeOffset(2026, 7, 26, 13, 0, 0, TimeSpan.Zero),
        };

        var act = () => manager.AddBatchAsync([validRoot, invalidRoot], AbortToken);

        await act.Should().ThrowAsync<JobValidationException>();
        rollbackChild.Culture.Should().BeNull();
        rollbackChild.UICulture.Should().BeNull();
    }

    [Fact]
    public async Task update_with_appended_descendant_inherits_stored_root_culture()
    {
        var (manager, persistence) = _CreateManager();
        var storedRoot = _Job(culture: "fr-FR", uiCulture: "ar-EG");
        storedRoot.Id = Guid.NewGuid();
        persistence.GetTimeJobByIdAsync(storedRoot.Id, Arg.Any<CancellationToken>()).Returns(storedRoot);
        persistence.UpdateTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>()).Returns(1);

        var appendedChild = _Job();
        var update = _Job(children: [appendedChild]);
        update.Id = storedRoot.Id;

        var result = await manager.UpdateAsync(update, AbortToken);

        result.IsSucceeded.Should().BeTrue();
        appendedChild.Culture.Should().Be("fr-FR");
        appendedChild.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task cron_update_validates_explicit_culture_and_never_captures_ambient_culture()
    {
        var (manager, persistence) = _CreateManager();
        var cronManager = (ICronJobManager)manager;

        var invalidCron = new CronJobEntity
        {
            Function = _Function,
            Expression = "* * * * *",
            Culture = "not-a-valid-culture-zzz",
        };

        var invalidResult = await cronManager.UpdateAsync(invalidCron, AbortToken);

        invalidResult.IsSucceeded.Should().BeFalse();
        invalidResult.Exception.Should().BeOfType<JobValidationException>();
        await persistence
            .DidNotReceive()
            .UpdateCronJobsAtomicallyAsync(
                Arg.Any<CronJobAtomicUpdate[]>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>()
            );

        // Valid single and batch cron updates with null cultures never capture ambient culture.
        CronJobAtomicUpdate[]? capturedSingle = null;
        CronJobAtomicUpdate[]? capturedBatch = null;
        var singleCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Expression = "0 */5 * * * *",
        };
        var batchCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Expression = "0 */10 * * * *",
        };
        persistence.GetCronJobByIdAsync(singleCron.Id, Arg.Any<CancellationToken>()).Returns(singleCron);
        persistence
            .GetCronJobsAsync(
                Arg.Any<System.Linq.Expressions.Expression<Func<CronJobEntity, bool>>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns([batchCron]);
        persistence
            .UpdateCronJobsAtomicallyAsync(
                Arg.Any<CronJobAtomicUpdate[]>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var updates = call.Arg<CronJobAtomicUpdate[]>();
                if (updates.Length == 1 && updates[0].Definition.Id == singleCron.Id)
                {
                    capturedSingle = updates;
                }
                else
                {
                    capturedBatch = updates;
                }

                return Task.FromResult<CronJobEntity[]?>([.. updates.Select(u => u.Definition)]);
            });

        using (CultureHelper.Use("fr-FR", "ja-JP"))
        {
            (await cronManager.UpdateAsync(singleCron, AbortToken)).IsSucceeded.Should().BeTrue();
            (await cronManager.UpdateBatchAsync([batchCron], AbortToken)).IsSucceeded.Should().BeTrue();
        }

        capturedSingle.Should().ContainSingle();
        capturedSingle![0].Definition.Culture.Should().BeNull();
        capturedSingle[0].Definition.UICulture.Should().BeNull();
        capturedBatch.Should().ContainSingle();
        capturedBatch![0].Definition.Culture.Should().BeNull();
        capturedBatch[0].Definition.UICulture.Should().BeNull();
    }

    [Fact]
    public async Task in_memory_seed_reconcile_persists_and_updates_cron_culture_without_capturing_ambient()
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        var services = new ServiceCollection();
        services.AddHeadlessGuidGenerator();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a@incarnation" });
        await using var serviceProvider = services.BuildServiceProvider();
        var provider = new JobsInMemoryPersistenceProvider(serviceProvider);

        // Null-culture seed definition never captures ambient culture.
        var uncultured = CronSeedDefinition.ForCronFunction(
            owner: "billing-app",
            function: "uncultured-fn",
            expression: "0 */5 * * * *",
            onMissedRun: MissedRunPolicy.Coalesce,
            missedRunGraceSeconds: JobsRecoveryDefaults.MissedRunGraceSeconds,
            onOverlap: CronOverlapPolicy.Allow
        );

        var initial = CronSeedDefinition.ForCronFunction(
            owner: "billing-app",
            function: _Function,
            expression: "0 */5 * * * *",
            onMissedRun: MissedRunPolicy.Coalesce,
            missedRunGraceSeconds: JobsRecoveryDefaults.MissedRunGraceSeconds,
            onOverlap: CronOverlapPolicy.Allow,
            timeZoneId: null,
            contractVersion: JobContract.InitialVersion,
            culture: "fr-FR",
            uiCulture: "ar-EG"
        );

        using (CultureHelper.Use("es-ES", "ja-JP"))
        {
            await provider.MigrateDefinedCronJobsAsync("billing-app", [uncultured, initial], AbortToken);
        }

        var storedUncultured = (await provider.GetCronJobByIdAsync(uncultured.Id, AbortToken))!;
        storedUncultured.Culture.Should().BeNull();
        storedUncultured.UICulture.Should().BeNull();

        var stored = (await provider.GetCronJobByIdAsync(initial.Id, AbortToken))!;
        stored.Culture.Should().Be("fr-FR");
        stored.UICulture.Should().Be("ar-EG");

        // Advance schedule position and attach a pending occurrence; a culture-only seed edit must keep both intact.
        var reconciledAt = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        var nextDue = new DateTimeOffset(2026, 7, 26, 12, 5, 0, TimeSpan.Zero);
        stored.ReconciledThrough = reconciledAt;
        stored.NextDueAt = nextDue;
        await provider.UpdateCronJobsAsync([stored], AbortToken);
        var revisionBefore = (await provider.GetCronJobByIdAsync(initial.Id, AbortToken))!.ScheduleRevision;

        var pendingOccurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = initial.Id,
            ScheduledAt = nextDue,
            Status = JobStatus.Idle,
            Culture = stored.Culture,
            UICulture = stored.UICulture,
        };
        await provider.InsertCronJobOccurrencesAsync([pendingOccurrence], AbortToken);

        // Changing attribute culture updates in place without bumping ScheduleRevision or resetting schedule position.
        var updated = CronSeedDefinition.ForCronFunction(
            owner: "billing-app",
            function: _Function,
            expression: "0 */5 * * * *",
            onMissedRun: MissedRunPolicy.Coalesce,
            missedRunGraceSeconds: JobsRecoveryDefaults.MissedRunGraceSeconds,
            onOverlap: CronOverlapPolicy.Allow,
            timeZoneId: null,
            contractVersion: JobContract.InitialVersion,
            culture: "de-DE",
            uiCulture: "de-DE"
        );

        await provider.MigrateDefinedCronJobsAsync("billing-app", [uncultured, updated], AbortToken);

        var refreshed = (await provider.GetCronJobByIdAsync(initial.Id, AbortToken))!;
        refreshed.Culture.Should().Be("de-DE");
        refreshed.UICulture.Should().Be("de-DE");
        refreshed.ScheduleRevision.Should().Be(revisionBefore);
        refreshed.ReconciledThrough.Should().Be(reconciledAt);
        refreshed.NextDueAt.Should().Be(nextDue);
        var occurrenceAfter = (
            await provider.GetAllCronJobOccurrencesAsync(x => x.Id == pendingOccurrence.Id, AbortToken)
        ).Single();
        occurrenceAfter.Status.Should().Be(JobStatus.Idle);
    }

    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("ar-SA-u-ca-gregory", null)]
    public async Task scheduling_never_fails_because_of_the_ambient_culture(string ambient, string? expected)
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        services.AddHeadlessJobs(options => options.AddModule<WiredCultureJobsModule>());
        await using var sp = services.BuildServiceProvider();
        var scheduler = sp.GetRequiredService<IJobScheduler>();
        var store = sp.GetRequiredService<IJobPersistenceProvider>();

        Guid jobId;
        using (CultureHelper.Use(ambient))
        {
            jobId = await scheduler.ScheduleAsync<WiredCultureJob>(now.AddHours(1), AbortToken);
        }

        var persisted = (await store.GetTimeJobByIdAsync(jobId, AbortToken))!;
        persisted.Culture.Should().Be(expected);
        persisted.UICulture.Should().Be(expected);
    }

    [Fact]
    public async Task add_headless_jobs_wires_schedule_and_execute_culture_middlewares_and_in_memory_round_trip()
    {
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(now);
        (string Culture, string UICulture, string? ContextCulture, string? ContextUICulture)? observed = null;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(fakeTime);
        services.AddSingleton<Action<JobContext>>(ctx =>
            observed = (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name, ctx.Culture, ctx.UICulture)
        );
        services.AddHeadlessJobs(options =>
        {
            options.AddModule<WiredCultureJobsModule>();
        });

        await using var sp = services.BuildServiceProvider();
        var scheduler = sp.GetRequiredService<IJobScheduler>();
        var store = sp.GetRequiredService<IJobPersistenceProvider>();
        var handler = sp.GetRequiredService<JobsExecutionTaskHandler>();

        Guid jobId;
        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            jobId = await scheduler.ScheduleAsync<WiredCultureJob>(now.AddHours(1), AbortToken);
        }

        var persisted = (await store.GetTimeJobByIdAsync(jobId, AbortToken))!;
        persisted.Culture.Should().Be("fr-FR");
        persisted.UICulture.Should().Be("ar-EG");

        // Ordinary update must preserve the scheduling culture in the in-memory store too.
        persisted.Description = "edited";
        persisted.Culture = "de-DE";
        persisted.UICulture = "ja-JP";
        (await store.UpdateTimeJobsAsync([persisted], AbortToken)).Should().Be(1);
        var afterEdit = (await store.GetTimeJobByIdAsync(jobId, AbortToken))!;
        afterEdit.Culture.Should().Be("fr-FR");
        afterEdit.UICulture.Should().Be("ar-EG");

        var summary = (await store.GetJobRunAsync(jobId, AbortToken))!;
        summary.Culture.Should().Be("fr-FR");
        summary.UICulture.Should().Be("ar-EG");

        // Claim and execute through the real DI-wired middleware pipeline under a different host culture.
        fakeTime.Advance(TimeSpan.FromHours(1));
        var claimed = (await store.AcquireImmediateTimeJobsAsync([jobId], AbortToken)).Should().ContainSingle().Subject;
        claimed.Culture.Should().Be("fr-FR");
        claimed.UICulture.Should().Be("ar-EG");

        var state = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            Type = JobType.TimeJob,
            ScheduledAt = claimed.ScheduledAt ?? now,
            Status = claimed.Status,
            ClaimOwner = claimed.Lease.Holder,
            ClaimGeneration = claimed.Lease.Generation,
            Culture = claimed.Culture,
            UICulture = claimed.UICulture,
        };
        JobsExecutionContext.CacheFunctionReferences(state, sp.GetRequiredService<JobFunctionRegistry>());

        using (CultureHelper.Use("en-US", "en-GB"))
        {
            await handler.ExecuteTaskAsync(state, isDue: false, cancellationToken: AbortToken);

            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-GB");
        }

        state.LeaseLost.Should().BeFalse();
        observed.Should().Be(("fr-FR", "ar-EG", "fr-FR", "ar-EG"));

        // RecurringJobOptions explicit culture reaches the in-memory cron store without ambient capture.
        Guid cronId;
        using (CultureHelper.Use("es-ES", "ja-JP"))
        {
            cronId = await scheduler.ScheduleRecurringAsync<WiredCultureJob>(
                "0 */5 * * * *",
                new RecurringJobOptions { Culture = "de-DE", UICulture = "ar-EG" },
                AbortToken
            );
        }

        var storedCron = (await store.GetCronJobByIdAsync(cronId, AbortToken))!;
        storedCron.Culture.Should().Be("de-DE");
        storedCron.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task in_memory_provider_isolates_stored_culture_from_caller_entity_mutations_and_updates()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(fakeTime);
        services.AddHeadlessJobs(options =>
        {
            options.AddModule<WiredCultureJobsModule>();
        });
        services.AddSingleton<Action<JobContext>>(_ => { });

        await using var sp = services.BuildServiceProvider();
        var manager = sp.GetRequiredService<ITimeJobManager>();
        var store = sp.GetRequiredService<IJobPersistenceProvider>();

        var entity = new TimeJobEntity
        {
            Function = "culture.wired",
            ScheduledAt = fakeTime.GetUtcNow().AddMinutes(10),
            Culture = "fr-FR",
            UICulture = "ar-EG",
        };
        var added = await manager.AddAsync(entity, AbortToken);
        added.Id.Should().NotBeEmpty();

        // Mutating the caller's original entity must not change stored culture either immediately or on UpdateAsync.
        entity.Culture = "de-DE";
        entity.UICulture = "ja-JP";

        var beforeUpdate = (await store.GetTimeJobByIdAsync(entity.Id, AbortToken))!;
        beforeUpdate.Culture.Should().Be("fr-FR");
        beforeUpdate.UICulture.Should().Be("ar-EG");

        var updateResult = await manager.UpdateAsync(entity, AbortToken);
        updateResult.IsSucceeded.Should().BeTrue();

        var afterUpdate = (await store.GetTimeJobByIdAsync(entity.Id, AbortToken))!;
        afterUpdate.Culture.Should().Be("fr-FR");
        afterUpdate.UICulture.Should().Be("ar-EG");

        fakeTime.Advance(TimeSpan.FromHours(1));
        var claimed = (await store.AcquireImmediateTimeJobsAsync([entity.Id], AbortToken))
            .Should()
            .ContainSingle()
            .Subject;
        claimed.Culture.Should().Be("fr-FR");
        claimed.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task post_pipeline_validation_rejects_invalid_culture_set_by_application_schedule_middleware()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(fakeTime);
        services.AddSingleton<CorruptingCultureScheduleMiddleware>();
        services.AddHeadlessJobs(options =>
        {
            options.AddModule<WiredCultureWithCorruptingMiddlewareModule>();
        });
        services.AddSingleton<Action<JobContext>>(_ => { });

        await using var sp = services.BuildServiceProvider();
        var manager = sp.GetRequiredService<ITimeJobManager>();
        var cronManager = sp.GetRequiredService<ICronJobManager>();

        var addTime = () =>
            manager.AddAsync(
                new TimeJobEntity { Function = "culture.wired", ScheduledAt = fakeTime.GetUtcNow().AddMinutes(10) },
                AbortToken
            );
        await addTime.Should().ThrowAsync<JobValidationException>();

        var addCron = () =>
            cronManager.AddAsync(
                new CronJobEntity { Function = "culture.wired", Expression = "0 */5 * * * *" },
                AbortToken
            );
        await addCron.Should().ThrowAsync<JobValidationException>();
    }

    [Fact]
    public async Task system_chain_descendant_with_explicit_ui_culture_does_not_inherit_root_formatting_culture()
    {
        var (manager, persistence) = _CreateManager();
        TimeJobEntity? persisted = null;
        persistence
            .AddTimeJobsAsync(Arg.Any<TimeJobEntity[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                persisted = call.Arg<TimeJobEntity[]>()[0];
                return Task.FromResult(1);
            });

        var child = _Job(culture: null, uiCulture: "ar-EG");
        child.IsSystemJob = true;
        var root = _Job(culture: "fr-FR", uiCulture: "fr-FR", children: [child]);

        var added = await manager.AddAsync(root, AbortToken);

        added.Should().NotBeNull();
        persisted.Should().NotBeNull();
        var storedChild = persisted!.Children.Should().ContainSingle().Subject;
        storedChild.Culture.Should().BeNull();
        storedChild.UICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task regional_icu_cultures_ar_001_and_en_ae_round_trip_and_und_is_rejected()
    {
        var job = _Job();
        using (CultureHelper.Use("ar-001", "en-AE"))
        {
            await _InvokeScheduleAsync(job, propagate: true);
        }

        job.Culture.Should().Be("ar-001");
        job.UICulture.Should().Be("en-AE");

        var executeMiddleware = new CultureRestoreExecuteMiddleware();
        string? observedCulture = null;
        string? observedUICulture = null;
        using (CultureHelper.Use("en-US", "en-US"))
        {
            (
                await executeMiddleware.InvokeAsync(
                    _ExecuteContext(job.Culture, job.UICulture),
                    _ =>
                    {
                        observedCulture = CultureInfo.CurrentCulture.Name;
                        observedUICulture = CultureInfo.CurrentUICulture.Name;
                        return ValueTask.FromResult(Result.Success);
                    },
                    AbortToken
                )
            ).ThrowIfFailed();
        }

        observedCulture.Should().Be("ar-001");
        observedUICulture.Should().Be("en-AE");

        var invalidUnd = _Job(culture: "und");
        var act = () => _InvokeScheduleAsync(invalidUnd, propagate: true);
        await act.Should().ThrowAsync<JobValidationException>();
    }

    private sealed class CorruptingCultureScheduleMiddleware : IJobScheduleMiddleware
    {
        public ValueTask InvokeAsync(
            JobScheduleContext context,
            JobScheduleNext next,
            CancellationToken cancellationToken
        )
        {
            context.Job.Culture = "invalid!";
            return next(cancellationToken);
        }
    }

    private sealed class WiredCultureWithCorruptingMiddlewareModule : IJobsModule
    {
        public static void Register(JobsCatalogBuilder catalog)
        {
            WiredCultureJobsModule.Register(catalog);
            catalog.AddScheduleMiddleware(
                "test:CorruptingCultureScheduleMiddleware",
                function: null,
                JobMiddlewarePriority.Default,
                static (ctx, next, ct) =>
                    ctx.Services.GetRequiredService<CorruptingCultureScheduleMiddleware>().InvokeAsync(ctx, next, ct)
            );
        }
    }

    private sealed class WiredCultureJob(Action<JobContext> onExecute) : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        {
            onExecute(context);
            return ValueTask.FromResult(Result.Success);
        }
    }

    private sealed class WiredCultureJobsModule : IJobsModule
    {
        public static void Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    ["culture.wired"] = new()
                    {
                        CronExpression = "",
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (sp, ctx, ct) =>
                            ActivatorUtilities.CreateInstance<WiredCultureJob>(sp).ExecuteAsync(ctx, ct).AsTask(),
                        MaxConcurrency = 0,
                        JobType = typeof(WiredCultureJob),
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    ["culture.wired"] = new("culture.wired", null, "", JobPriority.Normal, 0),
                }
            );
        }
    }

    private async Task _InvokeScheduleAsync(BaseJobEntity job, bool propagate)
    {
        var middleware = new CulturePropagationScheduleMiddleware(
            new SchedulerOptionsBuilder { PropagateCulture = propagate }
        );
        var context = new JobScheduleContext(_Descriptor, job, NullServiceProvider.Instance);

        await middleware.InvokeAsync(context, _ => ValueTask.CompletedTask, AbortToken);
    }

    private static JobExecuteContext _ExecuteContext(string? culture, string? uiCulture)
    {
        var execution = new JobExecutionState
        {
            FunctionName = _Function,
            Culture = culture,
            UICulture = uiCulture,
        };
        var functionContext = new JobContext
        {
            FunctionName = _Function,
            Culture = culture,
            UICulture = uiCulture,
        };

        return new JobExecuteContext(_Descriptor, execution, functionContext, attempt: 0, NullServiceProvider.Instance);
    }

    private static TimeJobEntity _Job(
        string? culture = null,
        string? uiCulture = null,
        ICollection<TimeJobEntity>? children = null
    )
    {
        return new TimeJobEntity
        {
            Function = _Function,
            ScheduledAt = new DateTimeOffset(2026, 7, 26, 13, 0, 0, TimeSpan.Zero),
            Culture = culture,
            UICulture = uiCulture,
            Children = children ?? [],
        };
    }

    private (ITimeJobManager Manager, IJobPersistenceProvider Persistence) _CreateManager()
    {
        var persistence = Substitute.For<IJobPersistenceProvider>();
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
            JobFunctionRegistryBuilder.Build(
                [
                    new KeyValuePair<string, JobFunctionRegistration>(
                        _Function,
                        new JobFunctionRegistration
                        {
                            CronExpression = "",
                            FailurePolicy = static () => new NoRetryFailurePolicy(),
                            Priority = JobPriority.Normal,
                            Delegate = (_, _, _) => Task.FromResult(Result.Success),
                            MaxConcurrency = 0,
                        }
                    ),
                ],
                [],
                []
            ),
            Substitute.For<ILogger<JobsManager>>()
        );

        return (new JobsManagerFacade(manager), persistence);
    }

    private sealed class CapturingExceptionHandler(Action onHandle) : IJobExceptionHandler
    {
        public Task HandleExceptionAsync(
            Exception exception,
            Guid jobId,
            JobType jobType,
            CancellationToken cancellationToken = default
        )
        {
            onHandle();
            return Task.CompletedTask;
        }

        public Task HandleCanceledExceptionAsync(
            Exception exception,
            Guid jobId,
            JobType jobType,
            CancellationToken cancellationToken = default
        )
        {
            return Task.CompletedTask;
        }
    }
}
