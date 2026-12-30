// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Jobs.Managers;
using Headless.MultiTenancy;
using Headless.UnitOfWork;

namespace Headless.Jobs;

internal sealed partial class JobScheduler : IJobScheduler
{
    private readonly ITimeJobManager _timeJobManager;
    private readonly IWorkflowTimeJobManager? _workflowTimeJobManager;
    private readonly ICronJobManager _cronJobManager;
    private readonly IInternalJobManager _internalJobManager;
    private readonly IJobsHostScheduler _jobsHostScheduler;
    private readonly Func<Type, JobFunctionDescriptor?> _descriptorByRequestType;
    private readonly Func<string, JobFunctionDescriptor?> _descriptorByName;
    private readonly Func<Type, JobFunctionDescriptor?> _descriptorByJobType;
    private readonly JobsRequestSerializationOptions _serializationOptions;
    private readonly int _maxChainDepth;
    private readonly int _maxFanOutWidth;
    private readonly int _maxWorkflowNodes;
    private readonly int _maxDecisionPaths;
    private readonly int _maxJobValueBytes;
    private readonly TimeSpan _defaultCompensationAttemptTimeout;
    private readonly int _maxCompensationsPerWorkflow;
    private readonly int _maxCompensationPayloadBytes;
    private readonly int _maxWorkflowCompensationBytes;
    private readonly JobSchedulingPolicies _policies;
    private readonly IJobPersistenceProvider? _persistenceProvider;
    private readonly ICurrentTenant? _currentTenant;
    private readonly Func<string, JobFunctionRegistration?> _registrationByName;
    private readonly SchedulerOptionsBuilder _creationDefaults;

    public JobScheduler(
        ITimeJobManager timeJobManager,
        ICronJobManager cronJobManager,
        JobFunctionRegistry functionRegistry,
        IInternalJobManager internalJobManager,
        IJobsHostScheduler jobsHostScheduler,
        JobsRequestSerializationOptions serializationOptions,
        JobSchedulingPolicies policies,
        SchedulerOptionsBuilder? schedulerOptions = null,
        IWorkflowTimeJobManager? workflowTimeJobManager = null,
        IJobPersistenceProvider? persistenceProvider = null,
        ICurrentTenant? currentTenant = null,
        SchedulePolicyWriter? schedulePolicyWriter = null
    )
        : this(
            timeJobManager,
            cronJobManager,
            functionRegistry.DescriptorsByRequestType.GetValueOrDefault,
            functionRegistry.Descriptors.GetValueOrDefault,
            internalJobManager,
            jobsHostScheduler,
            functionRegistry.DescriptorsByJobType.GetValueOrDefault,
            serializationOptions,
            schedulerOptions?.MaxChainDepth ?? SchedulerOptionsBuilder.DefaultMaxChainDepth,
            policies,
            schedulerOptions?.MaxFanOutWidth ?? SchedulerOptionsBuilder.DefaultMaxFanOutWidth,
            workflowTimeJobManager,
            schedulerOptions?.MaxWorkflowNodes ?? SchedulerOptionsBuilder.DefaultMaxWorkflowNodes,
            schedulerOptions?.MaxDecisionPaths ?? SchedulerOptionsBuilder.DefaultMaxDecisionPaths,
            schedulerOptions?.MaxJobValueBytes ?? JobValueLimits.DefaultMaxJobValueBytes,
            schedulerOptions?.DefaultCompensationAttemptTimeout ?? JobValueLimits.DefaultCompensationAttemptTimeout,
            schedulerOptions?.MaxCompensationsPerWorkflow ?? SchedulerOptionsBuilder.DefaultMaxCompensationsPerWorkflow,
            schedulerOptions?.MaxCompensationPayloadBytes ?? SchedulerOptionsBuilder.DefaultMaxCompensationPayloadBytes,
            schedulerOptions?.MaxWorkflowCompensationBytes
                ?? SchedulerOptionsBuilder.DefaultMaxWorkflowCompensationBytes,
            persistenceProvider,
            currentTenant,
            name => functionRegistry.Functions.GetValueOrDefault(name),
            schedulerOptions,
            schedulePolicyWriter
        ) { }

