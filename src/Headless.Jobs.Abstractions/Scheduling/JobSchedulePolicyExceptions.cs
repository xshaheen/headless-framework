// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable MA0048 // Topic file grouping the three schedule policy failures.

using System.Globalization;
using Headless.Primitives;

namespace Headless.Jobs;

/// <summary>Thrown when a schedule policy refuses an instant under <see cref="SchedulePolicyViolationAction.Reject"/>.</summary>
public sealed class JobSchedulePolicyRejectedException(string policyName, DateTimeOffset requestedAt, string reason)
    : Exception($"Schedule policy '{policyName}' does not allow {requestedAt:O}: {reason}.")
{
    /// <summary>Gets the policy that refused the instant.</summary>
    public string PolicyName { get; } = policyName;

    /// <summary>Gets the refused instant.</summary>
    public DateTimeOffset RequestedAt { get; } = requestedAt;

    /// <summary>Gets why the instant is excluded.</summary>
    public string Reason { get; } = reason;

    /// <summary>Gets the error to answer a client with.</summary>
#pragma warning disable CA1822 // An exception exposes its client error as instance state, like the other framework exceptions.
    public Error Error => JobsErrors.SchedulePolicyRejected();
#pragma warning restore CA1822
}

/// <summary>Thrown when a schedule names a policy the store does not hold.</summary>
public sealed class JobSchedulePolicyNotFoundException(string policyName)
    : Exception($"Schedule policy '{policyName}' does not exist. Seed it or create it before scheduling against it.")
{
    /// <summary>Gets the missing policy name.</summary>
    public string PolicyName { get; } = policyName;
}

/// <summary>Thrown when a policy cannot be deleted because a cron definition or another policy references it.</summary>
public sealed class JobSchedulePolicyInUseException(
    string policyName,
    int cronJobCount,
    IReadOnlyList<string> policyNames
)
    : Exception(
        string.Create(
            CultureInfo.InvariantCulture,
            $"Schedule policy '{policyName}' is referenced by {cronJobCount} cron definition(s) and {policyNames.Count} policy(ies), so it cannot be deleted."
        )
    )
{
    /// <summary>Gets the policy that was not deleted.</summary>
    public string PolicyName { get; } = policyName;

    /// <summary>Gets the number of cron definitions, active or paused, that reference the policy.</summary>
    public int CronJobCount { get; } = cronJobCount;

    /// <summary>Gets the policies that require or exclude it.</summary>
    public IReadOnlyList<string> ReferencingPolicyNames { get; } = policyNames;
}
