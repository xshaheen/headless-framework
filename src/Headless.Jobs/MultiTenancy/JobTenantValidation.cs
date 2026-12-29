// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;

namespace Headless.Jobs;

/// <summary>
/// Shared schedule-time tenant validation rules. Applied by both the root resolution
/// (<see cref="TenantPropagationScheduleMiddleware"/>) and the chain-descendant walk in <c>JobsManager</c> — the two
/// call sites cannot share a resolver because the middleware sees only <c>BaseJobEntity</c> while the descendant walk
/// needs the generic <c>Children</c> collection, but the rules and messages must not drift apart.
/// </summary>
internal static class JobTenantValidation
{
    /// <summary>Shared rejection message for any path that finds a tenant on a cron definition.</summary>
    internal const string CronSystemScopeMessage =
        "Cron definitions are always system scope and cannot carry a tenant identifier.";

    /// <summary>Shared rejection message for the opt-in lateral cross-tenant guard.</summary>
    internal const string CrossTenantEnqueueMessage =
        "The explicit tenant identifier differs from the present ambient tenant; cross-tenant enqueue is rejected "
        + "because RejectCrossTenantEnqueue is enabled.";

    /// <summary>
    /// Returns whether <paramref name="explicitTenantId"/> targets a different tenant than the present ambient
    /// tenant; throws when <paramref name="rejectCrossTenant"/> is enabled. A blank ambient is not a real tenant
    /// and never counts as a mismatch, so explicit values from system scope are always honored.
    /// </summary>
    internal static bool CheckCrossTenant(string explicitTenantId, string? ambientTenantId, bool rejectCrossTenant)
    {
        var crossTenant =
            !string.IsNullOrWhiteSpace(ambientTenantId)
            && !string.Equals(ambientTenantId, explicitTenantId, StringComparison.Ordinal);

        if (crossTenant && rejectCrossTenant)
        {
            throw new JobValidationException(CrossTenantEnqueueMessage);
        }

        return crossTenant;
    }

    /// <summary>
    /// Rejects a blank, over-length, surrounding-whitespace, control-character, or unpaired-surrogate tenant identifier.
    /// Never prints the identifier in exception messages.
    /// </summary>
    internal static void ValidateTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new JobValidationException("A tenant identifier must not be blank.");
        }

        if (tenantId.Length > JobsTenancyOptions.TenantIdMaxLength)
        {
            throw new JobValidationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The tenant identifier length ({tenantId.Length}) exceeds the maximum of {JobsTenancyOptions.TenantIdMaxLength}."
                )
            );
        }

        if (!JobContract.HasPortableCharacters(tenantId))
        {
            throw new JobValidationException(
                "A tenant identifier cannot have surrounding white space or contain control characters or invalid Unicode."
            );
        }
    }

    /// <summary>
    /// Repeats the root's checks on the tenant the schedule pipeline ended with. Application middleware runs after
    /// <see cref="TenantPropagationScheduleMiddleware"/>, so it can still change the tenant or mark a system job.
    /// </summary>
    internal static void ValidateFinalTenant(
        BaseJobEntity job,
        string? ambientTenantId,
        bool rejectCrossTenant,
        bool tenantRequired
    )
    {
        if (job is CronJobEntity)
        {
            if (job.TenantId is not null)
            {
                throw new JobValidationException(CronSystemScopeMessage);
            }

            return;
        }

        if (job.IsSystemJob)
        {
            ValidateSystemJob(job.TenantId, ambientPresent: !string.IsNullOrWhiteSpace(ambientTenantId));

            return;
        }

        if (job.TenantId is { } tenantId)
        {
            ValidateTenantId(tenantId);
            CheckCrossTenant(tenantId, ambientTenantId, rejectCrossTenant);

            return;
        }

        if (tenantRequired)
        {
            throw new MissingTenantContextException();
        }
    }

    /// <summary>Rejects the system-job contradiction and escalation cases.</summary>
    internal static void ValidateSystemJob(string? explicitTenantId, bool ambientPresent)
    {
        if (explicitTenantId is not null)
        {
            throw new JobValidationException("A system job cannot also specify an explicit tenant identifier.");
        }

        if (ambientPresent)
        {
            throw new JobValidationException(
                "A system job cannot be scheduled while an ambient tenant is present; tenant code cannot escalate to system scope."
            );
        }
    }
}
