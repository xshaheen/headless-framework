// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Reliability;

namespace Headless.Jobs;

internal sealed class JobSchedulingPolicies
{
    internal static readonly JobSchedulingPolicies Empty = new(new JobOptions(), [], []);
    private readonly JobOptions _defaults;
    private readonly Dictionary<Type, JobOptions> _byRequest;
    private readonly Dictionary<string, JobOptions> _byFunction;
    private readonly JobFunctionRegistry? _registry;

    internal JobSchedulingPolicies(
        JobOptions defaults,
        Dictionary<Type, JobOptions> byRequest,
        Dictionary<string, JobOptions> byFunction,
        JobFunctionRegistry? registry = null
    )
    {
        _defaults = Snapshot(defaults);
        _byRequest = byRequest.ToDictionary(pair => pair.Key, pair => Snapshot(pair.Value));
        _byFunction = byFunction.ToDictionary(pair => pair.Key, pair => Snapshot(pair.Value), StringComparer.Ordinal);
        _registry = registry;
    }

    /// <summary>
    /// Combines the host's defaults and request-type overrides with the per-job options and failure policies frozen
    /// into the host's registry.
    /// </summary>
    internal JobSchedulingPolicies WithRegistry(JobFunctionRegistry registry) =>
        new(_defaults, _byRequest, registry.OptionsByFunction.ToDictionary(StringComparer.Ordinal), registry);

    internal void Validate(JobFunctionRegistry registry)
    {
        foreach (var request in _byRequest.Keys)
        {
            if (!registry.DescriptorsByRequestType.ContainsKey(request))
            {
                throw new InvalidOperationException(
                    $"Configured job request '{request}' has no generated handler in this host."
                );
            }
        }

        foreach (var function in _byFunction.Keys)
        {
            if (!registry.Descriptors.TryGetValue(function, out var descriptor))
            {
                throw new InvalidOperationException($"Configured job '{function}' is not registered in this host.");
            }

            if (descriptor.RequestType is { } requestType && _byRequest.ContainsKey(requestType))
            {
                throw new InvalidOperationException(
                    $"Job '{function}' is configured by both Tune options and ConfigureJob<{requestType.Name}>. Choose one."
                );
            }
        }
    }

    internal JobOptions ResolveRecurring(JobFunctionDescriptor descriptor, RecurringJobOptions? call) =>
        Resolve(
            descriptor,
            new JobOptions
            {
                Retries = call?.Retries,
                RetryDelays = call?.RetryDelays,
                OnNodeDeath = call?.OnNodeDeath,
            }
        );

    /// <summary>
    /// Resolves frozen execution policy for a static or dynamic compensation undo registration.
    /// Rejects per-function incompatible node-death policies (anything other than <see cref="NodeDeathPolicy.Retry"/>)
    /// and always freezes <see cref="NodeDeathPolicy.Retry"/>.
    /// </summary>
    internal JobOptions ResolveCompensation(JobFunctionDescriptor descriptor, JobCompensationOptions? call)
    {
        var function = _byFunction.GetValueOrDefault(descriptor.FunctionName)
            ?? (descriptor.RequestType is { } requestType ? _byRequest.GetValueOrDefault(requestType) : null);

        if (function?.OnNodeDeath is { } configuredPolicy && configuredPolicy != NodeDeathPolicy.Retry)
        {
            throw new InvalidOperationException(
                $"Compensation undo job '{descriptor.FunctionName}' configures incompatible node-death policy '{configuredPolicy}'; undo jobs require NodeDeathPolicy.Retry."
            );
        }

        var (culture, uiCulture) = JobCultureValidation.ResolveForSchedule(
            call?.Culture,
            call?.UICulture,
            captureAmbient: false
        );

        return Resolve(
            descriptor,
            new JobOptions
            {
                Description = call?.Description,
                Retries = call?.Retries,
                RetryDelays = call?.RetryDelays,
                Culture = culture,
                UICulture = uiCulture,
                OnNodeDeath = NodeDeathPolicy.Retry,
            }
        );
    }

    /// <summary>
    /// Resolves the options a scheduling call stores. A call that supplies a retry count keeps it, with only its own
    /// retry delays; otherwise the job's failure policy is flattened into the stored count and delays, and a call's own
    /// delays, when supplied, replace the flattened ones.
    /// </summary>
    internal JobOptions Resolve(JobFunctionDescriptor descriptor, JobOptions? call)
    {
        var function = _byFunction.GetValueOrDefault(descriptor.FunctionName)
            ?? (descriptor.RequestType is { } requestType ? _byRequest.GetValueOrDefault(requestType) : null);
        int retries;
        TimeSpan[]? retryDelays;
        if (call?.Retries is { } callRetries)
        {
            retries = callRetries;
            retryDelays = call.RetryDelays?.ToArray();
        }
        else
        {
            (retries, var flattenedDelays) = _FlattenedFailurePolicy(descriptor.FunctionName);
            retryDelays = call?.RetryDelays?.ToArray() ?? flattenedDelays;
        }

        var result = (call ?? _defaults) with
        {
            Retries = retries,
            RetryDelays = retryDelays,
            OnNodeDeath = call?.OnNodeDeath ?? function?.OnNodeDeath ?? _defaults.OnNodeDeath ?? NodeDeathPolicy.Retry,
            // The idempotency window is per call by contract: it is never inherited from host/function policy
            // (Snapshot rejects it there), so only the call's own key and TTL survive resolution.
            IdempotencyKey = call?.IdempotencyKey,
            IdempotencyTtl = call?.IdempotencyTtl,
        };
        _ValidateOptions(result);

        // Only after validation: cutting a delay a few ticks below zero makes it a valid zero.
        return result with
        {
            RetryDelays = _ToStoredPrecision(retryDelays),
        };
    }

