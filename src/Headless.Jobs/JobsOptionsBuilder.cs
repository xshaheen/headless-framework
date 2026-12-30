// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Reliability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

/// <summary>
/// Fluent builder for configuring the Jobs subsystem, returned by the operational-store registration
/// extension (<c>UsePostgreSql</c>, <c>UseSqlServer</c>, or <c>UseSqlite</c>) and passed to optional add-ons such as
/// <c>AddDashboard</c>.
/// The <c>[Job]</c> classes of a project arrive with <c>services.AddModule&lt;MyApp.OrdersModule&gt;()</c>, not here.
/// </summary>
public sealed class JobsOptionsBuilder : IJobsOptionsSeeding
{
    private readonly JobsExecutionContext _tickerExecutionContext;
    private readonly List<string> _runOnly = [];
    private readonly List<RecurringJobDeclaration> _recurringJobDeclarations = [];
    private readonly List<SchedulePolicy> _schedulePolicyDeclarations = [];
    private JobOptions _jobDefaults = new();
    private readonly Dictionary<Type, JobOptions> _jobOptionsByRequest = [];
    private FailurePolicyDefinition? _defaultFailurePolicy;
    private TimeSpan? _defaultTimeout;

    /// <summary>
    /// Adds one hand-written <see cref="IJobsModule"/>. A project with <c>[Job]</c> classes needs no call here: its
    /// generated module adds them. Adding a module more than once is harmless.
    /// </summary>
    /// <remarks>
    /// Modules register into this host's catalog when its job registry is built, so a module can also arrive through
    /// <c>services.ConfigureJobs(...)</c> before or after this call. Each host builds its own catalog, so hosts in one
    /// process may add different modules.
    /// </remarks>
    /// <typeparam name="TModule">The module to add.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public JobsOptionsBuilder AddModule<TModule>()
        where TModule : IJobsModule
    {
        Services.AddJobsModuleContribution<TModule>();
        return this;
    }

    /// <summary>
    /// Tunes the deployment settings of one declared job on this host, for example
    /// <c>Tune("billing.close-day", job =&gt; job.Concurrency(2))</c>. Equivalent to the same call on
    /// <c>services.ConfigureJobs(...)</c>.
    /// </summary>
    /// <remarks>
    /// The identity is checked when the host's job registry is built: an identity no registered module declares fails
    /// startup. <c>Headless:Jobs:Jobs:{identity}</c> configuration (<c>Concurrency</c>, <c>ClusterConcurrency</c>,
    /// <c>Priority</c>, <c>FailurePolicy</c>) applies after every <c>Tune</c> call. <paramref name="configure"/> runs once, synchronously, during this call.
    /// </remarks>
    /// <param name="identity">The job's <c>[Job]</c> identity.</param>
    /// <param name="configure">Changes the job's deployment settings.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="identity"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public JobsOptionsBuilder Tune(string identity, Action<JobTuningBuilder> configure)
    {
        Services.AddJobTuning(identity, configure);
        return this;
    }

    /// <summary>
    /// Limits which registered jobs this host claims and executes. Each entry is an exact job identity, such as
    /// <c>billing.close-day</c>, or an <c>owner.*</c> pattern, such as <c>orders.*</c>, that matches every job whose
    /// identity starts with that owner segment. Calls accumulate.
    /// </summary>
    /// <remarks>
    /// Jobs outside the filter stay registered: this host can still schedule them, seeds their cron definitions, and
    /// shows them in the dashboard, and another host without the filter runs them. Without any <c>RunOnly</c> call the
    /// host runs every job. An entry that matches no registered job fails startup.
    /// </remarks>
    /// <param name="identities">Exact job identities or <c>owner.*</c> patterns.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="identities"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="identities"/> is empty, or an entry is blank or misplaces <c>*</c>.
    /// </exception>
    public JobsOptionsBuilder RunOnly(params string[] identities)
    {
        Argument.IsNotNullOrEmpty(identities);
        var validated = identities.Select(JobsRunFilter.ValidateEntry).ToArray();
        _runOnly.AddRange(validated);
        return this;
    }

    /// <summary>
    /// Sets the failure policy of every job on this host that neither declares one on its attribute nor has one tuned.
    /// Without this call such a job fails startup; use <see cref="NoRetryFailurePolicy"/> to state that jobs do not retry
    /// unless they say so.
    /// </summary>
    /// <remarks>
    /// <c>Headless:Jobs:Jobs:{identity}:FailurePolicy</c> configuration still adjusts the retry counts and delays of a
    /// job that uses the default. A later call replaces an earlier one; the value is captured when
    /// <c>AddHeadlessJobs</c> returns.
    /// </remarks>
    /// <typeparam name="TPolicy">The policy type; it is built once, during this call.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The policy's retry counts or delays are out of range.</exception>
    public JobsOptionsBuilder DefaultFailurePolicy<TPolicy>()
        where TPolicy : FailurePolicy, new()
    {
        _defaultFailurePolicy = FailurePolicyDefinition.Create<TPolicy>();
        return this;
    }

    /// <summary>
    /// Sets the host's default job failure policy inline, for example
    /// <c>DefaultFailurePolicy(p =&gt; p.Delayed(3, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)))</c>.
    /// See <see cref="DefaultFailurePolicy{TPolicy}"/>.
    /// </summary>
    /// <param name="configure">Describes the policy; it runs once, synchronously, during this call.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The policy's retry counts or delays are out of range.</exception>
    public JobsOptionsBuilder DefaultFailurePolicy(Action<FailurePolicyBuilder> configure)
    {
        _defaultFailurePolicy = FailurePolicyDefinition.Create(configure);
        return this;
    }

    /// <summary>
    /// Sets the host default execution timeout for every job that neither declares <c>[Job(TimeoutSeconds = ...)]</c>
    /// nor tunes its timeout. Off (<see langword="null"/>) by default. Pass <see langword="null"/> to clear an earlier
    /// default.
    /// </summary>
    /// <remarks>
    /// A single job can opt out of the host default with <c>[Job(..., TimeoutSeconds = 0)]</c>,
    /// <c>Tune(identity, j =&gt; j.NoTimeout())</c>, or <c>Headless:Jobs:Jobs:{identity}:Timeout = "None"</c>.
    /// </remarks>
    /// <param name="timeout">Positive finite duration up to 30 days, or <see langword="null"/> to disable.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is zero, negative, infinite, or exceeds 30 days.
    /// </exception>
    public JobsOptionsBuilder DefaultTimeout(TimeSpan? timeout)
    {
        _defaultTimeout = timeout is { } value ? JobContract.ValidateExecutionTimeout(value) : null;
        return this;
    }

    /// <summary>
    /// Sets the node-death default for this host. Retries are not accepted: a job's failure policy owns them, so use
    /// <see cref="DefaultFailurePolicy{TPolicy}"/> instead. Invocation metadata is not accepted.
    /// </summary>
    /// <param name="options">Startup policy settings.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The options set retries or retry delays, contain invalid settings, or carry invocation metadata.
    /// </exception>
    public JobsOptionsBuilder ConfigureDefaults(JobOptions options)
    {
        _jobDefaults = JobOptionsRules.Snapshot(options);
        return this;
    }

    /// <summary>Authors the node-death default for this host. See <see cref="ConfigureDefaults(JobOptions)"/>.</summary>
    /// <remarks>Invokes the callback once synchronously with a fresh builder, then validates and snapshots its options. Asynchronous callbacks are not supported.</remarks>
    /// <param name="configure">Authors startup policy settings; retries and invocation metadata are not accepted.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The authored policy sets retries or retry delays, contains invalid settings, or carries invocation metadata.
    /// </exception>
    public JobsOptionsBuilder ConfigureDefaults(Action<JobOptionsBuilder> configure)
    {
        Argument.IsNotNull(configure);
        var builder = new JobOptionsBuilder();
        configure(builder);
        return ConfigureDefaults(builder.Build());
    }