    internal JobScheduler(
        ITimeJobManager timeJobManager,
        ICronJobManager cronJobManager,
        Func<Type, JobFunctionDescriptor?> descriptorByRequestType,
        Func<string, JobFunctionDescriptor?> descriptorByName,
        IInternalJobManager internalJobManager,
        IJobsHostScheduler jobsHostScheduler,
        Func<Type, JobFunctionDescriptor?>? descriptorByJobType = null,
        JobsRequestSerializationOptions? serializationOptions = null,
        int maxChainDepth = SchedulerOptionsBuilder.DefaultMaxChainDepth,
        JobSchedulingPolicies? policies = null,
        int maxFanOutWidth = SchedulerOptionsBuilder.DefaultMaxFanOutWidth,
        IWorkflowTimeJobManager? workflowTimeJobManager = null,
        int maxWorkflowNodes = SchedulerOptionsBuilder.DefaultMaxWorkflowNodes,
        int maxDecisionPaths = SchedulerOptionsBuilder.DefaultMaxDecisionPaths,
        int maxJobValueBytes = JobValueLimits.DefaultMaxJobValueBytes,
        TimeSpan? defaultCompensationAttemptTimeout = null,
        int maxCompensationsPerWorkflow = SchedulerOptionsBuilder.DefaultMaxCompensationsPerWorkflow,
        int maxCompensationPayloadBytes = SchedulerOptionsBuilder.DefaultMaxCompensationPayloadBytes,
        int maxWorkflowCompensationBytes = SchedulerOptionsBuilder.DefaultMaxWorkflowCompensationBytes,
        IJobPersistenceProvider? persistenceProvider = null,
        ICurrentTenant? currentTenant = null,
        Func<string, JobFunctionRegistration?>? registrationByName = null,
        SchedulerOptionsBuilder? creationDefaults = null,
        SchedulePolicyWriter? schedulePolicyWriter = null
    )
    {
        PolicyWriter = schedulePolicyWriter;
        _registrationByName = registrationByName ?? (static _ => null);
        _creationDefaults = creationDefaults ?? new SchedulerOptionsBuilder();
        _persistenceProvider = persistenceProvider;
        _currentTenant = currentTenant;
        _timeJobManager = Argument.IsNotNull(timeJobManager);
        _workflowTimeJobManager = workflowTimeJobManager ?? (timeJobManager as IWorkflowTimeJobManager);
        _cronJobManager = Argument.IsNotNull(cronJobManager);
        _internalJobManager = Argument.IsNotNull(internalJobManager);
        _jobsHostScheduler = Argument.IsNotNull(jobsHostScheduler);
        _descriptorByRequestType = Argument.IsNotNull(descriptorByRequestType);
        _descriptorByName = Argument.IsNotNull(descriptorByName);
        _descriptorByJobType = descriptorByJobType ?? (static _ => null);
        _serializationOptions = serializationOptions ?? JobsRequestSerializationOptions.Default;
        _maxChainDepth = Argument.IsPositive(maxChainDepth);
        _maxFanOutWidth = Argument.IsPositive(maxFanOutWidth);
        _maxWorkflowNodes = Argument.IsPositive(maxWorkflowNodes);
        _maxDecisionPaths = Argument.IsPositive(maxDecisionPaths);
        _maxJobValueBytes = JobValueLimits.ResolveMaxJobValueBytes(maxJobValueBytes);
        _defaultCompensationAttemptTimeout = defaultCompensationAttemptTimeout
            ?? JobValueLimits.DefaultCompensationAttemptTimeout;
        _maxCompensationsPerWorkflow = Argument.IsPositive(maxCompensationsPerWorkflow);
        _maxCompensationPayloadBytes = Argument.IsPositive(maxCompensationPayloadBytes);
        _maxWorkflowCompensationBytes = Argument.IsPositive(maxWorkflowCompensationBytes);
        _policies = policies ?? JobSchedulingPolicies.Empty;
    }

    public Task<JobPayloadErasureResult> ErasePayloadsAsync(
        JobPayloadErasureQuery query,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsInclusiveBetween(query.BatchSize, 1, JobPayloadErasureQuery.MaxBatchSize);
        var scoped = query with { Tenant = JobTenantScope.Resolve(query.Tenant, _currentTenant?.Id) };

        if (_persistenceProvider is not { } persistenceProvider)
        {
            throw new InvalidOperationException("Payload erasure requires a job persistence provider.");
        }

        return persistenceProvider.EraseJobPayloadsAsync(scoped, cancellationToken);
    }

