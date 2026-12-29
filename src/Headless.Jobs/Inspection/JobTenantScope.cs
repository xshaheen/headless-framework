// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// The tenant rule of job reads and payload erasure. It is stricter than enqueue: a caller inside a tenant reaches that
/// tenant only, whether or not cross-tenant enqueue is rejected. Never prints a tenant identifier.
/// </summary>
internal static class JobTenantScope
{
    private const string _RefusedMessage =
        "A caller inside a tenant scope can reach only that tenant's jobs; system scope, another tenant, and "
        + "JobTenantFilter.Any are refused. Leave the tenant unset to use the ambient one.";

    internal static JobTenantFilter Resolve(JobTenantFilter? requested, string? ambientTenantId)
    {
        // A blank ambient is not a real tenant, as for enqueue.
        if (string.IsNullOrWhiteSpace(ambientTenantId))
        {
            return requested ?? JobTenantFilter.Any;
        }

        if (requested is null)
        {
            return JobTenantFilter.Of(ambientTenantId);
        }

        if (!requested.IncludeAll && string.Equals(requested.TenantId, ambientTenantId, StringComparison.Ordinal))
        {
            return requested;
        }

        throw new InvalidOperationException(_RefusedMessage);
    }

    internal static void EnsureAllowed(JobKeyScope scope, string? ambientTenantId)
    {
        _ = Resolve(
            scope.TenantId is null ? JobTenantFilter.System : JobTenantFilter.Of(scope.TenantId),
            ambientTenantId
        );
    }
}
