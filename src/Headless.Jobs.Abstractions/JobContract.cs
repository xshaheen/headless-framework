// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Storage-independent identity rules for durable Jobs contracts.</summary>
[PublicAPI]
public static class JobContract
{
    /// <summary>Maximum function-name length in UTF-16 code units.</summary>
    public const int NameMaxLength = 200;

    /// <summary>Maximum schema-version length in UTF-16 code units.</summary>
    public const int VersionMaxLength = 100;

    /// <summary>Maximum culture tag length in UTF-16 code units for <c>Culture</c> and <c>UICulture</c>.</summary>
    public const int CultureMaxLength = 128;

    /// <summary>The initial payload schema version used when a contract does not declare another version.</summary>
    public const string InitialVersion = "1";

    /// <summary>
    /// Reserved internal function name stamped on the hidden workflow completion time-job row. Callers cannot register
    /// or enqueue this function, and hosts run it regardless of <c>RunOnly</c> filters.
    /// </summary>
    public const string WorkflowCompletionFunction = "__headless_workflow_complete";

    /// <summary>Returns <see langword="true"/> when <paramref name="function"/> is the reserved workflow completion function.</summary>
    public static bool IsWorkflowCompletionFunction(string? function) =>
        string.Equals(function, WorkflowCompletionFunction, StringComparison.Ordinal);

    /// <summary>
    /// Evaluates tenant access for a workflow read or cancel against the instance's <paramref name="instanceTenantId"/>.
    /// A system-scope instance (<see langword="null"/>) is refused to a caller inside a tenant, and another tenant's
    /// instance is refused when <paramref name="rejectCrossTenant"/> is <see langword="true"/>.
    /// </summary>
    public static bool IsWorkflowTenantAllowed(string? instanceTenantId, string? callerTenantId, bool rejectCrossTenant)
    {
        var callerHasTenant = !string.IsNullOrWhiteSpace(callerTenantId);

        if (instanceTenantId is null)
        {
            return !callerHasTenant;
        }

        if (
            rejectCrossTenant
            && callerHasTenant
            && !string.Equals(instanceTenantId, callerTenantId, StringComparison.Ordinal)
        )
        {
            return false;
        }

        return true;
    }

    internal static string ValidateName(string value) => _Validate(value, NameMaxLength, nameof(value));

    internal static string ValidateVersion(string value) => _Validate(value, VersionMaxLength, nameof(value));

    /// <summary>
    /// Canonical non-null reservation scope: <c>S</c> for system scope and <c>T:{tenant-id}</c> for tenant scope.
    /// Stored on the reservation row so uniqueness never depends on nullable-column unique-index semantics, which
    /// differ between PostgreSQL and SQL Server.
    /// </summary>
    internal static string CanonicalScopeKey(string? tenantId) => tenantId is null ? "S" : "T:" + tenantId;

    /// <summary>Lower bound of an idempotency window's TTL.</summary>
    internal static readonly TimeSpan IdempotencyTtlMinimum = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound of an idempotency window's TTL.</summary>
    internal static readonly TimeSpan IdempotencyTtlMaximum = TimeSpan.FromDays(30);

    /// <summary>
    /// Validates an idempotency TTL. Called by every public entry that accepts one — option resolution, the
    /// manager, and both provider kernels — because an out-of-bounds TTL (worst case zero/negative) silently
    /// disables deduplication instead of failing loudly.
    /// </summary>
    internal static void ValidateIdempotencyTtl(TimeSpan ttl)
    {
        if (ttl < IdempotencyTtlMinimum || ttl > IdempotencyTtlMaximum)
        {
            throw new ArgumentException(
                $"An idempotency key requires a TTL between {IdempotencyTtlMinimum} and {IdempotencyTtlMaximum}.",
                nameof(ttl)
            );
        }
    }

    private static string _Validate(string value, int maximumLength, string parameterName)
    {
        if (
            string.IsNullOrWhiteSpace(value)
            || value.Length > maximumLength
            || char.IsWhiteSpace(value[0])
            || char.IsWhiteSpace(value[^1])
        )
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Job contract identities must contain 1 to {maximumLength} characters without surrounding whitespace."
                ),
                parameterName
            );
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (
                char.IsControl(value[i])
                || (
                    char.IsSurrogate(value[i])
                    && (!char.IsHighSurrogate(value[i]) || i + 1 == value.Length || !char.IsLowSurrogate(value[++i]))
                )
            )
            {
                throw new ArgumentException(
                    "Job contract identities cannot contain control characters or invalid Unicode.",
                    parameterName
                );
            }
        }

        return value;
    }
}