    /// <summary>
    /// Overrides the host's node-death default for the generated handler accepting this request type. Retries are not
    /// accepted: the job's failure policy owns them.
    /// </summary>
    /// <typeparam name="TRequest">The request type accepted by the generated handler.</typeparam>
    /// <param name="options">Startup policy settings.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The options set retries or retry delays, contain invalid settings, or carry invocation metadata.
    /// </exception>
    public JobsOptionsBuilder ConfigureJob<TRequest>(JobOptions options)
    {
        _jobOptionsByRequest[typeof(TRequest)] = JobOptionsRules.Snapshot(options);
        return this;
    }

    /// <summary>
    /// Authors the node-death override for the generated handler accepting this request type. See
    /// <see cref="ConfigureJob{TRequest}(JobOptions)"/>.
    /// </summary>
    /// <remarks>Invokes the callback once synchronously with a fresh builder, then validates and snapshots its options. Asynchronous callbacks are not supported.</remarks>
    /// <typeparam name="TRequest">The request type accepted by the generated handler.</typeparam>
    /// <param name="configure">Authors startup policy settings; retries and invocation metadata are not accepted.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The authored policy sets retries or retry delays, contains invalid settings, or carries invocation metadata.
    /// </exception>
    public JobsOptionsBuilder ConfigureJob<TRequest>(Action<JobOptionsBuilder> configure)
    {
        Argument.IsNotNull(configure);
        var builder = new JobOptionsBuilder();
        configure(builder);
        return ConfigureJob<TRequest>(builder.Build());
    }

    internal JobSchedulingPolicies FreezeSchedulingPolicies() => new(_jobDefaults, _jobOptionsByRequest, []);

    /// <summary>
    /// Enables workflow retention for workflows enqueued by this host: each enqueued workflow instance records
    /// <paramref name="retention"/> as whole seconds in <c>RetentionSeconds</c>, its completion handler stamps
    /// <c>PurgeAfter</c> on the store clock when the workflow finishes in a final status, and the fallback retention
    /// sweep deletes expired workflows automatically in bounded batches. Off by default.
    /// </summary>
    /// <param name="retention">A positive whole-second retention duration (up to <see cref="int.MaxValue"/> seconds).</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retention"/> is not positive or exceeds <see cref="int.MaxValue"/> seconds.</exception>
    /// <exception cref="ArgumentException"><paramref name="retention"/> contains fractional seconds.</exception>
    public JobsOptionsBuilder SetWorkflowRetention(TimeSpan retention)
    {
        if (
            retention <= TimeSpan.Zero
            || retention == Timeout.InfiniteTimeSpan
            || retention.TotalSeconds > int.MaxValue
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(retention),
                retention,
                "Workflow retention must be a positive duration not exceeding int.MaxValue seconds."
            );
        }

        if (retention.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentException("Workflow retention must be a whole number of seconds.", nameof(retention));
        }

