// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Checks;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Coordination;
using Headless.Jobs.Dispatcher;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Jobs.Temps;
using Headless.MultiTenancy;
using Headless.Reliability;
using Headless.Serializer;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Jobs;

/// <summary>
/// Registration entry point for the Jobs subsystem. <c>AddHeadlessJobs</c> composes the scheduler,
/// managers, background services, and the per-host <see cref="JobsRequestSerializationOptions"/> from a
/// single <see cref="JobsOptionsBuilder{TTimeJob,TCronJob}"/> callback.
/// </summary>
public static class SetupJobs
{
    /// <summary>
    /// Registers the Jobs subsystem using the default <see cref="TimeJobEntity"/> and
    /// <see cref="CronJobEntity"/> entity types. Equivalent to
    /// <c>AddHeadlessJobs&lt;TimeJobEntity, CronJobEntity&gt;(optionsBuilder)</c>.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <param name="optionsBuilder">
    /// Optional callback that configures the Jobs subsystem (operational store, scheduler, retries,
    /// request serialization, dashboard, discovery). When omitted, in-memory defaults are used.
    /// </param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessJobs(
        this IServiceCollection services,
        Action<JobsOptionsBuilder<TimeJobEntity, CronJobEntity>>? optionsBuilder = null
    )
    {
        return services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>(optionsBuilder);
    }

    /// <summary>
    /// Registers an in-memory <see cref="JobStateObserver"/> as both itself and an <see cref="IJobStateObserver"/>,
    /// enabling tests to await committed job status transitions without polling the backing store.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddJobStateObserver(this IServiceCollection services)
    {
        Argument.IsNotNull(services);

        services.TryAddSingleton<JobStateObserver>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IJobStateObserver, JobStateObserver>(static sp =>
                sp.GetRequiredService<JobStateObserver>()
            )
        );

        return services;
    }

    /// <summary>
    /// Registers the Jobs subsystem with application-specific time and cron job entity types: managers,
    /// the <c>IJobScheduler</c> facade, background services (unless disabled), the in-memory persistence
    /// default (replaced by durable providers such as <c>UseEntityFramework</c>), and the per-host
    /// <see cref="JobsRequestSerializationOptions"/> singleton. Generated modules added inside
    /// <paramref name="optionsBuilder"/> with <c>AddModule</c>, or contributed with <c>services.ConfigureJobs(...)</c>
    /// before or after this call, register into this host's own catalog, which freezes when the host's job registry is
    /// first resolved.
    /// </summary>
    /// <typeparam name="TTimeJob">The application's concrete time job entity type.</typeparam>
    /// <typeparam name="TCronJob">The application's concrete cron job entity type.</typeparam>
    /// <param name="services">The service collection to register into.</param>
    /// <param name="optionsBuilder">
    /// Optional callback that configures the Jobs subsystem (operational store, scheduler, retries,
    /// request serialization, dashboard, discovery). When omitted, in-memory defaults are used.
    /// </param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessJobs<TTimeJob, TCronJob>(
        this IServiceCollection services,
        Action<JobsOptionsBuilder<TTimeJob, TCronJob>>? optionsBuilder = null
    )
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
        where TCronJob : CronJobEntity, new()
    {
        var tickerExecutionContext = new JobsExecutionContext();
        var schedulerOptionsBuilder = new SchedulerOptionsBuilder();
        var optionInstance = new JobsOptionsBuilder<TTimeJob, TCronJob>(
            tickerExecutionContext,
            schedulerOptionsBuilder,
            services
        );
        optionsBuilder?.Invoke(optionInstance);
        var schedulingPolicies = optionInstance.FreezeSchedulingPolicies();
        var runOnly = optionInstance.FreezeRunOnly();
        var defaultFailurePolicy = optionInstance.FreezeDefaultFailurePolicy();
        var defaultTimeout = optionInstance.FreezeDefaultTimeout();
        services.AddSingleton(provider =>
        {
            var registry = provider.GetRequiredService<JobFunctionRegistry>();
            var policies = schedulingPolicies.WithRegistry(registry);
            policies.Validate(registry);
            return policies;
        });

        // A claim's lease expires at the database clock plus LeaseDuration; a non-positive duration would write a
        // lease that is already expired, defeating duplicate-suppression entirely.
        Ensure.True(
            schedulerOptionsBuilder.LeaseDuration > TimeSpan.Zero,
            "SchedulerOptionsBuilder.LeaseDuration must be greater than TimeSpan.Zero."
        );
        // .NET timers reject finite durations above uint.MaxValue - 1 milliseconds (~49.71 days).
        var maxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

        // A zero or negative wait makes the fallback loop spin on the store, or stops the host when the timer refuses it.
        Ensure.True(
            schedulerOptionsBuilder.FallbackIntervalChecker > TimeSpan.Zero
                && schedulerOptionsBuilder.FallbackIntervalChecker <= maxTimerInterval,
            $"SchedulerOptionsBuilder.FallbackIntervalChecker must be greater than zero and at most {maxTimerInterval}."
        );
        Ensure.True(
            schedulerOptionsBuilder.DeadNodeReconcileInterval is not { } reconcileInterval
                || reconcileInterval > TimeSpan.Zero,
            "SchedulerOptionsBuilder.DeadNodeReconcileInterval must be greater than zero when it is set."
        );
        _ = schedulerOptionsBuilder.ResolveLeaseRenewalInterval();
        _ = schedulerOptionsBuilder.ResolveCancellationObservationInterval();
        Ensure.True(
            schedulerOptionsBuilder.ProgressReportInterval > TimeSpan.Zero
                && schedulerOptionsBuilder.ProgressReportInterval <= maxTimerInterval,
            $"SchedulerOptionsBuilder.ProgressReportInterval must be greater than TimeSpan.Zero and at most {maxTimerInterval}."
        );
        Ensure.True(
            schedulerOptionsBuilder.IdleWorkerTimeOut > TimeSpan.Zero
                && schedulerOptionsBuilder.IdleWorkerTimeOut <= maxTimerInterval,
            $"SchedulerOptionsBuilder.IdleWorkerTimeOut must be greater than TimeSpan.Zero and at most {maxTimerInterval}."
        );
        Ensure.True(
            optionInstance.RegisterStartupInitializer || !optionInstance.RegisterBackgroundServices,
            "DisableStartupInitialization() requires DisableBackgroundServices(): the scheduler dispatches only after the "
                + "startup fingerprint drain, and a durable claim stamps the node identity registered at startup."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxConcurrency > 0,
            "SchedulerOptionsBuilder.MaxConcurrency must be greater than zero."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxLongRunningConcurrency > 0,
            "SchedulerOptionsBuilder.MaxLongRunningConcurrency must be greater than zero."
        );
        Ensure.True(
            schedulerOptionsBuilder.DefaultMissedRunPolicy is MissedRunPolicy.Coalesce or MissedRunPolicy.Skip,
            "SchedulerOptionsBuilder.DefaultMissedRunPolicy must be a defined MissedRunPolicy value."
        );
        Ensure.True(
            schedulerOptionsBuilder.DefaultMissedRunGraceSeconds > 0,
            "SchedulerOptionsBuilder.DefaultMissedRunGraceSeconds must be greater than zero."
        );
        Ensure.True(
            schedulerOptionsBuilder.DefaultOverlapPolicy is CronOverlapPolicy.Allow or CronOverlapPolicy.Skip,
            "SchedulerOptionsBuilder.DefaultOverlapPolicy must be a defined CronOverlapPolicy value."
        );
        Ensure.True(
            schedulerOptionsBuilder.FingerprintSweepInterval > TimeSpan.Zero
                && schedulerOptionsBuilder.FingerprintSweepInterval <= maxTimerInterval,
            $"SchedulerOptionsBuilder.FingerprintSweepInterval must be greater than zero and at most {maxTimerInterval}."
        );
        // The interval doubles as the INITIAL delay of the durable defer backoff, whose ceiling is
        // MaximumStaleFingerprintDeferDelay. An initial delay above that ceiling makes the defer request itself
        // invalid, so a deterministic definition error (undefined missed-run policy, unparseable expression) would
        // throw out of the quarantine path instead of being deferred — and because startup activation is fail-closed,
        // one invalid definition would then abort host startup. Reject the configuration here instead.
        Ensure.True(
            schedulerOptionsBuilder.FingerprintSweepInterval <= JobsRecoveryDefaults.MaximumStaleFingerprintDeferDelay,
            $"SchedulerOptionsBuilder.FingerprintSweepInterval must not exceed {JobsRecoveryDefaults.MaximumStaleFingerprintDeferDelay}, "
                + "the maximum backoff applied when a deterministically invalid cron definition is durably deferred."
        );
        Ensure.True(
            schedulerOptionsBuilder.ShutdownTimeout > TimeSpan.Zero,
            "SchedulerOptionsBuilder.ShutdownTimeout must be greater than zero."
        );
        Ensure.True(
            schedulerOptionsBuilder.FingerprintSweepBatchSize > 0,
            "SchedulerOptionsBuilder.FingerprintSweepBatchSize must be greater than zero."
        );
        // A cron definition with no zone of its own is evaluated and fingerprinted under this zone on every node. Only
        // an IANA identifier names the same rules on every host's tzdata; a Windows id or a custom zone would let
        // peers disagree on fire times. The UTC arm covers hosts where TimeZoneInfo.Utc reports no IANA id.
        var schedulerTimeZone = schedulerOptionsBuilder.SchedulerTimeZone;
        Ensure.True(
            schedulerTimeZone is not null
                && (schedulerTimeZone.HasIanaId || schedulerTimeZone.Equals(TimeZoneInfo.Utc)),
            "SchedulerOptionsBuilder.SchedulerTimeZone must be an IANA time zone, for example TimeZoneInfo.Utc or "
                + "TimeZoneInfo.FindSystemTimeZoneById(\"Africa/Cairo\"); Windows ids, custom zones, and a non-IANA "
                + "TimeZoneInfo.Local are rejected."
        );
        // The structural bound JobWorkflowBuilder.Build() enforces doubles as the configuration ceiling, so the enqueue
        // guard and the structural guard can never contradict (and SqlServer's recursive-CTE MAXRECURSION stays reachable).
        Ensure.True(
            schedulerOptionsBuilder.MaxChainDepth >= 1,
            "SchedulerOptionsBuilder.MaxChainDepth must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxChainDepth <= JobWorkflow.MaxStructuralDepth,
            $"SchedulerOptionsBuilder.MaxChainDepth must not exceed the structural ceiling of {JobWorkflow.MaxStructuralDepth}."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxFanOutWidth >= 1,
            "SchedulerOptionsBuilder.MaxFanOutWidth must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxWorkflowNodes >= 1,
            "SchedulerOptionsBuilder.MaxWorkflowNodes must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxDecisionPaths >= 1,
            "SchedulerOptionsBuilder.MaxDecisionPaths must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxUnmatchedSignalReplies >= 1,
            "SchedulerOptionsBuilder.MaxUnmatchedSignalReplies must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxCompensationsPerStep >= 1,
            "SchedulerOptionsBuilder.MaxCompensationsPerStep must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxCompensationsPerWorkflow >= 1,
            "SchedulerOptionsBuilder.MaxCompensationsPerWorkflow must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxCompensationPayloadBytes >= 1,
            "SchedulerOptionsBuilder.MaxCompensationPayloadBytes must be at least 1."
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxWorkflowCompensationBytes >= 1,
            "SchedulerOptionsBuilder.MaxWorkflowCompensationBytes must be at least 1."
        );
        JobContract.ValidateWaitTimeout(
            schedulerOptionsBuilder.SignalEarlyReplyLifetime,
            nameof(schedulerOptionsBuilder.SignalEarlyReplyLifetime)
        );
        JobContract.ValidateWaitTimeout(
            schedulerOptionsBuilder.SignalTombstoneRetention,
            nameof(schedulerOptionsBuilder.SignalTombstoneRetention)
        );
        JobContract.ValidateWaitTimeout(
            schedulerOptionsBuilder.DefaultCompensationAttemptTimeout,
            nameof(schedulerOptionsBuilder.DefaultCompensationAttemptTimeout)
        );
        JobContract.ValidateWaitTimeout(
            schedulerOptionsBuilder.WorkflowCancellationGrace,
            nameof(schedulerOptionsBuilder.WorkflowCancellationGrace)
        );
        JobContract.ValidateWaitTimeout(
            schedulerOptionsBuilder.WorkflowDispatchGrace,
            nameof(schedulerOptionsBuilder.WorkflowDispatchGrace)
        );
        Ensure.True(
            schedulerOptionsBuilder.MaxJobValueBytes >= 1,
            "JobsOptionsBuilder.SetMaxJobValueBytes must be at least 1 byte."
        );
        if (optionInstance.RetryOptionConfigurators.Count > 0)
        {
            var retryConfigurators = optionInstance.RetryOptionConfigurators.ToArray();
            services.Configure<JobsRetryOptions, JobsRetryOptionsValidator>(configured =>
            {
                foreach (var configure in retryConfigurators)
                {
                    configure(configured);
                }
            });
        }
        else
        {
            services.AddOptions<JobsRetryOptions, JobsRetryOptionsValidator>();
        }

        // The builder's ConfigureRetention calls registered their callbacks already; this adds the validation.
        services.AddOptions<JobsRetentionOptions, JobsRetentionOptionsValidator>();

        // The soft lease/fallback ordering warning (LeaseDuration < FallbackIntervalChecker) is emitted at startup by
        // JobsInitializationHostedService, where an ILogger is available.

        // Per-host request serialization settings (JSON options, GZip, decompression cap). Registered as a
        // singleton so components resolve THIS host's settings — never process-global state shared across hosts.
        var requestJsonOptions = optionInstance.RequestJsonSerializerOptions;
        var useGZipCompression = optionInstance.RequestGZipCompressionEnabled;
        var maxDecompressedBytes = optionInstance.RequestGZipMaxDecompressedBytes;
        services.AddSingleton(sp => new JobsRequestSerializationOptions
        {
            SerializerOptions = JobsRequestJson.WithEnumNaming(
                requestJsonOptions ?? JobsRequestJson.DefaultOptions,
                sp.GetService<EnumNaming>()
            ),
            UseGZipCompression = useGZipCompression,
            MaxDecompressedRequestBytes = maxDecompressedBytes,
        });

        // Persisted job/cron primary keys are stamped via IGuidGenerator (Version7 default) instead of random
        // Guid.NewGuid() so they stay index-friendly. Idempotent: TryAdd-based, so a host that already registered it wins.
        services.AddHeadlessGuidGenerator();

        // The singleton core plus its two receivers. The injected managers and scheduler are the autonomous
        // receiver: a facade over the core with no unit of work, so every write is a standalone row. The enlisted
        // receiver is the unit-of-work feature behind unit.Jobs, which binds the same core to the caller's unit.
        // Nothing here reads ambient state. AddUnitOfWork() is idempotent — composition with other AddUnitOfWork()
        // callers is safe.
        services.AddUnitOfWork();
        services.AddSingleton<JobsManager<TTimeJob, TCronJob>>();
        services.AddSingleton<ITimeJobManager<TTimeJob>>(provider => new JobsManagerFacade<TTimeJob, TCronJob>(
            provider.GetRequiredService<JobsManager<TTimeJob, TCronJob>>()
        ));
        services.AddSingleton<IWorkflowTimeJobManager<TTimeJob>>(provider => new JobsManagerFacade<TTimeJob, TCronJob>(
            provider.GetRequiredService<JobsManager<TTimeJob, TCronJob>>()
        ));
        services.AddSingleton<ICronJobManager<TCronJob>>(provider => new JobsManagerFacade<TTimeJob, TCronJob>(
            provider.GetRequiredService<JobsManager<TTimeJob, TCronJob>>()
        ));
        services.AddSingleton<IJobScheduler, JobScheduler<TTimeJob, TCronJob>>();
        services.AddSingleton<IUnitOfWorkJobs, UnitOfWorkJobsFeature<TTimeJob, TCronJob>>();
        services.AddSingleton<IInternalJobManager, InternalJobsManager<TTimeJob, TCronJob>>();
        // Default owner identity for the in-memory path + always-on instrumentation; the durable path overrides it.
        services.TryAddSingleton<IJobsOwnerIdentity, DefaultJobsOwnerIdentity>();
        services.AddSingleton(new CronScheduleCache(schedulerOptionsBuilder.SchedulerTimeZone));
        services.AddSingleton<
            IJobPersistenceProvider<TTimeJob, TCronJob>,
            JobsInMemoryPersistenceProvider<TTimeJob, TCronJob>
        >();
        // A durable provider adds its registration after this default instead of removing it, so the rule asks which
        // registration resolves when the host starts, not whether the in-memory one was ever added.
        services.AddDevelopmentOnlyRule(
            DevelopmentOnlyRules.JobsInMemoryPersistence,
            "Jobs keep their schedule and run history in this process's memory, so a restart loses every pending job and each replica runs its own copy. Configure a durable operational store instead.",
            static services =>
                services
                    .LastOrDefault(descriptor =>
                        descriptor.ServiceType == typeof(IJobPersistenceProvider<TTimeJob, TCronJob>)
                    )
                    ?.ImplementationType == typeof(JobsInMemoryPersistenceProvider<TTimeJob, TCronJob>)
        );
        // TryAdd, so a dashboard registered before AddHeadlessJobs keeps its own sender.
        services.TryAddSingleton<IJobsNotificationHubSender, NoOpJobsNotificationHubSender>();
        // The dashboard module takes no entity type arguments; this seam carries the host's types to it. One instance
        // serves as both the reader and the writer.
        services.TryAddSingleton(provider => new JobsDashboardBackend<TTimeJob, TCronJob>(provider));
        services.TryAddSingleton<IJobsDashboardReader>(provider =>
            provider.GetRequiredService<JobsDashboardBackend<TTimeJob, TCronJob>>()
        );
        services.TryAddSingleton<IJobsDashboardWriter>(provider =>
            provider.GetRequiredService<JobsDashboardBackend<TTimeJob, TCronJob>>()
        );
        services.TryAddSingleton(TimeProvider.System);

        // Per-host tenancy and culture DI (see _AddTenancyServices / _AddCultureServices).
        _AddTenancyServices(services);
        _AddCultureServices(services);

        // Jobs-scoped distributed lock. The Core-layer UseDistributedLock extension stashed a single deferred keyed
        // registration on the builder (last-wins), replayed here; the NullDistributedLock fallback is always present
        // so the guard sites can resolve a keyed IDistributedLock even when UseStorageLock is off. The lock is
        // best-effort duplicate-suppression — never the correctness boundary for job-row ownership.
        optionInstance.LockRegistrationAction?.Invoke(services);
        services.TryAddKeyedSingleton<IDistributedLock, NullDistributedLock>(JobsKeys.LockProvider);

        // Code-declared cron rows and the UseJobsSeeder delegates: written only when the application opts in to
        // seeding (the seed verb or AddDeployStepsOnStartup), never by the activation pipeline below.
        services.AddSeeder<JobsSeeder>();

        // Registered on every host, not only on one that seeds: the seed verb runs startup validators before seeders,
        // and a normal start should report a bad declaration rather than carry it to the next deploy.
        services.AddStartupValidator<JobsSeedDeclarationStartupValidator>();

        // The activation gate itself — registered before every service that signals or waits on it. Registration order
        // of the hosted services below is a readability convention only; the barrier is the actual ordering guarantee,
        // because HostOptions.ServicesStartConcurrently lets a consuming host start all of them at once.
        if (optionInstance.RegisterStartupInitializer)
        {
            services.AddSingleton<JobsActivationBarrier>();

            // Core initialization — the cheap checks run inside the host start.
            services.AddHostedService<JobsInitializationHostedService>();

            // The fingerprint drain runs after the start and opens the barrier once it completes; a host without job
            // loops has nothing to drain, so its initializer opens the barrier instead.
            if (optionInstance.RegisterBackgroundServices)
            {
                services.AddWarmup<JobsActivationWarmup>();
            }
        }
        else
        {
            // Background services are off (checked above), so no loop on this host selects or claims work and none
            // needs the drain; the barrier opens at once so the post-commit worker still drains its signals.
            var activationBarrier = new JobsActivationBarrier();
            activationBarrier.MarkCompleted();
            services.AddSingleton(activationBarrier);

            // The initializer is what built the catalog and policies at startup; without it, keep that check at
            // startup rather than at the first enqueue.
            services.AddStartupValidator<JobsCatalogStartupValidator>();
        }

        // Post-commit worker for coordinated enqueues — registered even with DisableBackgroundServices(): the
        // managers hand it a signal from the commit callback regardless, and on such hosts its side effects reduce to
        // no-op dispatch/scheduler calls plus a dashboard notify, so one callback shape serves every host.
        services.AddSingleton<JobsPostCommitSignalService>();
        services.AddHostedService(provider => provider.GetRequiredService<JobsPostCommitSignalService>());

        // Only register background services if enabled (default is true)
        if (optionInstance.RegisterBackgroundServices)
        {
            // Registered under the exact key so an app clock registered for any key cannot take the stop budget over.
            services.TryAddKeyedSingleton(JobsKeys.StopClock, TimeProvider.System);
            services.AddSingleton<JobsSchedulerBackgroundService>();
            services.AddSingleton<IJobsHostScheduler>(provider =>
                provider.GetRequiredService<JobsSchedulerBackgroundService>()
            );
            services.AddHostedService(provider => provider.GetRequiredService<JobsSchedulerBackgroundService>());
            services.AddHostedService(provider => provider.GetRequiredService<JobsFallbackBackgroundService>());
            services.AddSingleton<JobsFallbackBackgroundService>();

            // Every host sweeps until AddHeadlessCoordination replaces this with the cluster-wide election.
            services.TryAddSingleton<IClusterDutyElection, LocalClusterDutyElection>();
            services.AddSingleton<JobsFallbackWake>();
            // Its own service, because it selects on staleness — the opposite criterion from dispatch.
            services.AddHostedService<JobsFingerprintSweepBackgroundService>();
            services.AddSingleton<JobsExecutionTaskHandler>();
            services.AddSingleton<JobsExecutionCancellationRegistry>();
            services.AddSingleton<IJobsDispatcher, JobsDispatcher>();
            services.AddSingleton(sp =>
            {
                var notification = sp.GetRequiredService<IJobsNotificationHubSender>();
                var notifyDebounce = new SoftSchedulerNotifyDebounce(notification.UpdateActiveThreads);

                return new JobsTaskScheduler(
                    schedulerOptionsBuilder.MaxConcurrency,
                    sp.GetRequiredService<TimeProvider>(),
                    schedulerOptionsBuilder.MaxLongRunningConcurrency,
                    schedulerOptionsBuilder.IdleWorkerTimeOut,
                    notifyDebounce,
                    sp.GetRequiredService<ILogger<JobsTaskScheduler>>()
                );
            });

            // Readiness only describes a host that runs jobs; a scheduling-only host has no loop to report on.
            JobsHealthChecks.Add(services);
        }
        else
        {
            // Register NoOp implementations when background services are disabled
            services.AddSingleton<IJobsHostScheduler, NoOpJobsHostScheduler>();
            services.AddSingleton<IJobsDispatcher, NoOpJobsDispatcher>();
        }

        services.AddSingleton<IJobFunctionConcurrencyGate, JobFunctionConcurrencyGate>();
        services.TryAddSingleton(sp => JobsMetrics.Create(sp.GetService<IMeterFactory>()));
        services.AddSingleton<IJobsInstrumentation, LoggerInstrumentation>();
        // The host's catalog is built and frozen here, when the registry is first resolved, rather than when this call
        // returns: a ConfigureJobs contribution recorded after AddHeadlessJobs must still count, and building per
        // provider keeps every host's modules, tuning, and filter out of process-wide state.
        services.TryAddSingleton(provider =>
            _BuildRegistry(
                provider.GetServices<JobsModuleContribution>(),
                provider.GetServices<JobsTuningContribution>(),
                runOnly,
                provider.GetService<IConfiguration>(),
                defaultFailurePolicy,
                defaultTimeout,
                hasRetentionRunner: provider.GetService<IRetentionRunner>() is not null,
                retentionOptions: provider.GetService<IOptions<JobsRetentionOptions>>()?.Value
            )
        );
        services.TryAddSingleton(provider => new JobsFunctionTagBound(
            provider.GetRequiredService<JobFunctionRegistry>()
        ));
        services.TryAddSingleton(provider => provider.GetRequiredService<JobFunctionRegistry>().RunFilter);
        services.TryAddSingleton(provider => provider.GetRequiredService<JobFunctionRegistry>().ClusterConcurrency);
        var runsJobs = optionInstance.RegisterBackgroundServices;
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostManifestSection, JobsHostManifestSection>(provider =>
                new(provider.GetRequiredService<JobFunctionRegistry>(), schedulerOptionsBuilder, runsJobs)
            )
        );

        optionInstance.ExternalProviderConfigServiceAction?.Invoke(services);

        // The durable operational store opts into coordinated membership; wire it after the provider's own
        // services are registered so the require-provider check sees the coordination registration.
        if (optionInstance.RequiresCoordinatedMembership)
        {
            _AddCoordinatedDurablePath(
                services,
                optionInstance.RegisterStartupInitializer,
                optionInstance.RegisterBackgroundServices,
                schedulerOptionsBuilder.SchedulerTimeZone
            );
        }

        if (optionInstance.JobExceptionHandlerType != null)
        {
            services.AddSingleton(typeof(IJobExceptionHandler), optionInstance.JobExceptionHandlerType);
        }

        services.AddSingleton(_ => optionInstance);
        services.AddSingleton(_ => tickerExecutionContext);
        services.AddSingleton(_ => schedulerOptionsBuilder);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<JobsRetryOptions>>().Value);
        return services;
    }

    // Middleware identity strings mirror the source generator's `{assembly}:{fully-qualified-type}` shape so the frozen
    // registry orders the hand-registered tenancy middleware deterministically alongside generated declarations.
    private const string _TenancyScheduleMiddlewareIdentity =
        JobsCatalogBuilder.FrameworkSource + ":Headless.Jobs.TenantPropagationScheduleMiddleware";

    private const string _TenancyExecuteMiddlewareIdentity =
        JobsCatalogBuilder.FrameworkSource + ":Headless.Jobs.TenantRestoreExecuteMiddleware";

    private const string _CultureScheduleMiddlewareIdentity =
        JobsCatalogBuilder.FrameworkSource + ":Headless.Jobs.CulturePropagationScheduleMiddleware";

    private const string _CultureExecuteMiddlewareIdentity =
        JobsCatalogBuilder.FrameworkSource + ":Headless.Jobs.CultureRestoreExecuteMiddleware";

    // Hand-written dispatch: resolve the middleware from the bounded scope and no-op (call next) when it is absent, so
    // JobsManager's EmptyServiceProvider unit path and any host that never registered the middleware type stay a no-op.
    private static readonly JobScheduleMiddlewareDispatch _TenancyScheduleDispatch = static async (
        context,
        next,
        cancellationToken
    ) =>
    {
        var middleware = context.Services.GetService<TenantPropagationScheduleMiddleware>();
        if (middleware is null)
        {
            await next(cancellationToken).ConfigureAwait(false);

            return;
        }

        await middleware.InvokeAsync(context, next, cancellationToken).ConfigureAwait(false);
    };

    private static readonly JobExecuteMiddlewareDispatch _TenancyExecuteDispatch = static async (
        context,
        next,
        cancellationToken
    ) =>
    {
        var middleware = context.Services.GetService<TenantRestoreExecuteMiddleware>();
        if (middleware is null)
        {
            await next(cancellationToken).ConfigureAwait(false);

            return;
        }

        await middleware.InvokeAsync(context, next, cancellationToken).ConfigureAwait(false);
    };

    private static readonly JobScheduleMiddlewareDispatch _CultureScheduleDispatch = static async (
        context,
        next,
        cancellationToken
    ) =>
    {
        var middleware = context.Services.GetService<CulturePropagationScheduleMiddleware>();
        if (middleware is null)
        {
            await next(cancellationToken).ConfigureAwait(false);

            return;
        }

        await middleware.InvokeAsync(context, next, cancellationToken).ConfigureAwait(false);
    };

    private static readonly JobExecuteMiddlewareDispatch _CultureExecuteDispatch = static async (
        context,
        next,
        cancellationToken
    ) =>
    {
        var middleware = context.Services.GetService<CultureRestoreExecuteMiddleware>();
        if (middleware is null)
        {
            await next(cancellationToken).ConfigureAwait(false);

            return;
        }

        await middleware.InvokeAsync(context, next, cancellationToken).ConfigureAwait(false);
    };

    private static readonly JobFunctionDelegate _RetentionJobDispatch = static async (
        serviceProvider,
        jobContext,
        cancellationToken
    ) =>
    {
        var runner = serviceProvider.GetService<IRetentionRunner>();
        if (runner is null)
        {
            return;
        }

        var summary = await runner.RunAllAsync(cancellationToken).ConfigureAwait(false);
        if (summary.HasFailures)
        {
            var failed = string.Join(
                ", ",
                summary
                    .Outcomes.Where(static o => o.Status == RetentionTargetStatus.Failed)
                    .Select(static o => $"{o.Name} ({o.Error?.GetType().Name ?? "Failed"})")
            );
            jobContext.Fail($"Retention failed for target(s): {failed}.");
        }
    };

    private static JobFunctionRegistry _BuildRegistry(
        IEnumerable<JobsModuleContribution> modules,
        IEnumerable<JobsTuningContribution> tunings,
        IReadOnlyCollection<string> runOnly,
        IConfiguration? configuration,
        FailurePolicyDefinition? defaultFailurePolicy,
        TimeSpan? defaultExecutionTimeout,
        bool hasRetentionRunner,
        JobsRetentionOptions? retentionOptions
    )
    {
        var catalog = new JobsCatalogBuilder();
        var added = new HashSet<Type>();
        foreach (var module in modules)
        {
            // A module contributed by several entry points, or by both a contribution and the host, registers once.
            if (added.Add(module.ModuleType))
            {
                catalog.AddModule(module.ModuleType, module.Register);
            }
        }

        if (hasRetentionRunner && retentionOptions is not { EnableRetentionJob: false })
        {
            var scheduleCron = retentionOptions?.ScheduleCron ?? JobsRetentionOptions.DefaultScheduleCron;
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [JobsRetentionOptions.RetentionJobName] = new()
                    {
                        CronExpression = scheduleCron,
                        Priority = JobPriority.Low,
                        Delegate = _RetentionJobDispatch,
                        MaxConcurrency = 1,
                        ClusterMaxConcurrency = 1,
                        OnOverlap = CronOverlapPolicy.Skip,
                        // Failed retention passes retry on their next scheduled occurrence rather than re-running healthy targets immediately.
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                    },
                }
            );
        }

        _AddTenancyMiddleware(catalog);
        _AddCultureMiddleware(catalog);

        return catalog.Build(
            tunings.Select(x => x.Tuning),
            runOnly,
            configuration,
            defaultFailurePolicy,
            defaultExecutionTimeout
        );
    }

    // Every host's catalog carries the framework tenancy middleware pair exactly once.
    private static void _AddTenancyMiddleware(JobsCatalogBuilder catalog)
    {
        catalog.AddScheduleMiddleware(
            _TenancyScheduleMiddlewareIdentity,
            function: null,
            JobMiddlewarePriority.Tenancy,
            _TenancyScheduleDispatch
        );
        catalog.AddExecuteMiddleware(
            _TenancyExecuteMiddlewareIdentity,
            function: null,
            JobMiddlewarePriority.Tenancy,
            _TenancyExecuteDispatch
        );
    }

    private static void _AddCultureMiddleware(JobsCatalogBuilder catalog)
    {
        catalog.AddScheduleMiddleware(
            _CultureScheduleMiddlewareIdentity,
            function: null,
            JobMiddlewarePriority.Early,
            _CultureScheduleDispatch
        );
        catalog.AddExecuteMiddleware(
            _CultureExecuteMiddlewareIdentity,
            function: null,
            JobMiddlewarePriority.Early,
            _CultureExecuteDispatch
        );
    }

    private static void _AddCultureServices(IServiceCollection services)
    {
        services.TryAddSingleton<CulturePropagationScheduleMiddleware>();
        services.TryAddSingleton<CultureRestoreExecuteMiddleware>();
    }

    // Per-host DI: the middleware types plus the tenant-context primitives, mirroring Headless.Messaging's
    // Setup. NullCurrentTenant remains the fallback that a real Headless.Api / EF / consumer registration strips;
    // CurrentTenant.Id stays null until a caller or seam populates the AsyncLocal, so a strict-mode enqueue with no
    // tenant still fails fast. Runs on every AddHeadlessJobs so a second host still resolves and dispatches the middleware.
    private static void _AddTenancyServices(IServiceCollection services)
    {
        services.TryAddSingleton<TenantPropagationScheduleMiddleware>();
        services.TryAddSingleton<TenantRestoreExecuteMiddleware>();
        services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();
    }

    private static void _AddCoordinatedDurablePath(
        IServiceCollection services,
        bool registerStartupGate,
        bool claimsWork,
        TimeZoneInfo schedulerTimeZone
    )
    {
        // Fail-fast: the durable path requires a real coordination provider. INodeMembership resolves by
        // last-wins registration (AddHeadlessCoordination uses AddSingleton, not TryAdd), so a consumer package may
        // register a NullNodeMembership fallback first and have coordination replace it. Inspect the LAST descriptor
        // — the one DI will actually resolve — not the first; FirstOrDefault would see the null fallback and reject a
        // valid config. A factory-registered NullNodeMembership cannot be detected pre-build, so AddHeadlessCoordination
        // must be registered before AddHeadlessJobs(... UseEntityFramework(...)).
        var membershipDescriptor = services.LastOrDefault(descriptor =>
            descriptor.ServiceType == typeof(INodeMembership)
        );

        var isNullProvider =
            membershipDescriptor?.ImplementationType == typeof(NullNodeMembership)
            || membershipDescriptor?.ImplementationInstance is NullNodeMembership;

        if (membershipDescriptor is null || isNullProvider)
        {
            throw new InvalidOperationException(
                "The durable Jobs operational store requires a coordination provider. Register one with "
                    + "AddHeadlessCoordination(...) before AddHeadlessJobs(... UseEntityFramework(...))."
            );
        }

        // A node that claims rows must keep beating and self-fencing: without the heartbeat, peers classify it dead
        // after DeadThreshold and release its in-flight rows while it keeps running them, so two nodes run one job.
        // Only Coordination's own membership is checked; a custom INodeMembership owns its liveness.
        if (claimsWork && services.IsMembershipHeartbeatDisabled())
        {
            throw new InvalidOperationException(
                "Jobs background services claim rows under this node's coordination identity, so the node must "
                    + "heartbeat: remove DisableMembershipHeartbeat() from the coordination setup, or call "
                    + "DisableBackgroundServices() on this host."
            );
        }

        // Peers decide whether the fleet runs the same cron rules from these two keys, so they must be in the metadata
        // registration copies into the write-once descriptor. Background services own the fingerprint sweep, so they
        // are what makes this node count toward agreement.
        services.Configure<CoordinationOptions>(options =>
        {
            options.Metadata[CronRulesDigest.DigestMetadataKey] = CronRulesDigest.ForProcess(schedulerTimeZone);
            options.Metadata[CronRulesDigest.FingerprintSweepMetadataKey] = claimsWork
                ? CronRulesDigest.SweepEnabled
                : CronRulesDigest.SweepDisabled;
        });

        // Each node publishes the functions it claims, so a dashboard can name a function no live node runs. The run
        // filter is fixed for the node's lifetime, as registration metadata is; the catalog is built when options are
        // first read, so contributions recorded after this call still count.
        services
            .AddOptions<CoordinationOptions>()
            .Configure<JobFunctionRegistry>(
                (options, registry) =>
                    options.Metadata[JobsNodeMetadata.ClaimedFunctionsKey] = JobsNodeMetadata.FormatClaimedFunctions(
                        claimsWork ? registry.RunFilter.ClaimedFunctions(registry.Functions.Keys) : []
                    )
            );

        // Each node publishes its host max concurrency, so the dashboard's nodes view shows it on every node's row and
        // not only on the node that serves the page.
        services
            .AddOptions<CoordinationOptions>()
            .Configure<SchedulerOptionsBuilder>(
                (options, scheduler) =>
                    options.Metadata[JobsNodeMetadata.MaxConcurrencyKey] = scheduler.MaxConcurrency.ToString(
                        CultureInfo.InvariantCulture
                    )
            );

        // Only nodes sharing a durable store have a fleet whose cron rules must agree before a rebase.
        services.AddSingleton<CronFleetAgreement>();

        // Override the default owner identity with the cluster/node@incarnation adapter over INodeMembership.
        services.AddSingleton<IJobsOwnerIdentity, JobsOwnerIdentityAdapter>();

        // Event-driven dead-node recovery (shared bridge) and the registration startup gate. The gate only orders
        // registration ahead of the first claim, so a host without startup initialization (and so without claims)
        // leaves registration to the coordination heartbeat or to its own code.
        services.AddDeadOwnerReclaimer<JobsDeadOwnerReclaimer>();

        // A node that claims rows keeps beating until its scheduler has drained and released them: leaving first
        // lets a peer reclaim a row this node is still settling, charging a retry or running the job twice.
        if (claimsWork)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<INodeDrainParticipant, JobsDrainParticipant>());
        }

        if (registerStartupGate)
        {
            services.AddHostedService<JobsCoordinationStartupGate>();
        }
    }
}
