// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs.Internal;

/// <summary>What <see cref="JobOptions"/> may hold on a scheduling call and in a host's startup policy.</summary>
internal static class JobOptionsRules
{
    /// <summary>Validates options that apply to every run of a job on this host, which carry no per-call value.</summary>
    internal static JobOptions Snapshot(JobOptions options)
    {
        Argument.IsNotNull(options);
        Validate(options);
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
            || options.DisableMaxLateness
            || options.SchedulePolicyName is not null
        )
        {
            throw new ArgumentException(
                "Startup job policies accept only node-death and maximum-lateness settings. Supply invocation metadata "
                    + "on each call.",
                nameof(options)
            );
        }

        return options;
    }

    /// <summary>Validates the values of <paramref name="options"/>.</summary>
    internal static void Validate(JobOptions options)
    {
        if (options.Retries < 0 || options.RetryDelays?.Any(static delay => delay < TimeSpan.Zero) == true)
        {
            throw new ArgumentException("Job retries and retry delays must be non-negative.", nameof(options));
        }

        if (options.OnNodeDeath is { } policy && !Enum.IsDefined(policy))
        {
            throw new ArgumentException("The node-death policy must be a defined value.", nameof(options));
        }

        if (options.MaxLateness is { } maxLateness)
        {
            JobContract.ValidateMaxLateness(maxLateness, nameof(options));
            if (options.DisableMaxLateness)
            {
                throw new ArgumentException("A job cannot both set and disable its maximum lateness.", nameof(options));
            }
        }

        if (options.SchedulePolicyName is { } policyName)
        {
            JobContract.ValidateName(policyName);
        }

        if (!Enum.IsDefined(options.SchedulePolicyViolationAction))
        {
            throw new ArgumentException(
                "The schedule policy violation action must be a defined value.",
                nameof(options)
            );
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