        SchedulerOptions.WorkflowRetentionSeconds = checked((int)(retention.Ticks / TimeSpan.TicksPerSecond));
        return this;
    }

    /// <summary>
    /// Sets the maximum uncompressed UTF-8 JSON size in bytes for any single workflow step result or per-job checkpoint.
    /// Defaults to 64 KiB (<c>65536</c> bytes).
    /// </summary>
    /// <param name="maxBytes">Positive maximum size in bytes before optional compression.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBytes"/> is not positive.</exception>
    public JobsOptionsBuilder SetMaxJobValueBytes(int maxBytes)
    {
        SchedulerOptions.MaxJobValueBytes = Argument.IsPositive(maxBytes);
        return this;
    }

    /// <summary>
    /// Sets how long an unmatched early workflow signal reply is kept before expiry. Applies only to replies no wait
    /// has claimed yet; once workflow enqueue attaches a reply to a wait, it lives as long as the wait. Defaults to
    /// 24 hours.
    /// </summary>
    /// <param name="lifetime">Positive, finite, non-overflowing lifetime.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="lifetime"/> is not positive, finite, or overflows.</exception>
    public JobsOptionsBuilder SetSignalEarlyReplyLifetime(TimeSpan lifetime)
    {
        SchedulerOptions.SignalEarlyReplyLifetime = JobContract.ValidateWaitTimeout(lifetime, nameof(lifetime));
        return this;
    }

    /// <summary>
    /// Sets how long a detached closed or consumed workflow signal key tombstone is retained after workflow deletion
    /// (measured from the later of closing and workflow deletion). Defaults to 30 days.
    /// </summary>
    /// <param name="retention">Positive, finite, non-overflowing retention duration.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retention"/> is not positive, finite, or overflows.</exception>
    public JobsOptionsBuilder SetSignalTombstoneRetention(TimeSpan retention)
    {
        SchedulerOptions.SignalTombstoneRetention = JobContract.ValidateWaitTimeout(retention, nameof(retention));
        return this;
    }

    /// <summary>
    /// Sets the default maximum lifetime of a single compensation undo execution attempt when a registration does not
    /// specify <see cref="JobCompensationOptions.AttemptTimeout"/>. Enforced on the store clock during claim, lease
    /// renewal, and reclaim. Defaults to 5 minutes.
    /// </summary>
    /// <param name="timeout">Positive, finite, non-overflowing timeout duration.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive, finite, or overflows.</exception>
    public JobsOptionsBuilder SetDefaultCompensationAttemptTimeout(TimeSpan timeout)
    {
        SchedulerOptions.DefaultCompensationAttemptTimeout = JobContract.ValidateWaitTimeout(timeout, nameof(timeout));
        return this;
    }

    /// <summary>
    /// Sets the grace period an active workflow step has after durable cancellation is stamped
    /// (<c>CancelRequestedAt</c>) before the store refuses lease renewals and reclaims the attempt as
    /// <see cref="JobStatus.Cancelled"/>. Defaults to 2 minutes.
    /// </summary>
    /// <param name="grace">Positive, finite, non-overflowing grace duration.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="grace"/> is not positive, finite, or overflows.</exception>
    public JobsOptionsBuilder SetWorkflowCancellationGrace(TimeSpan grace)
    {
        SchedulerOptions.WorkflowCancellationGrace = JobContract.ValidateWaitTimeout(grace, nameof(grace));
        return this;
    }

    /// <summary>
    /// Sets how long an un-gated, unclaimed workflow member (forward step or undo job; waits and standalone jobs are
    /// exempt) may remain unleased past its stored <c>EligibleAt</c> before the dispatch-grace sweep fails it with a
    /// dispatch diagnostic. Defaults to 10 minutes.
    /// </summary>
    /// <param name="grace">Positive, finite, non-overflowing grace duration.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="grace"/> is not positive, finite, or overflows.</exception>
    public JobsOptionsBuilder SetWorkflowDispatchGrace(TimeSpan grace)
    {
        SchedulerOptions.WorkflowDispatchGrace = JobContract.ValidateWaitTimeout(grace, nameof(grace));
        return this;
    }

    /// <summary>The <c>DefaultFailurePolicy</c> authored so far, captured when <c>AddHeadlessJobs</c> returns.</summary>
    internal FailurePolicyDefinition? FreezeDefaultFailurePolicy() => _defaultFailurePolicy;

    /// <summary>The <c>DefaultTimeout</c> authored so far, captured when <c>AddHeadlessJobs</c> returns.</summary>
    internal TimeSpan? FreezeDefaultTimeout() => _defaultTimeout;

    /// <summary>The <c>RunOnly</c> entries authored so far, snapshotted when <c>AddHeadlessJobs</c> returns.</summary>
    internal string[] FreezeRunOnly() => [.. _runOnly];

    /// <summary>Scheduler options instance, exposed so Core-layer extensions can toggle internal flags.</summary>
    internal SchedulerOptionsBuilder SchedulerOptions { get; }

    /// <summary>
    /// The collection <c>AddHeadlessJobs</c> is registering into. Storage naming is registered against it the moment
    /// it is authored, rather than snapshotted on this builder, so the schema lives in one place and the two
    /// <c>ConfigureStorage</c> overloads order against each other by call order alone.
    /// </summary>
    internal IServiceCollection Services { get; }

    /// <summary>
    /// Applies <paramref name="configure"/> to <see cref="JobsStorageOptions"/>, which names the database schema
    /// holding every Jobs table.
    /// </summary>
    /// <remarks>Composes with the configuration overload as last call wins.</remarks>
    /// <param name="configure">A delegate that mutates the storage options.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    public JobsOptionsBuilder ConfigureStorage(Action<JobsStorageOptions> configure)
    {
        Argument.IsNotNull(configure);
        Services.Configure(configure);
        return this;
    }

    /// <summary>
    /// Binds <paramref name="configuration"/> to <see cref="JobsStorageOptions"/>. Pass the
    /// <c>Headless:Jobs:Storage</c> section itself — the section is bound directly, so its keys are the option's
    /// property names (<c>Schema</c>), not a further nested path.
    /// </summary>
    /// <remarks>Composes with the callback overload as last call wins.</remarks>
    /// <param name="configuration">The <c>Headless:Jobs:Storage</c> configuration section.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
    public JobsOptionsBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        Services.Configure<JobsStorageOptions>(configuration);
        Services.TrackOptionsConfigurationSection<JobsStorageOptions>(configuration);
        return this;
    }

    /// <summary>
    /// Turns on deletion of finished time jobs and cron occurrences by applying <paramref name="configure"/> to
    /// <see cref="JobsRetentionOptions"/>. Off by default: a run whose window is not set is kept forever.
    /// </summary>
    /// <remarks>Composes with the configuration overload as last call wins.</remarks>
    /// <param name="configure">A delegate that mutates the retention options.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    public JobsOptionsBuilder ConfigureRetention(Action<JobsRetentionOptions> configure)
    {
        Argument.IsNotNull(configure);
        Services.Configure(configure);
        return this;
    }

    /// <summary>
    /// Binds <paramref name="configuration"/> to <see cref="JobsRetentionOptions"/>. Pass the
    /// <c>Headless:Jobs:Retention</c> section itself — the section is bound directly, so its keys are the option's
    /// property names (<c>Succeeded</c>, <c>Failed</c>, <c>CronOccurrenceSucceeded</c>, <c>CronOccurrenceFailed</c>),
    /// not a further nested path.
    /// </summary>
    /// <remarks>Composes with the callback overload as last call wins.</remarks>
    /// <param name="configuration">The <c>Headless:Jobs:Retention</c> configuration section.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
    public JobsOptionsBuilder ConfigureRetention(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        Services.Configure<JobsRetentionOptions>(configuration);
        Services.TrackOptionsConfigurationSection<JobsRetentionOptions>(configuration);
        return this;
    }

    internal JobsOptionsBuilder(
        JobsExecutionContext tickerExecutionContext,
        SchedulerOptionsBuilder schedulerOptions,
        IServiceCollection services
    )
    {
        _tickerExecutionContext = tickerExecutionContext;
        SchedulerOptions = schedulerOptions;
        Services = services;
        // Store this instance in the execution context for later retrieval
        tickerExecutionContext.OptionsSeeding = this;
    }

    /// <summary>
    /// Internal flag for request GZip compression.
    /// Defaults to false (plain JSON bytes).
    /// </summary>
    internal bool RequestGZipCompressionEnabled { get; set; }

    internal int RequestGZipMaxDecompressedBytes { get; set; } =
        JobsRequestSerializationOptions.DefaultMaxDecompressedRequestBytes;

    /// <summary>
    /// Controls whether the seed writes the crons declared with <c>[Job(Cron)]</c>. Defaults to true. Declarations
    /// always seed.
    /// </summary>
    internal bool SeedDefinedCronJobs { get; set; } = true;

    /// <summary>The seed owner set by <see cref="SeedOwner"/>, else the shared default.</summary>
    internal string SeedOwnerName { get; private set; } = JobsSeedId.DefaultOwner;

    /// <summary>
    /// Controls whether background services (job processors) should be registered.
    /// Defaults to true. Set to false to only register managers for queuing jobs.
    /// </summary>
    internal bool RegisterBackgroundServices { get; set; } = true;

    /// <summary>
    /// Controls whether the startup work that touches the store runs: cron seeding, the seeder delegates, the
    /// fingerprint activation drain, and, on the durable store, registering this node with coordination before start.
    /// </summary>
    internal bool RegisterStartupInitializer { get; set; } = true;

    /// <summary>
    /// Set by the durable operational-store provider to opt into coordinated membership: the node owner
    /// becomes <c>cluster/node@incarnation</c> and dead-node recovery flows through Headless.Coordination. The core
    /// pipeline reacts by requiring a coordination provider and wiring the recovery bridge + startup gate.
    /// </summary>
    internal bool RequiresCoordinatedMembership { get; set; }

    /// <summary>
    /// Seeding delegate for time jobs, executed with the application's service provider.
    /// </summary>
    internal Func<IServiceProvider, Task>? TimeSeederAction { get; set; }

    /// <summary>
    /// Seeding delegate for cron jobs, executed with the application's service provider.
    /// </summary>
    internal Func<IServiceProvider, Task>? CronSeederAction { get; set; }

    /// <summary>
    /// Deferred keyed-DI registration for the Jobs-scoped lock provider, set by the Core-layer
    /// <c>UseDistributedLock</c> extensions and replayed by <c>AddHeadlessJobs</c>. Kept as an untyped
    /// <see cref="Action{T}"/> over <see cref="IServiceCollection"/> so <c>Headless.Jobs.Abstractions</c> carries no
    /// dependency on any distributed-lock package. Last call wins: a second <c>UseDistributedLock</c> overwrites it.
    /// </summary>
    internal Action<IServiceCollection>? LockRegistrationAction { get; set; }

    // Explicit interface implementation for IJobsOptionsSeeding
    bool IJobsOptionsSeeding.SeedDefinedCronJobs => SeedDefinedCronJobs;
    string IJobsOptionsSeeding.SeedOwner => SeedOwnerName;
    IReadOnlyList<RecurringJobDeclaration> IJobsOptionsSeeding.RecurringJobDeclarations => _recurringJobDeclarations;
    IReadOnlyList<SchedulePolicy> IJobsOptionsSeeding.SchedulePolicyDeclarations => _schedulePolicyDeclarations;
    Func<IServiceProvider, Task>? IJobsOptionsSeeding.TimeSeederAction => TimeSeederAction;
    Func<IServiceProvider, Task>? IJobsOptionsSeeding.CronSeederAction => CronSeederAction;

    internal Action<IServiceCollection>? ExternalProviderConfigServiceAction { get; set; }

    private string? _durableStorageProvider;

    /// <summary>
    /// Claims the one durable store slot for a provider's registration method. Without a claim, jobs stay in this
    /// process's memory.
    /// </summary>
    internal void RegisterDurableStorageProvider(string providerName, Action<IServiceCollection> configureServices)
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsNotNull(configureServices);

        if (_durableStorageProvider is { } registered)
        {
            throw new InvalidOperationException(
                $"Jobs takes one durable storage provider, and {registered}(...) is already registered; "
                    + $"{providerName}(...) cannot be added. Remove one of the two calls."
            );
        }

        _durableStorageProvider = providerName;
        RequiresCoordinatedMembership = true;
        ExternalProviderConfigServiceAction += configureServices;
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    [field: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    internal Type? JobExceptionHandlerType { get; private set; }

    internal JobsRetryOptions RetryOptions { get; } = new();

    internal List<Action<JobsRetryOptions>> RetryOptionConfigurators { get; } = [];

    /// <summary>
    /// Configures the notification raised when a job run fails terminally. Retries are declared per job through its
    /// failure policy, not here.
    /// </summary>
    /// <param name="configure">Action that mutates the retry options.</param>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder ConfigureRetries(Action<JobsRetryOptions> configure)
    {
        Argument.IsNotNull(configure);
        configure(RetryOptions);
        RetryOptionConfigurators.Add(configure);
        return this;
    }

    /// <summary>
    /// Configures the scheduler options (node identity, concurrency, lease duration, and timezone)
    /// by applying <paramref name="schedulerOptionsBuilder"/> to the shared <c>SchedulerOptionsBuilder</c>.
    /// </summary>
    /// <param name="schedulerOptionsBuilder">Action that mutates the scheduler options.</param>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder ConfigureScheduler(Action<SchedulerOptionsBuilder>? schedulerOptionsBuilder)
    {
        schedulerOptionsBuilder?.Invoke(SchedulerOptions);
        return this;
    }

    /// <summary>
    /// JsonSerializerOptions specifically for serializing/deserializing job requests.
    /// If not set, default JsonSerializerOptions will be used.
    /// </summary>
    internal JsonSerializerOptions? RequestJsonSerializerOptions { get; set; }

    /// <summary>
    /// Configures the <c>JsonSerializerOptions</c> used to serialize and deserialize job request
    /// payloads. When not called, the default <c>JsonSerializerOptions</c> are used.
    /// </summary>
    /// <remarks>
    /// Payload metadata comes from the options' <c>TypeInfoResolver</c>. If none is set, reflection-based metadata is
    /// used when the app allows it. A trimmed or native AOT app must add a <c>JsonSerializerContext</c> covering every
    /// request type, for example <c>json.TypeInfoResolverChain.Insert(0, AppJsonContext.Default)</c>.
    /// </remarks>
    /// <param name="configure">Action that mutates the serializer options.</param>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder ConfigureRequestJsonOptions(Action<JsonSerializerOptions>? configure)
    {
        RequestJsonSerializerOptions ??= new JsonSerializerOptions();
        configure?.Invoke(RequestJsonSerializerOptions);
        return this;
    }

    /// <summary>
    /// Enables GZip compression for job request payloads stored in the persistence layer.
    /// When not called, requests are stored as plain UTF-8 JSON bytes.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder UseGZipCompression()
    {
        return UseGZipCompression(JobsRequestSerializationOptions.DefaultMaxDecompressedRequestBytes);
    }

    /// <summary>
    /// Enables GZip compression for stored requests and limits the expanded payload accepted during reads.
    /// </summary>
    /// <param name="maxDecompressedBytes">Maximum expanded request size in bytes.</param>
    public JobsOptionsBuilder UseGZipCompression(int maxDecompressedBytes)
    {
        RequestGZipCompressionEnabled = true;
        RequestGZipMaxDecompressedBytes = Argument.IsPositive(maxDecompressedBytes);
        return this;
    }

    /// <summary>
    /// Stops the seed from writing the crons declared with <c>[Job(Cron)]</c>. Recurring jobs declared with
    /// <c>SeedRecurringJob</c> still seed.
    /// </summary>
    /// <remarks>
    /// The seed still reconciles this owner's rows, so the attribute-cron rows it seeded before are deleted with their
    /// occurrences on the next seed. Rows created at runtime through <c>ICronJobManager</c> or
    /// <c>ScheduleRecurringAsync</c> are never touched.
    /// </remarks>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder IgnoreSeedDefinedCronJobs()
    {
        SeedDefinedCronJobs = false;
        return this;
    }

    /// <summary>
    /// Declares a recurring run of the job that accepts <typeparamref name="TArgs"/>, with <paramref name="request"/>
    /// as its arguments. The seed writes it as its own cron definition, identified by <paramref name="key"/>.
    /// </summary>
    /// <remarks>
    /// Declarations are seeded with the <c>[Job(Cron)]</c> crons as one set: each seed leaves exactly one definition
    /// per declaration and deletes, with its occurrences, a definition this owner seeded for a declaration the app no
    /// longer makes. Several declarations may run one job with different arguments, zones, or expressions. Changing a
    /// key deletes the old definition and creates a new one.
    /// <para>
    /// Code wins on the expression, zone, and arguments: when any of them differs from the stored definition, including
    /// after an operator edit, the next seed restores it, together with the job's current contract version, and resets
    /// the definition's schedule position without replaying missed runs. The description, retries, node-death policy,
    /// correlation and causation ids, and the missed-run and overlap policies (from the options, else the job) are
    /// written only when the definition is created, and the seed never writes pause state.
    /// </para>
    /// <para>
    /// The request is serialized when the seed runs, with the host's request serialization settings, as
    /// <c>IJobScheduler.ScheduleRecurringAsync</c> serializes it. Startup validation rejects two declarations with one
    /// key and a declaration whose job is not registered, before any seed writes.
    /// </para>
    /// </remarks>
    /// <typeparam name="TArgs">The argument type of the registered job to run.</typeparam>
    /// <param name="key">The declaration's key, unique within the app. It is hashed into the seeded row's id.</param>
    /// <param name="request">The arguments each occurrence runs with.</param>
    /// <param name="cronExpression">
    /// A six-field cron expression, or a <c>%name%</c> value that resolves from configuration as a <c>[Job(Cron)]</c>
    /// value does.
    /// </param>
    /// <param name="options">The zone, description, retries, and other recurring options, or <see langword="null"/>.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="cronExpression"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> or <paramref name="cronExpression"/> is empty or whitespace.</exception>
    public JobsOptionsBuilder SeedRecurringJob<TArgs>(
        string key,
        TArgs request,
        string cronExpression,
        RecurringJobOptions? options = null
    )
    {
        _recurringJobDeclarations.Add(RecurringJobDeclaration.WithArguments(key, request, cronExpression, options));
        return this;
    }

    /// <summary>
    /// Declares a recurring run of <typeparamref name="TJob"/>, a job that takes no arguments. The seed writes it as its
    /// own cron definition, identified by <paramref name="key"/>.
    /// </summary>
    /// <remarks>
    /// The reconcile rules are those of <see cref="SeedRecurringJob{TArgs}(string, TArgs, string, RecurringJobOptions)"/>.
    /// A job may have both a <c>[Job(Cron)]</c> cron and declarations; each is its own definition.
    /// </remarks>
    /// <typeparam name="TJob">The <c>[Job]</c> class to run.</typeparam>
    /// <param name="key">The declaration's key, unique within the app. It is hashed into the seeded row's id.</param>
    /// <param name="cronExpression">
    /// A six-field cron expression, or a <c>%name%</c> value that resolves from configuration as a <c>[Job(Cron)]</c>
    /// value does.
    /// </param>
    /// <param name="options">The zone, description, retries, and other recurring options, or <see langword="null"/>.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="cronExpression"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> or <paramref name="cronExpression"/> is empty or whitespace.</exception>
    public JobsOptionsBuilder SeedRecurringJob<TJob>(
        string key,
        string cronExpression,
        RecurringJobOptions? options = null
    )
        where TJob : IJob
    {
        _recurringJobDeclarations.Add(RecurringJobDeclaration.WithoutArguments<TJob>(key, cronExpression, options));
        return this;
    }

    /// <summary>
    /// Declares a recurring workflow: each firing starts a new workflow from <paramref name="workflow"/>. The seed
    /// writes it as its own cron definition, identified by <paramref name="key"/>.
    /// </summary>
    /// <remarks>
    /// The reconcile rules are those of <see cref="SeedRecurringJob{TArgs}(string, TArgs, string, RecurringJobOptions)"/>,
    /// with the whole workflow in the place of the arguments: a changed step, payload, step option, compensation,
    /// deadline duration, or maximum lateness rewrites the stored definition on the next seed. Keys share one namespace
    /// with <c>SeedRecurringJob</c>. A retired declaration is deleted only once every workflow it started is final.
    /// </remarks>
    /// <param name="key">The declaration's key, unique within the app. It is hashed into the seeded row's id.</param>
    /// <param name="workflow">The workflow each firing starts.</param>
    /// <param name="cronExpression">
    /// A six-field cron expression, or a <c>%name%</c> value that resolves from configuration as a <c>[Job(Cron)]</c>
    /// value does.
    /// </param>
    /// <param name="options">
    /// The zone, description, and other recurring options, or <see langword="null"/>. Retries, retry delays, and
    /// node-death policy belong to each step's own options and are rejected here.
    /// </param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/>, <paramref name="workflow"/>, or <paramref name="cronExpression"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> or <paramref name="cronExpression"/> is empty or whitespace.</exception>
    public JobsOptionsBuilder SeedRecurringWorkflow(
        string key,
        JobWorkflow workflow,
        string cronExpression,
        RecurringJobOptions? options = null
    )
    {
        _recurringJobDeclarations.Add(RecurringJobDeclaration.ForWorkflow(key, workflow, cronExpression, options));
        return this;
    }

    /// <summary>
    /// Declares a schedule policy that the <c>seed</c> verb writes to the store before it reconciles cron jobs. A policy
    /// this seed owner declared earlier and no longer declares is deleted.
    /// </summary>
    /// <param name="name">The unique policy name.</param>
    /// <param name="configure">Describes the calendar.</param>
    /// <returns>This builder for fluent chaining.</returns>
    /// <exception cref="InvalidOperationException">The name was already declared.</exception>
    public JobsOptionsBuilder SeedSchedulePolicy(string name, Action<SchedulePolicyBuilder> configure)
    {
        Argument.IsNotNull(configure);
        var builder = new SchedulePolicyBuilder(name);
        configure(builder);
        var policy = builder.Build();

        if (_schedulePolicyDeclarations.Exists(x => string.Equals(x.Name, policy.Name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"The schedule policy '{policy.Name}' is declared twice.");
        }

        _schedulePolicyDeclarations.Add(policy);

        return this;
    }

    /// <summary>Registers a source of excluded dates that schedule policies name.</summary>
    /// <typeparam name="TProvider">The provider, resolved when a policy is written.</typeparam>
    /// <returns>This builder for fluent chaining.</returns>
    public JobsOptionsBuilder AddScheduleDateProvider<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider
    >()
        where TProvider : class, IScheduleDateProvider
    {
        Services.AddSingleton<IScheduleDateProvider, TProvider>();

        return this;
    }

    /// <summary>
    /// Names the owner of the cron definitions this host seeds. The seed reconciles only rows seeded under this owner:
    /// it never matches, rewrites, or deletes a row another owner seeded or a row created at runtime.
    /// </summary>
    /// <remarks>
    /// Without this call the owner is <c>"default"</c>, one value shared by every host that sets none, so all hosts of
    /// one app, including an app split across executables, converge on one row per seeded definition. Apps that share
    /// one Jobs store must set distinct owners, and every host of one app must set the same owner. Changing the owner
    /// orphans the rows seeded under the old one: the next seed creates new rows and never deletes the old ones.
    /// </remarks>
    /// <param name="owner">The owner name. It is stored in each seeded row's marker and hashed into its id.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="owner"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="owner"/> is empty or whitespace, or contains <c>:</c>, which would let one owner's marker prefix
    /// match another owner's rows.
    /// </exception>
    public JobsOptionsBuilder SeedOwner(string owner)
    {
        SeedOwnerName = JobsSeedId.ValidateOwner(owner);
        return this;
    }

    /// <summary>
    /// Disables the background processing services so this application instance only enqueues jobs
    /// rather than executing them. <c>ITimeJobManager</c> and <c>ICronJobManager</c> remain available
    /// for scheduling; all dispatching is handled by a separate worker process.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder DisableBackgroundServices()
    {
        RegisterBackgroundServices = false;
        return this;
    }

    /// <summary>
    /// Skips the startup work that touches the store: seeding code-defined cron jobs, the <c>UseJobsSeeder</c>
    /// delegates, the cron fingerprint activation drain, and, on the durable store, registering this node with
    /// coordination before the host starts. Use it on hosts that must not touch the store at startup, such as test
    /// hosts. The managers stay available, and a startup validator still builds the job catalog and scheduling
    /// policies, so a duplicate registration or an invalid policy fails startup rather than the first enqueue.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="DisableBackgroundServices"/>: the scheduler dispatches only after the activation drain, and
    /// a durable claim stamps the node identity registered at startup. <c>AddHeadlessJobs</c> throws
    /// <see cref="InvalidOperationException"/> when background services stay on.
    /// </remarks>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder DisableStartupInitialization()
    {
        RegisterStartupInitializer = false;
        return this;
    }

    /// <summary>
    /// Registers a seeder delegate for time jobs. The Jobs seeder runs it on every seed (the <c>seed</c> verb, or
    /// <c>AddDeployStepsOnStartup</c>), after it reconciles the seeded crons.
    /// </summary>
    /// <remarks>
    /// The delegate is imperative: the seed does not track what it wrote, so it runs again on every seed and must make
    /// its own writes idempotent.
    /// </remarks>
    /// <param name="timeSeeder">
    /// Async factory that receives <c>ITimeJobManager</c> and enqueues initial time jobs.
    /// </param>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder UseJobsSeeder(Func<ITimeJobManager, Task>? timeSeeder)
    {
        if (timeSeeder == null)
        {
            return this;
        }

        TimeSeederAction = async sp =>
        {
            var manager = sp.GetRequiredService<ITimeJobManager>();
            await timeSeeder(manager).ConfigureAwait(false);
        };

        return this;
    }

    /// <summary>
    /// Registers a seeder delegate for cron jobs. The Jobs seeder runs it on every seed (the <c>seed</c> verb, or
    /// <c>AddDeployStepsOnStartup</c>), after it reconciles the seeded crons.
    /// </summary>
    /// <remarks>
    /// The delegate is imperative: the seed does not track what it wrote, so it runs again on every seed, and an
    /// <c>ICronJobManager.AddAsync</c> call inside it inserts a new definition each time. Declare recurring jobs with
    /// <c>SeedRecurringJob</c> instead to get one reconciled definition each.
    /// </remarks>
    /// <param name="cronSeeder">
    /// Async factory that receives <c>ICronJobManager</c> and writes cron job definitions.
    /// </param>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder UseJobsSeeder(Func<ICronJobManager, Task>? cronSeeder)
    {
        if (cronSeeder == null)
        {
            return this;
        }

        CronSeederAction = async sp =>
        {
            var manager = sp.GetRequiredService<ICronJobManager>();
            await cronSeeder(manager).ConfigureAwait(false);
        };

        return this;
    }

    /// <summary>
    /// Registers seeder delegates for both time and cron jobs in a single call. Both run on every seed.
    /// </summary>
    /// <param name="timeSeeder">Seeder for time jobs.</param>
    /// <param name="cronSeeder">Seeder for cron job definitions.</param>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder UseJobsSeeder(
        Func<ITimeJobManager, Task> timeSeeder,
        Func<ICronJobManager, Task> cronSeeder
    )
    {
        UseJobsSeeder(timeSeeder);
        UseJobsSeeder(cronSeeder);
        return this;
    }

    /// <summary>
    /// Registers a custom exception handler that is called by the scheduler after a job function throws
    /// or is cancelled.
    /// </summary>
    /// <typeparam name="THandler">
    /// A type implementing <c>IJobExceptionHandler</c> that is registered in the DI container.
    /// </typeparam>
    /// <returns>This builder for method chaining.</returns>
    public JobsOptionsBuilder SetExceptionHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler
    >()
        where THandler : IJobExceptionHandler
    {
        JobExceptionHandlerType = typeof(THandler);
        return this;
    }

    internal void UseExternalProviderApplication(Action<IServiceProvider> action)
    {
        _tickerExecutionContext.ExternalProviderApplicationAction = action;
    }
}