    /// <summary>
    /// Flattens <paramref name="policy"/> into the retry count and retry delays a job row stores: the immediate
    /// plus the delayed retries, with zero for each immediate retry and then each delayed retry's delay
    /// before jitter.
    /// </summary>
    /// <remarks>
    /// Jitter cannot be stored per row, so the stored delay is the deterministic base delay.
    /// </remarks>
    internal static (int Retries, TimeSpan[]? RetryDelays) Flatten(FailurePolicyDefinition policy)
    {
        var retries = policy.ImmediateRetries + policy.DelayedRetries;
        if (retries == 0)
        {
            return (0, null);
        }

        var delays = new TimeSpan[retries];
        for (var delayedAttempt = 1; delayedAttempt <= policy.DelayedRetries; delayedAttempt++)
        {
            delays[policy.ImmediateRetries + delayedAttempt - 1] = policy.GetDelayedRetryBaseDelay(delayedAttempt);
        }

        return (retries, delays);
    }

    // PostgreSQL keeps an interval to the microsecond, so a finer delay would read back different from the one a repeated
    // compensation registration carries, and the store would refuse the repeat as a conflict.
    private static TimeSpan[]? _ToStoredPrecision(TimeSpan[]? delays)
    {
        for (var i = 0; i < delays?.Length; i++)
        {
            delays[i] -= TimeSpan.FromTicks(delays[i].Ticks % TimeSpan.TicksPerMicrosecond);
        }

        return delays;
    }

    internal static JobOptions Snapshot(JobOptions options)
    {
        Argument.IsNotNull(options);
        _ValidateOptions(options);
        if (options.Retries is not null || options.RetryDelays is not null)
        {
            throw new ArgumentException(
                "Startup job policies do not accept retries or retry delays: a job's retries come from its "
                    + "FailurePolicy. Declare one with [Job(FailurePolicy = typeof(...))], replace it with "
                    + "Tune(...).FailurePolicy(...), or set the host default with DefaultFailurePolicy(...). A "
                    + "scheduling call's WithRetries and WithRetryDelays still override the stored retries.",
                nameof(options)
            );
        }

        if (
            options.CorrelationId is not null
            || options.CausationId is not null
            || options.Description is not null
            || options.TenantId is not null
            || options.Culture is not null
            || options.UICulture is not null
            || options.IsSystemJob
            || options.IdempotencyKey is not null
        )
        {
            throw new ArgumentException(
                "Startup job policies accept only node-death settings. Supply invocation metadata on each call.",
                nameof(options)
            );
        }

        return options;
    }

    // Only a hand-built scheduler has no registry. A host's catalog refuses a job that has no policy, so there is
    // nothing to fall back to here except no retries.
    private (int Retries, TimeSpan[]? RetryDelays) _FlattenedFailurePolicy(string functionName) =>
        _registry?.GetFlattenedFailurePolicy(functionName) ?? Flatten(FailurePolicyDefinition.None);

    private static void _ValidateOptions(JobOptions options)
    {
        if (options.Retries < 0 || options.RetryDelays?.Any(static delay => delay < TimeSpan.Zero) == true)
        {
            throw new ArgumentException("Job retries and retry delays must be non-negative.", nameof(options));
        }

        if (options.OnNodeDeath is { } policy && !Enum.IsDefined(policy))
        {
            throw new ArgumentException("The node-death policy must be a defined value.", nameof(options));
        }

        if (options.IdempotencyKey is { } key)
        {
            // Same bounded-string rules as every other durable Jobs identity, so one validator and one collation
            // story cover JobKey, contract names, and idempotency keys. TTL bounds live in JobContract beside the
            // other identity rules; every public surface that accepts a TTL validates through the same member.
            JobContract.ValidateName(key);
            if (options.IdempotencyTtl is not { } ttl)
            {
                throw new ArgumentException(
                    "An idempotency key requires a TTL; supply both or neither.",
                    nameof(options)
                );
            }

            JobContract.ValidateIdempotencyTtl(ttl);
        }
        else if (options.IdempotencyTtl is not null)
        {
            throw new ArgumentException(
                "An idempotency TTL requires its idempotency key; supply both or neither.",
                nameof(options)
            );
        }
    }
}