    public async Task<bool> CancelAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var accepted = await _internalJobManager
            .RequestTimeJobCancellationAsync(jobId, cancellationToken)
            .ConfigureAwait(false);
        if (accepted)
        {
            _jobsHostScheduler.Restart();
        }

        return accepted;
    }

    public async Task<bool> CancelWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        if (_workflowTimeJobManager is not { } workflowManager)
        {
            throw new InvalidOperationException("Workflow cancellation requires a workflow-capable time-job manager.");
        }

        var accepted = await workflowManager.CancelWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (accepted)
        {
            _jobsHostScheduler.Restart();
        }

        return accepted;
    }

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        if (_workflowTimeJobManager is not { } workflowManager)
        {
            throw new InvalidOperationException("Workflow status reads require a workflow-capable time-job manager.");
        }

        return workflowManager.GetWorkflowAsync(workflowId, cancellationToken);
    }

    public async Task<bool> PauseCronAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        var accepted = await _internalJobManager.PauseCronJobAsync(cronJobId, cancellationToken).ConfigureAwait(false);
        if (accepted)
        {
            _jobsHostScheduler.Restart();
        }

        return accepted;
    }

    public async Task<bool> ResumeCronAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        var accepted = await _internalJobManager.ResumeCronJobAsync(cronJobId, cancellationToken).ConfigureAwait(false);
        if (accepted)
        {
            _jobsHostScheduler.Restart();
        }

        return accepted;
    }

    public async Task<JobRequeueOutcome> RequeueAsync(Guid timeJobId, CancellationToken cancellationToken = default)
    {
        var outcome = await _internalJobManager.RequeueTimeJobAsync(timeJobId, cancellationToken).ConfigureAwait(false);
        if (outcome == JobRequeueOutcome.Requeued)
        {
            _jobsHostScheduler.Restart();
        }

        return outcome;
    }

    public async Task<JobRequeueOutcome> RequeueOccurrenceAsync(
        Guid occurrenceId,
        CancellationToken cancellationToken = default
    )
    {
        var outcome = await _internalJobManager
            .RequeueCronJobOccurrenceAsync(occurrenceId, cancellationToken)
            .ConfigureAwait(false);
        if (outcome == JobRequeueOutcome.Requeued)
        {
            _jobsHostScheduler.Restart();
        }

        return outcome;
    }

    public Task<Guid> EnqueueAsync<TArgs>(TArgs request, CancellationToken cancellationToken = default) =>
        EnqueueAsync(request, options: null, cancellationToken);

    public Task<Guid> EnqueueAsync<TArgs>(
        TArgs request,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
    {
        return _ScheduleTimeAsync(
            _GetDescriptor<TArgs>(),
            request,
            scheduledAt: null,
            delay: null,
            options,
            cancellationToken
        );
    }

    public Task<Guid> EnqueueAsync<TJob>(CancellationToken cancellationToken = default)
        where TJob : IJob => EnqueueAsync<TJob>(options: null, cancellationToken);

    public Task<Guid> EnqueueAsync<TJob>(JobOptions? options, CancellationToken cancellationToken = default)
        where TJob : IJob
    {
        return _ScheduleTimeAsync<object?>(
            _GetJobDescriptor(typeof(TJob)),
            request: null,
            scheduledAt: null,
            delay: null,
            options,
            cancellationToken
        );
    }

    public async Task<Guid> EnqueueAsync(JobWorkflow chain, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(chain);

        // Validate the whole tree first (depth, then per-node descriptor resolution) so nothing is persisted when any
        // node is invalid — the manager's add path validates only the root, so per-node resolution closes that gap.
        // Depth was computed once when the builder froze the chain (JobWorkflowBuilder.Build); read it instead of walking.
        var depth = chain.Depth;
        if (depth > _maxChainDepth)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The job chain has a depth of {depth} nodes, which exceeds the configured maximum chain depth of {_maxChainDepth} nodes (on-success and on-failure edges both count toward depth)."
                )
            );
        }

        _EnsureWorkflowBounds(chain.Root);

        // Map to a fresh TimeJobEntity tree on every call so re-enqueueing the same built chain yields independent trees;
        // workflow-capable managers persist the instance, tree, static descriptors, and completion row atomically.
        var staticCompensations = new List<PendingStaticCompensation>();
        var totalCompensationBytes = 0L;
        var root = _BuildChainEntity(chain.Root, runCondition: null, staticCompensations, ref totalCompensationBytes);
        if (chain.MaxLateness is { } maxLateness)
        {
            root.MaxLatenessTicks = maxLateness.Ticks;
        }

        if (chain.SchedulePolicyName is { } schedulePolicyName)
        {
            root.SchedulePolicyName = schedulePolicyName;
            root.SchedulePolicyViolationAction = chain.SchedulePolicyViolationAction;
        }

        var persisted = _workflowTimeJobManager is { } workflowManager
            ? await workflowManager
                .AddWorkflowAsync(
                    root,
                    chain.Name,
                    staticCompensations,
                    chain.DeadlineDuration,
                    chain.DeadlineAt,
                    cancellationToken
                )
                .ConfigureAwait(false)
            : await _timeJobManager.AddAsync(root, cancellationToken).ConfigureAwait(false);

        return persisted.Id;
    }

    public Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision = null,
        int limit = JobValueLimits.DefaultWorkflowEventPageLimit,
        CancellationToken cancellationToken = default
    )
    {
        if (afterRevision is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(afterRevision),
                afterRevision,
                "afterRevision must be non-negative."
            );
        }

        if (limit is < 1 or > JobValueLimits.MaxWorkflowEventPageLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                limit,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"limit must be between 1 and {JobValueLimits.MaxWorkflowEventPageLimit}."
                )
            );
        }

        if (_workflowTimeJobManager is not { } workflowManager)
        {
            return Task.FromResult<IReadOnlyList<JobWorkflowEvent>?>(null);
        }

        return workflowManager.GetWorkflowEventsAsync(workflowId, afterRevision, limit, cancellationToken);
    }

    public Task<bool> ResumeCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        if (_workflowTimeJobManager is not { } workflowManager)
        {
            return Task.FromResult(false);
        }

        return workflowManager.ResumeCompensationAsync(workflowId, repair, cancellationToken);
    }

    public Task<bool> SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        if (_workflowTimeJobManager is not { } workflowManager)
        {
            return Task.FromResult(false);
        }

        return workflowManager.SkipCompensationAsync(workflowId, compensationJobId, repair, cancellationToken);
    }

    public Task<bool> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        if (_workflowTimeJobManager is not { } workflowManager)
        {
            return Task.FromResult(false);
        }

        return workflowManager.ResolveWorkflowAsync(workflowId, repair, cancellationToken);
    }

    public Task<bool> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        if (_workflowTimeJobManager is not { } workflowManager)
        {
            return Task.FromResult(false);
        }

        return workflowManager.RetryWorkflowAsync(workflowId, repair, cancellationToken);
    }

    public Task<JobSignalOutcome> SignalAsync<T>(
        JobSignalKey<T> key,
        string occurrence,
        T payload,
        CancellationToken cancellationToken = default
    )
        where T : notnull => SignalAsync(key, occurrence, payload, options: null, cancellationToken);

    public Task<JobSignalOutcome> SignalAsync<T>(
        JobSignalKey<T> key,
        string occurrence,
        T payload,
        JobSignalOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : notnull
    {
        Argument.IsNotNull(key);
        Argument.IsNotNull(payload);
        var validatedOccurrence = JobContract.ValidateName(occurrence);

        if (_workflowTimeJobManager is not { } workflowManager)
        {
            throw new InvalidOperationException("Workflow signals require a workflow-capable time-job manager.");
        }

        var (storedPayload, digest) = JobsValueSerialization.SerializeWithDigest(
            payload,
            typeof(T),
            _serializationOptions,
            _maxJobValueBytes
        );

        return workflowManager.SendWorkflowSignalAsync(
            key.Name,
            key.Version,
            validatedOccurrence,
            digest,
            storedPayload,
            options,
            cancellationToken
        );
    }

    public Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    ) => ScheduleAsync(request, scheduledAt, options: null, cancellationToken);

    public Task<Guid> ScheduleAsync<TArgs>(
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
    {
        return _ScheduleTimeAsync(
            _GetDescriptor<TArgs>(),
            request,
            scheduledAt.ToUniversalTime(),
            delay: null,
            options,
            cancellationToken
        );
    }

    public Task<Guid> ScheduleAsync<TJob>(DateTimeOffset scheduledAt, CancellationToken cancellationToken = default)
        where TJob : IJob => ScheduleAsync<TJob>(scheduledAt, options: null, cancellationToken);

    public Task<Guid> ScheduleAsync<TJob>(
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob
    {
        return _ScheduleTimeAsync<object?>(
            _GetJobDescriptor(typeof(TJob)),
            request: null,
            scheduledAt.ToUniversalTime(),
            delay: null,
            options,
            cancellationToken
        );
    }

    /// <summary>Schedules an ordinary one-shot job due the delay after the store's clock at write time; delay must be non-negative.</summary>
    public Task<Guid> ScheduleAfterAsync<TArgs>(
        TArgs request,
        TimeSpan delay,
        CancellationToken cancellationToken = default
    ) => ScheduleAfterAsync(request, delay, options: null, cancellationToken);

    /// <summary>Schedules an ordinary one-shot job due the delay after the store's clock at write time; delay must be non-negative.</summary>
    public Task<Guid> ScheduleAfterAsync<TArgs>(
        TArgs request,
        TimeSpan delay,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsGreaterThanOrEqualTo(delay, TimeSpan.Zero);
        return _ScheduleTimeAsync(
            _GetDescriptor<TArgs>(),
            request,
            scheduledAt: null,
            delay,
            options,
            cancellationToken
        );
    }

    /// <summary>Schedules an ordinary one-shot job due the delay after the store's clock at write time; delay must be non-negative.</summary>
    public Task<Guid> ScheduleAfterAsync<TJob>(TimeSpan delay, CancellationToken cancellationToken = default)
        where TJob : IJob => ScheduleAfterAsync<TJob>(delay, options: null, cancellationToken);

    /// <summary>Schedules an ordinary one-shot job due the delay after the store's clock at write time; delay must be non-negative.</summary>
    public Task<Guid> ScheduleAfterAsync<TJob>(
        TimeSpan delay,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob
    {
        Argument.IsGreaterThanOrEqualTo(delay, TimeSpan.Zero);
        return _ScheduleTimeAsync<object?>(
            _GetJobDescriptor(typeof(TJob)),
            request: null,
            scheduledAt: null,
            delay,
            options,
            cancellationToken
        );
    }

    public Task<Guid> ScheduleRecurringAsync<TArgs>(
        TArgs request,
        string cronExpression,
        CancellationToken cancellationToken = default
    ) => ScheduleRecurringAsync(request, cronExpression, options: null, cancellationToken);

    public Task<Guid> ScheduleRecurringAsync<TArgs>(
        TArgs request,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    )
    {
        return _ScheduleRecurringAsync(
            _GetDescriptor<TArgs>(),
            request,
            Argument.IsNotNullOrWhiteSpace(cronExpression),
            options,
            cancellationToken
        );
    }

    public Task<Guid> ScheduleRecurringAsync<TJob>(string cronExpression, CancellationToken cancellationToken = default)
        where TJob : IJob => ScheduleRecurringAsync<TJob>(cronExpression, options: null, cancellationToken);

    public Task<Guid> ScheduleRecurringAsync<TJob>(
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob
    {
        return _ScheduleRecurringAsync<object?>(
            _GetJobDescriptor(typeof(TJob)),
            request: null,
            Argument.IsNotNullOrWhiteSpace(cronExpression),
            options,
            cancellationToken
        );
    }

    private async Task<Guid> _ScheduleTimeAsync<TArgs>(
        JobFunctionDescriptor descriptor,
        TArgs request,
        DateTimeOffset? scheduledAt,
        TimeSpan? delay,
        JobOptions? options,
        CancellationToken cancellationToken
    )
    {
        // Resolve returns a non-null record even for a null call, so the idempotency guard below reads a definite
        // value (the parameter stays nullable for the caller).
        var resolved = _policies.Resolve(descriptor, options);
        var entity = new TimeJobEntity
        {
            Function = descriptor.FunctionName,
            ContractVersion = descriptor.ContractVersion,
            CorrelationId = resolved.CorrelationId,
            CausationId = resolved.CausationId,
            Request =
                descriptor.RequestType == null ? null : JobsHelper.CreateJobRequest(request, _serializationOptions),
            ScheduledAt = scheduledAt,
            Description = resolved.Description,
            Retries = resolved.Retries ?? 0,
            RetryDelays = resolved.RetryDelays,
            OnNodeDeath = resolved.OnNodeDeath ?? NodeDeathPolicy.Retry,
            TenantId = resolved.TenantId,
            Culture = resolved.Culture,
            UICulture = resolved.UICulture,
            IsSystemJob = resolved.IsSystemJob,
            MaxLatenessTicks = resolved.MaxLateness?.Ticks,
            SchedulePolicyName = resolved.SchedulePolicyName,
            SchedulePolicyViolationAction = resolved.SchedulePolicyViolationAction,
        };

        // A delayed job keeps ScheduledAt unset and hands its delay to the manager, so the store adds it to its own
        // clock inside the write: an instant computed here would be shifted by this node's skew from the database.
        // An idempotent job needs the resolved entity (function, contract version, final tenant scope), and policy
        // resolution above already validated the key/TTL pair, so the entity is fully built when the manager dedups
        // the reservation against it.
        var write = (resolved.IdempotencyKey, delay) switch
        {
            (null, null) => _timeJobManager.AddAsync(entity, cancellationToken),
            (null, { } after) => _timeJobManager.AddAsync(entity, after, cancellationToken),
            ({ } key, null) => _timeJobManager.AddIdempotentAsync(
                entity,
                key,
                resolved.IdempotencyTtl!.Value,
                cancellationToken
            ),
            ({ } key, { } after) => _timeJobManager.AddIdempotentAsync(
                entity,
                key,
                resolved.IdempotencyTtl!.Value,
                after,
                cancellationToken
            ),
        };

        var persisted = await write.ConfigureAwait(false);
        return persisted.Id;
    }

    private async Task<Guid> _ScheduleRecurringAsync<TArgs>(
        JobFunctionDescriptor descriptor,
        TArgs request,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken
    )
    {
        var policy = _policies.ResolveRecurring(descriptor, options);
        var (onMissedRun, graceSeconds, onOverlap) = CronCreationPolicies.Resolve(
            descriptor.FunctionName,
            _registrationByName(descriptor.FunctionName),
            options,
            _creationDefaults
        );
        var entity = new CronJobEntity
        {
            Function = descriptor.FunctionName,
            ContractVersion = descriptor.ContractVersion,
            CorrelationId = options?.CorrelationId,
            CausationId = options?.CausationId,
            Request =
                descriptor.RequestType == null ? null : JobsHelper.CreateJobRequest(request, _serializationOptions),
            Expression = cronExpression,
            Description = options?.Description,
            TimeZoneId = options?.TimeZoneId,
            SchedulePolicyName = options?.SchedulePolicyName,
            Culture = options?.Culture,
            UICulture = options?.UICulture,
            Retries = policy.Retries ?? 0,
            RetryDelays = policy.RetryDelays,
            OnNodeDeath = policy.OnNodeDeath ?? NodeDeathPolicy.Retry,
            OnMissedRun = onMissedRun,
            MissedRunGraceSeconds = graceSeconds,
            OnOverlap = onOverlap,
        };

        var persisted = await _cronJobManager.AddAsync(entity, cancellationToken).ConfigureAwait(false);
        return persisted.Id;
    }

    private TimeJobEntity _BuildChainEntity(
        JobWorkflowNode node,
        RunCondition? runCondition,
        List<PendingStaticCompensation> staticCompensations,
        ref long totalCompensationBytes
    )
    {
        TimeJobEntity entity;

        if (node.IsWait)
        {
            entity = new TimeJobEntity
            {
                Function = JobContract.WorkflowWaitFunction,
                ContractVersion = JobContract.InitialVersion,
                ScheduledAt = null,
                Retries = 0,
                OnNodeDeath = NodeDeathPolicy.Retry,
                RunCondition = runCondition,
                StepName = node.StepName,
                DecisionPath = node.DecisionPath,
                SignalName = node.SignalName,
                SignalVersion = node.SignalVersion,
                SignalOccurrence = node.SignalOccurrence,
                WaitTimeoutTicks = node.WaitTimeout!.Value.Ticks,
            };
        }
        else
        {
            var descriptor = _ResolveNodeDescriptor(node);
            var options = _policies.Resolve(descriptor, node.Options);
            // A chain is one atomic multi-node tree with a single root identity; per-node idempotency windows would
            // dedup arbitrary subtrees against the root's all-or-nothing insert. Reject before any entity is built.
            if (options.IdempotencyKey is not null)
            {
                throw new ArgumentException(
                    "Chain nodes do not accept idempotency keys; the chain insert is already atomic.",
                    nameof(node)
                );
            }

            entity = new TimeJobEntity
            {
                Function = descriptor.FunctionName,
                ContractVersion = descriptor.ContractVersion,
                CorrelationId = options.CorrelationId,
                CausationId = options.CausationId,
                Request = descriptor.RequestType is null
                    ? null
                    : JobsHelper.CreateBoundedJobRequest(
                        node.Payload!,
                        descriptor.RequestType,
                        _serializationOptions,
                        _serializationOptions.MaxDecompressedRequestBytes
                    ),
                ScheduledAt = node.ScheduledAt?.ToUniversalTime(),
                AuthoredScheduledAt = node.ScheduledAt?.ToUniversalTime(),
                Description = options.Description,
                Retries = options.Retries ?? 0,
                RetryDelays = options.RetryDelays,
                OnNodeDeath = options.OnNodeDeath ?? NodeDeathPolicy.Retry,
                TenantId = options.TenantId,
                Culture = options.Culture,
                UICulture = options.UICulture,
                IsSystemJob = options.IsSystemJob,
                SchedulePolicyName = options.SchedulePolicyName,
                SchedulePolicyViolationAction = options.SchedulePolicyViolationAction,
                RunCondition = runCondition,
                StepName = node.StepName,
                ResultName = node.ResultName,
                ResultVersion = node.ResultVersion,
                DecisionPath = node.DecisionPath,
                DeclaredDecisionPaths =
                    node.DecisionPaths.Count == 0 ? null : [.. node.DecisionPaths.Select(static p => p.Path.Name)],
                HasStaticCompensation = node.StaticCompensation is not null,
                // Only the root has no run condition; a later step inherits no limit from a host policy.
                MaxLatenessTicks = runCondition is null ? options.MaxLateness?.Ticks : null,
            };

            if (node.StaticCompensation is { } staticComp)
            {
                if (staticCompensations.Count >= _maxCompensationsPerWorkflow)
                {
                    throw new InvalidOperationException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"The job workflow exceeds the configured maximum of {_maxCompensationsPerWorkflow} compensation descriptors."
                        )
                    );
                }

                var undoDescriptor = _ResolveCompensationDescriptor(staticComp);
                var undoOptions = _policies.ResolveCompensation(undoDescriptor, staticComp.Options);
                byte[]? undoPayload = null;
                string undoDigest = JobValueLimits.EmptyCompensationRequestDigest;
                var undoBytes = 0;

                if (undoDescriptor.RequestType is not null)
                {
                    (undoPayload, undoDigest, undoBytes) = JobsValueSerialization.SerializeWithDigestAndLength(
                        staticComp.Payload!,
                        undoDescriptor.RequestType,
                        _serializationOptions,
                        _maxCompensationPayloadBytes
                    );
                }

                totalCompensationBytes += undoBytes;
                if (totalCompensationBytes > _maxWorkflowCompensationBytes)
                {
                    throw new InvalidOperationException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Total workflow compensation payload bytes ({totalCompensationBytes}) exceed the configured maximum of {_maxWorkflowCompensationBytes} bytes."
                        )
                    );
                }

                var explicitKey = staticComp.Options?.OperationKey;
                var timeout = staticComp.Options?.AttemptTimeout ?? _defaultCompensationAttemptTimeout;

                staticCompensations.Add(
                    new PendingStaticCompensation(
                        entity,
                        new JobCompensationDescriptorEntity
                        {
                            Ordinal = 0,
                            IsStatic = true,
                            IsArmed = false,
                            Function = undoDescriptor.FunctionName,
                            ContractVersion = undoDescriptor.ContractVersion,
                            HasExplicitOperationKey = explicitKey is not null,
                            OperationKey = explicitKey ?? undoDigest,
                            Request = undoPayload,
                            RequestDigest = undoDigest,
                            RequestPayloadBytes = undoBytes,
                            Description = undoOptions.Description,
                            Retries = undoOptions.Retries ?? 0,
                            RetryDelays = undoOptions.RetryDelays,
                            Culture = undoOptions.Culture,
                            UICulture = undoOptions.UICulture,
                            AttemptTimeoutTicks = timeout.Ticks,
                            State = JobCompensationDescriptorState.Pending,
                        }
                    )
                );
            }
        }

        foreach (var branch in node.Branches)
        {
            entity.Children.Add(
                _BuildChainEntity(branch, RunCondition.OnSuccess, staticCompensations, ref totalCompensationBytes)
            );
        }

        foreach (var decisionPath in node.DecisionPaths)
        {
            if (decisionPath.Root is { } pathRoot)
            {
                var pathEntity = _BuildChainEntity(
                    pathRoot,
                    RunCondition.OnDecision,
                    staticCompensations,
                    ref totalCompensationBytes
                );
                pathEntity.DecisionPath = decisionPath.Path.Name;
                entity.Children.Add(pathEntity);
            }
        }

        if (node.OnSuccess is not null)
        {
            var onSuccess = _BuildChainEntity(
                node.OnSuccess,
                RunCondition.OnSuccess,
                staticCompensations,
                ref totalCompensationBytes
            );
            onSuccess.JoinPolicy = node.OnSuccess.JoinPolicy;
            entity.Children.Add(onSuccess);
        }

        if (node.OnFailure is not null)
        {
            entity.Children.Add(
                _BuildChainEntity(
                    node.OnFailure,
                    RunCondition.OnFailure,
                    staticCompensations,
                    ref totalCompensationBytes
                )
            );
        }

        return entity;
    }

    private JobFunctionDescriptor _ResolveCompensationDescriptor(JobWorkflowStaticCompensation compensation)
    {
        if (compensation.JobType is { } jobType)
        {
            return _GetJobDescriptor(jobType);
        }

        var payloadType = compensation.PayloadType!;
        return _descriptorByRequestType(payloadType)
            ?? throw new JobFunctionNotFoundException(
                $"No registered job handles compensation request type '{payloadType.FullName ?? payloadType.Name}'."
            );
    }

    private void _EnsureWorkflowBounds(JobWorkflowNode root)
    {
        var totalNodes = 0;
        var pending = new Stack<JobWorkflowNode>();
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            totalNodes++;
            if (totalNodes > _maxWorkflowNodes)
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"The job workflow has more than the configured maximum of {_maxWorkflowNodes} nodes."
                    )
                );
            }

            if (node.Branches.Count > _maxFanOutWidth)
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"A fan-out has {node.Branches.Count} branches, which exceeds the configured maximum fan-out width of {_maxFanOutWidth} branches."
                    )
                );
            }

            if (node.DecisionPaths.Count > _maxDecisionPaths)
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"A decider has {node.DecisionPaths.Count} declared paths, which exceeds the configured maximum of {_maxDecisionPaths} decision paths."
                    )
                );
            }

            foreach (var branch in node.Branches)
            {
                pending.Push(branch);
            }

            foreach (var decisionPath in node.DecisionPaths)
            {
                if (decisionPath.Root is { } pathRoot)
                {
                    pending.Push(pathRoot);
                }
            }

            if (node.OnSuccess is not null)
            {
                pending.Push(node.OnSuccess);
            }

            if (node.OnFailure is not null)
            {
                pending.Push(node.OnFailure);
            }
        }
    }

    private JobFunctionDescriptor _ResolveNodeDescriptor(JobWorkflowNode node)
    {
        if (node.JobType is not null)
        {
            return _GetJobDescriptor(node.JobType);
        }

        var requestType = node.PayloadType!;
        return _descriptorByRequestType(requestType) ?? throw new JobFunctionNotFoundException(requestType);
    }

    private JobFunctionDescriptor _GetDescriptor<TArgs>()
    {
        var requestType = typeof(TArgs);
        return _descriptorByRequestType(requestType) ?? throw new JobFunctionNotFoundException(requestType);
    }

    /// <summary>Resolves a job without arguments by its class; a job with arguments is addressed by its argument type.</summary>
    private JobFunctionDescriptor _GetJobDescriptor(Type jobType)
    {
        var descriptor = _descriptorByJobType(jobType) ?? throw new JobFunctionNotFoundException(jobType);
        if (descriptor.RequestType != null)
        {
            throw new ArgumentException(
                $"Job '{descriptor.FunctionName}' takes arguments; schedule it through its argument type.",
                nameof(jobType)
            );
        }

        return descriptor;
    }
}