/// <summary>
/// Fine-grained configuration for the Jobs scheduler: node identity, thread pool, lease duration,
/// renewal cadence, and start mode.
/// </summary>
public sealed class SchedulerOptionsBuilder
{
    private int? _maxLongRunningConcurrency;

    /// <summary>
    /// Identifies this node on the in-memory single-process path; defaults to <see cref="Environment.MachineName"/>.
    /// The durable (Coordination) path does NOT use this value — it stamps rows with the membership
    /// <c>cluster/node@incarnation</c> owner, and node identity there (including K8s pod-collision handling via
    /// <c>POD_NAME</c>) is owned by <c>Headless.Coordination</c>'s node-id provider, not this option. This value
    /// only serves as the durable path's pre-registration display fallback.
    /// </summary>
    public string NodeId { get; set; } = Environment.MachineName;

    /// <summary>
    /// Maximum number of jobs that may execute concurrently across all priorities. Defaults to
    /// <see cref="Environment.ProcessorCount"/>.
    /// </summary>
    public int MaxConcurrency { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Maximum number of <see cref="JobPriority.LongRunning"/> jobs running at once, each started on its own
    /// dedicated thread. An <see langword="async"/> handler releases that thread at its first <see langword="await"/>,
    /// so the thread only covers the handler's synchronous prefix. When not set, defaults to the smaller of
    /// <see cref="MaxConcurrency"/> and four.
    /// </summary>
    public int MaxLongRunningConcurrency
    {
        get => _maxLongRunningConcurrency ?? Math.Min(MaxConcurrency, 4);
        set => _maxLongRunningConcurrency = value;
    }

    /// <summary>
    /// How long an idle worker thread waits before terminating. Defaults to one minute.
    /// </summary>
    public TimeSpan IdleWorkerTimeOut { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Recovery policy seeded onto cron definitions created without one on their <c>[Job]</c> attribute.
    /// Defaults to <see cref="MissedRunPolicy.Coalesce"/>.
    /// </summary>
    /// <remarks>
    /// Read once when a definition is created and persisted on it. Changing this later does not retroactively alter
    /// existing definitions -- deliberately, so a configuration edit on one node can never silently change how another
    /// node recovers a schedule that is already running.
    /// </remarks>
    public MissedRunPolicy DefaultMissedRunPolicy { get; set; } = MissedRunPolicy.Coalesce;

    /// <summary>
    /// How often the evaluation-fingerprint sweep looks for definitions whose schedule-interpretation rules changed.
    /// Defaults to one hour.
    /// </summary>
    /// <remarks>
    /// Rules change on the timescale of an OS package update, not a scheduler tick, so this is deliberately long. The
    /// sweep also runs once at startup, which is when a fingerprint is most likely to have gone stale.
    /// </remarks>
    public TimeSpan FingerprintSweepInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Maximum definitions the fingerprint sweep rebases per pass. Defaults to 100.</summary>
    /// <remarks>
    /// A tzdata update invalidates every definition in the affected zone at once, so the first sweep after one can
    /// have a large working set. Bounding each pass keeps that from becoming one long transaction-heavy burst;
    /// the remainder is picked up on the next pass.
    /// </remarks>
    public int FingerprintSweepBatchSize { get; set; } = 100;

    /// <summary>
    /// Misfire grace, in seconds, seeded onto cron definitions created without one on their <c>[Job]</c>
    /// attribute. Defaults to <see cref="JobsRecoveryDefaults.MissedRunGraceSeconds"/>.
    /// </summary>
    /// <remarks>
    /// Resolved once at creation and persisted on the definition so every node evaluates the same threshold for it.
    /// Values must be greater than zero; startup validation rejects an invalid value because a zero threshold would
    /// classify every tick delayed by a garbage collection as a misfire.
    /// </remarks>
    public int DefaultMissedRunGraceSeconds { get; set; } = JobsRecoveryDefaults.MissedRunGraceSeconds;

    /// <summary>
    /// Overlap policy seeded onto cron definitions created without one on their <c>[Job]</c> attribute.
    /// Defaults to <see cref="CronOverlapPolicy.Allow"/>.
    /// </summary>
    /// <remarks>
    /// Same creation-only rule as <see cref="DefaultMissedRunPolicy"/>: changing it later does not alter existing
    /// definitions.
    /// </remarks>
    public CronOverlapPolicy DefaultOverlapPolicy { get; set; } = CronOverlapPolicy.Allow;

    /// <summary>
    /// How long a per-row pickup lease is held before it expires and the row becomes re-claimable. Every claim
    /// grants the row a new lease generation that expires <c>LeaseDuration</c> after the claim. In-memory storage
    /// uses the injected <see cref="TimeProvider"/>; relational storage stamps and judges the expiry on the database
    /// clock, so the two share one authority without a separate clock query.
    /// <para>
    /// Running jobs slide this lease forward on the <see cref="LeaseRenewalInterval"/> cadence (#316), so
    /// <c>LeaseDuration</c> no longer needs to exceed the longest job runtime — a healthy long job keeps renewing.
    /// It now sizes two things: the <c>Idle</c>/<c>Queued</c> claim→start window (a row claimed but not yet started
    /// can lapse and be re-claimed — keep it ≥ <see cref="FallbackIntervalChecker"/>), and the recovery latency for
    /// a stalled running job (a job that stops renewing is reclaimed within ≈ one <c>LeaseDuration</c>). Defaults to
    /// five minutes.
    /// </para>
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often a running job's lease is renewed (slides the lease's expiry forward) while it executes, so a
    /// healthy long-running job is never falsely reclaimed (#316). The owning worker's execution loop extends the
    /// lease on this cadence; a job that stops renewing (crashed or wedged) has its lease lapse and is reclaimed
    /// per its <c>OnNodeDeath</c> policy. <see langword="null"/> (the default) derives ≈ <see cref="LeaseDuration"/> / 3 so a
    /// single missed renewal cannot lapse the lease. An explicit value must be positive and strictly less than
    /// <see cref="LeaseDuration"/>; see <see cref="ResolveLeaseRenewalInterval"/>.
    /// </summary>
    /// <remarks>
    /// A renewal the store fails with an error is tried again on the next cadence while the last confirmed lease still
    /// covers it, so one dropped connection does not cancel the job. A value of half of <see cref="LeaseDuration"/> or
    /// more leaves no room for that second try. A renewal that gets no answer within one cadence, or that the store
    /// refuses, cancels the job at once.
    /// </remarks>
    public TimeSpan? LeaseRenewalInterval { get; set; }

    /// <summary>
    /// How often a running time job checks its durable cancellation request. <see langword="null"/> uses the
    /// effective <see cref="LeaseRenewalInterval"/> cadence. The effective interval must be finite, positive, and no
    /// greater than <see cref="LeaseDuration"/>.
    /// </summary>
    public TimeSpan? CancellationObservationInterval { get; set; }

    /// <summary>
    /// The least time between two progress writes for one running job. <c>JobContext.ReportProgress</c> only records
    /// the latest value; the first report is written at once, then at most one write per interval carries the latest
    /// value, and a report still unwritten when the run ends is written with its final status. Lower values make the
    /// dashboard livelier at the cost of one store write per interval per reporting job. Must be finite and positive.
    /// Defaults to two seconds.
    /// </summary>
    public TimeSpan ProgressReportInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the fallback background service wakes up to poll for due jobs and reclaim stalled
    /// leases when no scheduler event triggered an earlier wake-up. Defaults to 30 seconds. Should be
    /// less than or equal to <see cref="LeaseDuration"/> so a stalled job is reclaimed within one
    /// lease TTL. Must be positive.
    /// </summary>
    public TimeSpan FallbackIntervalChecker { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The timezone used when evaluating cron expressions that name no zone of their own. A job's scheduled time carries
    /// its own offset and never uses it. Defaults to UTC. Must be an IANA time zone (or
    /// <see cref="TimeZoneInfo.Utc"/>): <c>AddHeadlessJobs</c> throws <see cref="InvalidOperationException"/> for a
    /// Windows id, a custom zone, or a non-IANA <see cref="TimeZoneInfo.Local"/>, because only an IANA id names the
    /// same rules on every node.
    /// </summary>
    /// <remarks>
    /// Configure the same zone on every node. Nodes with different zones do not run a tick twice: the cron
    /// compare-and-advance and the unique (CronJobId, ScheduledAt) index prevent duplicates. Instead, each tick's
    /// fire time follows the zone of whichever node advanced the schedule last, misfire classification can be wrong,
    /// and fingerprint sweeps keep rebasing each other's definitions that name no zone, flapping between nodes.
    /// </remarks>
    public TimeZoneInfo SchedulerTimeZone { get; set; } = TimeZoneInfo.Utc;

    /// <summary>
    /// How often the durable path reconciles dead nodes from the membership liveness snapshot to reclaim any
    /// <c>NodeLeft</c> signal missed while not subscribed, and how often the fallback service sweeps rows whose owner
    /// is neither Alive nor Suspected. Membership events accelerate recovery; this periodic reconcile is the backstop.
    /// </summary>
    /// <remarks>
    /// Defaults to <see langword="null"/>, which means half the coordination <c>DeadRetentionWindow</c> (15 seconds
    /// with default coordination options): relational providers keep a dead identity observable for only that window,
    /// so a slower reconcile could miss it. An explicit value must be positive, and one above that ceiling is clamped to
    /// it with a warning.
    /// </remarks>
    public TimeSpan? DeadNodeReconcileInterval { get; set; }

    /// <summary>
    /// Controls how job processing starts. Defaults to <see cref="JobsStartMode.Immediate"/>.
    /// </summary>
    public JobsStartMode StartMode { get; set; } = JobsStartMode.Immediate;

    /// <summary>
    /// Gets or sets the maximum end-to-end time a graceful scheduler stop takes, measured from the moment the host's
    /// stop begins. Default is 30 seconds, the Generic Host's default <c>HostOptions.ShutdownTimeout</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The budget counts from <c>IHostApplicationLifetime.ApplicationStopping</c>, not from the scheduler's own stop.
    /// The host stops hosted services one after another, so time that services registered after Jobs spend stopping
    /// comes out of this budget, as it comes out of the host's timeout. A stop outside a host stop, such as a manual
    /// <c>IJobsHostScheduler</c> stop, counts from the scheduler's own stop.
    /// </para>
    /// <para>
    /// Running jobs first get the budget to finish and write their own outcome. When only a release window remains
    /// (five seconds, or half the budget when that is shorter), the stop cancels the jobs still running and waits for
    /// each to hand its row back by its node-death policy without charging a retry. The stop returns when every job
    /// has settled, when the budget ends, or when the host's stop token fires, whichever comes first. A job that
    /// ignores cancellation through the release window stays <c>InProgress</c> and is reclaimed like a crash.
    /// </para>
    /// <para>
    /// Jobs cannot read the host's shutdown timeout, so set this to the same value whenever you change
    /// <c>HostOptions.ShutdownTimeout</c>. A shorter host timeout fires the stop token before the release window
    /// opens, and interrupted jobs fall to reclaim instead of being released.
    /// </para>
    /// <para>
    /// Must be greater than zero; registration rejects any other value. There is no upper limit, so a host that waits
    /// a long time for long-running jobs can give them the same budget.
    /// </para>
    /// </remarks>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The default value for <see cref="MaxChainDepth"/> (10).</summary>
    public const int DefaultMaxChainDepth = 10;

    /// <summary>
    /// The maximum number of nodes allowed on any single root-to-leaf path of an enqueued <c>JobWorkflow</c>
    /// (on-success and on-failure edges both count). Enforced by <c>IJobScheduler.EnqueueAsync(JobWorkflow, …)</c>
    /// before persistence — an over-deep chain is rejected naming this limit. Must be at least <c>1</c> and no more
    /// than <c>JobWorkflow.MaxStructuralDepth</c> (the structural ceiling <c>JobWorkflowBuilder.Build()</c> enforces); the
    /// registration guard rejects an out-of-range value so the two limits can never contradict. Defaults to
    /// <see cref="DefaultMaxChainDepth"/>.
    /// </summary>
    public int MaxChainDepth { get; set; } = DefaultMaxChainDepth;

    /// <summary>The default value for <see cref="MaxFanOutWidth"/> (100).</summary>
    public const int DefaultMaxFanOutWidth = 100;

    /// <summary>
    /// The maximum number of branches one fan-out of an enqueued <c>JobWorkflow</c> may have. Enforced by
    /// <c>IJobScheduler.EnqueueAsync(JobWorkflow, …)</c> before persistence; a wider fan-out is rejected naming this
    /// limit. Every branch is a row the join's claim checks, so the limit bounds that check. Must be at least <c>1</c>.
    /// Defaults to <see cref="DefaultMaxFanOutWidth"/>.
    /// </summary>
    public int MaxFanOutWidth { get; set; } = DefaultMaxFanOutWidth;

    /// <summary>The default value for <see cref="MaxWorkflowNodes"/> (512).</summary>
    public const int DefaultMaxWorkflowNodes = JobValueLimits.DefaultMaxWorkflowNodes;

    /// <summary>
    /// The maximum total number of step nodes allowed in a single enqueued <see cref="JobWorkflow"/>. Enforced before
    /// entity allocation and payload serialization. Must be at least <c>1</c>. Defaults to
    /// <see cref="DefaultMaxWorkflowNodes"/>.
    /// </summary>
    public int MaxWorkflowNodes { get; set; } = DefaultMaxWorkflowNodes;

    /// <summary>The default value for <see cref="MaxDecisionPaths"/> (64).</summary>
    public const int DefaultMaxDecisionPaths = JobValueLimits.DefaultMaxDecisionPaths;

    /// <summary>
    /// The maximum number of declared paths (empty paths included) allowed on a single decider node of an enqueued
    /// <see cref="JobWorkflow"/>. Enforced before entity allocation. Must be at least <c>1</c>. Defaults to
    /// <see cref="DefaultMaxDecisionPaths"/>.
    /// </summary>
    public int MaxDecisionPaths { get; set; } = DefaultMaxDecisionPaths;

    /// <summary>The default value for <see cref="MaxUnmatchedSignalReplies"/> (1,000).</summary>
    public const int DefaultMaxUnmatchedSignalReplies = JobValueLimits.DefaultMaxUnmatchedSignalReplies;

    /// <summary>
    /// Maximum number of active unmatched early signal replies stored per scope and signal name before additional
    /// unmatched sends fail prior to writing. Must be at least <c>1</c>. Defaults to
    /// <see cref="DefaultMaxUnmatchedSignalReplies"/>.
    /// </summary>
    public int MaxUnmatchedSignalReplies { get; set; } = DefaultMaxUnmatchedSignalReplies;

    /// <summary>The default value for <see cref="MaxCompensationsPerStep"/> (32).</summary>
    public const int DefaultMaxCompensationsPerStep = JobValueLimits.DefaultMaxCompensationsPerStep;

    /// <summary>
    /// Maximum number of distinct compensation descriptors (static + dynamic) allowed per workflow step. Must be at
    /// least <c>1</c>. Defaults to <see cref="DefaultMaxCompensationsPerStep"/>.
    /// </summary>
    public int MaxCompensationsPerStep { get; set; } = DefaultMaxCompensationsPerStep;

    /// <summary>The default value for <see cref="MaxCompensationsPerWorkflow"/> (512).</summary>
    public const int DefaultMaxCompensationsPerWorkflow = JobValueLimits.DefaultMaxCompensationsPerWorkflow;

    /// <summary>
    /// Maximum total number of compensation descriptors allowed across one workflow instance. Must be at least
    /// <c>1</c>. Defaults to <see cref="DefaultMaxCompensationsPerWorkflow"/>.
    /// </summary>
    public int MaxCompensationsPerWorkflow { get; set; } = DefaultMaxCompensationsPerWorkflow;

    /// <summary>The default value for <see cref="MaxCompensationPayloadBytes"/> (64 KiB).</summary>
    public const int DefaultMaxCompensationPayloadBytes = JobValueLimits.DefaultMaxCompensationPayloadBytes;

    /// <summary>
    /// Maximum uncompressed UTF-8 request payload bytes allowed for a single compensation descriptor. Must be at least
    /// <c>1</c>. Defaults to <see cref="DefaultMaxCompensationPayloadBytes"/>.
    /// </summary>
    public int MaxCompensationPayloadBytes { get; set; } = DefaultMaxCompensationPayloadBytes;

    /// <summary>The default value for <see cref="MaxWorkflowCompensationBytes"/> (8 MiB).</summary>
    public const int DefaultMaxWorkflowCompensationBytes = JobValueLimits.DefaultMaxWorkflowCompensationBytes;

    /// <summary>
    /// Maximum total uncompressed UTF-8 payload bytes allowed across all compensation descriptors in one workflow. Must
    /// be at least <c>1</c>. Defaults to <see cref="DefaultMaxWorkflowCompensationBytes"/>.
    /// </summary>
    public int MaxWorkflowCompensationBytes { get; set; } = DefaultMaxWorkflowCompensationBytes;

    /// <summary>
    /// Default bounded lifetime for a single compensation undo attempt. Defaults to 5 minutes. Configured through
    /// <see cref="JobsOptionsBuilder.SetDefaultCompensationAttemptTimeout"/>.
    /// </summary>
    internal TimeSpan DefaultCompensationAttemptTimeout { get; set; } =
        JobValueLimits.DefaultCompensationAttemptTimeout;

    /// <summary>
    /// Grace period enforced on the store clock after <c>CancelRequestedAt</c> before lease renewal is refused and the
    /// attempt is reclaimed as <see cref="JobStatus.Cancelled"/>. Defaults to 2 minutes. Configured through
    /// <see cref="JobsOptionsBuilder.SetWorkflowCancellationGrace"/>.
    /// </summary>
    internal TimeSpan WorkflowCancellationGrace { get; set; } = JobValueLimits.DefaultWorkflowCancellationGrace;

    /// <summary>
    /// Dispatch grace enforced on the store clock after <c>EligibleAt</c> for unclaimed workflow members (forward and
    /// undo; waits exempt). Defaults to 10 minutes. Configured through
    /// <see cref="JobsOptionsBuilder.SetWorkflowDispatchGrace"/>.
    /// </summary>
    internal TimeSpan WorkflowDispatchGrace { get; set; } = JobValueLimits.DefaultWorkflowDispatchGrace;

    /// <summary>
    /// Lifetime of an unmatched early signal reply before expiry. Defaults to 24 hours. Configured through
    /// <see cref="JobsOptionsBuilder.SetSignalEarlyReplyLifetime"/>.
    /// </summary>
    internal TimeSpan SignalEarlyReplyLifetime { get; set; } = JobValueLimits.DefaultSignalEarlyReplyLifetime;

    /// <summary>
    /// Retention duration for a detached closed or consumed signal key tombstone after workflow deletion. Defaults to
    /// 30 days. Configured through <see cref="JobsOptionsBuilder.SetSignalTombstoneRetention"/>.
    /// </summary>
    internal TimeSpan SignalTombstoneRetention { get; set; } = JobValueLimits.DefaultSignalTombstoneRetention;

    /// <summary>
    /// Maximum uncompressed UTF-8 JSON size in bytes for any single step result or checkpoint. Defaults to 64 KiB
    /// (<c>65536</c> bytes). Configured through <see cref="JobsOptionsBuilder.SetMaxJobValueBytes"/>.
    /// </summary>
    internal int MaxJobValueBytes { get; set; } = JobValueLimits.DefaultMaxJobValueBytes;

    /// <summary>
    /// Configured workflow retention duration in whole seconds stamped on workflows enqueued by this host, or
    /// <see langword="null"/> when retention purging is disabled. Configured through
    /// <see cref="JobsOptionsBuilder.SetWorkflowRetention"/>.
    /// </summary>
    internal int? WorkflowRetentionSeconds { get; set; }

    /// <summary>
    /// Whether the Jobs-scoped distributed lock coarse-gates startup cron-seed migration. Enabled only via the
    /// <c>UseDistributedLock(...)</c> builder extension (the setter is internal so the flag can never be
    /// <see langword="true"/> while the keyed slot still holds the <c>NullDistributedLock</c> fallback — that would
    /// silently no-op the guard on every node with no diagnostic). Defaults to <see langword="false"/> (no lock —
    /// every node runs the seed independently; seeded rows carry a deterministic primary key, so simultaneous
    /// first-boot still converges on a single row without this gate). This is an optimization flag, never the
    /// job-execution correctness boundary.
    /// </summary>
    public bool UseStorageLock { get; internal set; }

    /// <summary>
    /// Gets or sets whether scheduling a one-shot job captures the ambient
    /// <see cref="System.Globalization.CultureInfo.CurrentCulture"/> and
    /// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/> when no explicit culture override is supplied.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Setting this to <see langword="false"/> disables automatic ambient capture at schedule time; explicit
    /// <see cref="JobOptions.Culture"/> / <see cref="JobOptions.UICulture"/> overrides still apply, and jobs carrying
    /// stored culture tags are still restored when executed. Cron definitions never capture ambient culture regardless
    /// of this setting.
    /// </remarks>
    public bool PropagateCulture { get; set; } = true;

    private static readonly TimeSpan _MaxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Resolves the effective lease-renewal cadence (#316): an explicit <see cref="LeaseRenewalInterval"/> when
    /// set, otherwise the derived ≈ <see cref="LeaseDuration"/> / 3. Validates an explicit value — it must be
    /// positive and strictly less than <see cref="LeaseDuration"/>, so a renewal always lands before the lease
    /// deadline. Throws <see cref="InvalidOperationException"/> on a misconfigured explicit value; the startup
    /// initialization service calls this once (ValidateOnStart-equivalent), and the execution handler calls it to
    /// read the cadence.
    /// </summary>
    internal TimeSpan ResolveLeaseRenewalInterval()
    {
        if (LeaseRenewalInterval is not { } interval)
        {
            var derived = TimeSpan.FromTicks(LeaseDuration.Ticks / 3);
            if (derived <= TimeSpan.Zero)
            {
                throw new InvalidOperationException(
                    $"SchedulerOptionsBuilder.LeaseDuration ({LeaseDuration}) is too short to derive a positive "
                        + "lease renewal interval."
                );
            }

            if (derived > _MaxTimerInterval)
            {
                throw new InvalidOperationException(
                    $"SchedulerOptionsBuilder.LeaseDuration ({LeaseDuration}) derives a lease renewal interval "
                        + $"({derived}) that exceeds the maximum timer interval ({_MaxTimerInterval}). "
                        + "Configure a shorter LeaseDuration or an explicit LeaseRenewalInterval."
                );
            }

            return derived;
        }

        if (interval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"SchedulerOptionsBuilder.LeaseRenewalInterval ({interval}) must be positive."
            );
        }

        if (interval > _MaxTimerInterval)
        {
            throw new InvalidOperationException(
                $"SchedulerOptionsBuilder.LeaseRenewalInterval ({interval}) must not exceed "
                    + $"the maximum timer interval ({_MaxTimerInterval})."
            );
        }

        if (interval >= LeaseDuration)
        {
            throw new InvalidOperationException(
                $"SchedulerOptionsBuilder.LeaseRenewalInterval ({interval}) must be strictly less than "
                    + $"LeaseDuration ({LeaseDuration}) so a renewal lands before the lease deadline."
            );
        }

        return interval;
    }

    /// <summary>Resolves and validates the durable-cancellation observation cadence.</summary>
    internal TimeSpan ResolveCancellationObservationInterval()
    {
        var interval = CancellationObservationInterval ?? ResolveLeaseRenewalInterval();
        if (interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan)
        {
            throw new InvalidOperationException(
                $"SchedulerOptionsBuilder.CancellationObservationInterval ({interval}) must be finite and positive."
            );
        }

        if (interval > _MaxTimerInterval)
        {
            throw new InvalidOperationException(
                $"SchedulerOptionsBuilder.CancellationObservationInterval ({interval}) must not exceed "
                    + $"the maximum timer interval ({_MaxTimerInterval})."
            );
        }

        if (interval > LeaseDuration)
        {
            throw new InvalidOperationException(
                $"SchedulerOptionsBuilder.CancellationObservationInterval ({interval}) must not exceed "
                    + $"LeaseDuration ({LeaseDuration})."
            );
        }

        return interval;
    }
}
