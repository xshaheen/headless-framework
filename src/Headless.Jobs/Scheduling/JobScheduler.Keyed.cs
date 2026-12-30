// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Jobs;

internal sealed partial class JobScheduler
{
    public Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    ) => ScheduleKeyedAsync(key, request, scheduledAt, options: null, cancellationToken);

    public Task<JobScheduleResult> ScheduleKeyedAsync<TArgs>(
        JobKey key,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) =>
        _ScheduleKeyedAsync(
            key,
            _GetKeyedDescriptor<TArgs>(),
            request,
            scheduledAt,
            options,
            expectedGeneration: null,
            cancellationToken
        );

    public Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob => ScheduleKeyedAsync<TJob>(key, scheduledAt, options: null, cancellationToken);

    public Task<JobScheduleResult> ScheduleKeyedAsync<TJob>(
        JobKey key,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob =>
        _ScheduleKeyedAsync<object?>(
            key,
            _GetJobDescriptor(typeof(TJob)),
            request: null,
            scheduledAt,
            options,
            expectedGeneration: null,
            cancellationToken
        );

    public Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    ) => ReplaceKeyedAsync(key, expectedGeneration, request, scheduledAt, options: null, cancellationToken);

    public Task<JobScheduleResult> ReplaceKeyedAsync<TArgs>(
        JobKey key,
        long expectedGeneration,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    ) =>
        _ScheduleKeyedAsync(
            key,
            _GetKeyedDescriptor<TArgs>(),
            request,
            scheduledAt,
            options,
            expectedGeneration,
            cancellationToken
        );

    public Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob =>
        ReplaceKeyedAsync<TJob>(key, expectedGeneration, scheduledAt, options: null, cancellationToken);

    public Task<JobScheduleResult> ReplaceKeyedAsync<TJob>(
        JobKey key,
        long expectedGeneration,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        CancellationToken cancellationToken = default
    )
        where TJob : IJob =>
        _ScheduleKeyedAsync<object?>(
            key,
            _GetJobDescriptor(typeof(TJob)),
            request: null,
            scheduledAt,
            options,
            expectedGeneration,
            cancellationToken
        );

    public Task<JobScheduleResult> CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        _ = _descriptorByName(scope.Function) ?? throw new JobFunctionNotFoundException(scope.Function);
        return _timeJobManager.CancelKeyedAsync(scope, key, expectedGeneration, cancellationToken);
    }

    private JobFunctionDescriptor _GetKeyedDescriptor<TArgs>()
    {
        if (typeof(TArgs) == typeof(JobWorkflow))
        {
            throw new NotSupportedException(
                "Keyed JobWorkflow scheduling and control are unsupported. A JobWorkflow is a static conditional continuation tree."
            );
        }

        return _GetDescriptor<TArgs>();
    }

    private Task<JobScheduleResult> _ScheduleKeyedAsync<TArgs>(
        JobKey key,
        JobFunctionDescriptor descriptor,
        TArgs request,
        DateTimeOffset scheduledAt,
        JobOptions? options,
        long? expectedGeneration,
        CancellationToken cancellationToken
    )
    {
        options = _policies.Resolve(descriptor, options);
        // Keyed scheduling already has its own deduplication identity; a second window on top of it is ambiguous
        // (which identity wins on a repeat?), so reject the combination before any entity is built.
        if (options.IdempotencyKey is not null)
        {
            throw new ArgumentException(
                "Keyed scheduling carries its own deduplication identity and does not accept an idempotency key.",
                nameof(options)
            );
        }

        var entity = new TimeJobEntity
        {
            Function = descriptor.FunctionName,
            ContractVersion = descriptor.ContractVersion,
            CorrelationId = options?.CorrelationId,
            CausationId = options?.CausationId,
            Request = descriptor.RequestType is null
                ? null
                : JobsHelper.CreateJobRequest(request, _serializationOptions),
            ScheduledAt = scheduledAt,
            Description = options?.Description,
            Retries = options?.Retries ?? 0,
            RetryDelays = options?.RetryDelays,
            OnNodeDeath = options?.OnNodeDeath ?? NodeDeathPolicy.Retry,
            TenantId = options?.TenantId,
            Culture = options?.Culture,
            UICulture = options?.UICulture,
            IsSystemJob = options?.IsSystemJob ?? false,
            MaxLatenessTicks = options?.MaxLateness?.Ticks,
            SchedulePolicyName = options?.SchedulePolicyName,
            SchedulePolicyViolationAction = options?.SchedulePolicyViolationAction ?? default,
        };
        return _timeJobManager.ScheduleKeyedAsync(key, entity, expectedGeneration, cancellationToken);
    }
}
