// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>Storage-independent identity rules for durable Jobs contracts.</summary>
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

    /// <summary>
    /// Reserved internal function name stamped on durable workflow wait rows. Callers cannot register or enqueue this
    /// function directly; every host runs it regardless of <c>RunOnly</c> filters, and it stays visible in workflow
    /// step counts and the dashboard.
    /// </summary>
    public const string WorkflowWaitFunction = "__headless_workflow_wait";

    /// <summary>Returns <see langword="true"/> when <paramref name="function"/> is the reserved workflow completion function.</summary>
    public static bool IsWorkflowCompletionFunction(string? function) =>
        string.Equals(function, WorkflowCompletionFunction, StringComparison.Ordinal);

    /// <summary>Returns <see langword="true"/> when <paramref name="function"/> is the reserved workflow wait function.</summary>
    public static bool IsWorkflowWaitFunction(string? function) =>
        string.Equals(function, WorkflowWaitFunction, StringComparison.Ordinal);

    /// <summary>Returns <see langword="true"/> when <paramref name="function"/> is any reserved internal workflow function.</summary>
    public static bool IsReservedWorkflowFunction(string? function) =>
        IsWorkflowCompletionFunction(function) || IsWorkflowWaitFunction(function);

    /// <summary>
    /// Upper bound for a wait timeout so adding it to any store UTC instant never overflows <see cref="DateTimeOffset"/> or
    /// SQL Server <c>datetimeoffset</c> (<c>9999-12-31</c>).
    /// </summary>
    internal static readonly TimeSpan MaxSafeWaitTimeout = TimeSpan.FromDays(365 * 1000);

    /// <summary>
    /// Upper bound for a per-job execution timeout in seconds (30 days), safely below .NET timer limits
    /// (<c>uint.MaxValue - 1</c> ms ≈ 49.7 days) so <see cref="TimeProvider.CreateTimer"/> never throws at runtime.
    /// </summary>
    internal const int MaxExecutionTimeoutSeconds = 30 * 24 * 60 * 60;

    /// <summary>Upper bound for a per-job execution timeout (30 days).</summary>
    internal static readonly TimeSpan MaxExecutionTimeout = TimeSpan.FromSeconds(MaxExecutionTimeoutSeconds);

    /// <summary>Validates a per-job execution timeout: positive, finite, and at most <see cref="MaxExecutionTimeout"/>.</summary>
    internal static TimeSpan ValidateExecutionTimeout(TimeSpan timeout, string parameterName = "timeout")
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan || timeout > MaxExecutionTimeout)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                timeout,
                $"Execution timeout must be greater than zero and at most {MaxExecutionTimeout} (30 days). Use NoTimeout() or TimeoutSeconds = 0 to disable a host default."
            );
        }

        return timeout;
    }

    /// <summary>Validates a workflow wait timeout: positive, finite, and non-overflowing.</summary>
    internal static TimeSpan ValidateWaitTimeout(TimeSpan timeout, string parameterName = "timeout")
    {
        Argument.IsPositive(timeout, parameterName);
        Argument.IsLessThanOrEqualTo(
            timeout,
            MaxSafeWaitTimeout,
            "Wait timeout must be positive, finite, and must not overflow.",
            parameterName
        );

        return timeout;
    }

    /// <summary>Validates a maximum lateness: positive, finite, and non-overflowing.</summary>
    internal static TimeSpan ValidateMaxLateness(TimeSpan maxLateness, string parameterName = "maxLateness")
    {
        Argument.IsPositive(maxLateness, parameterName);
        Argument.IsLessThanOrEqualTo(
            maxLateness,
            MaxSafeWaitTimeout,
            "Maximum lateness must be positive, finite, and must not overflow.",
            parameterName
        );

        return maxLateness;
    }

    /// <summary>Validates a relative workflow deadline duration: positive, finite, and non-overflowing.</summary>
    internal static TimeSpan ValidateWorkflowDeadline(TimeSpan duration, string parameterName = "duration")
    {
        Argument.IsPositive(duration, parameterName);
        Argument.IsLessThanOrEqualTo(
            duration,
            MaxSafeWaitTimeout,
            "Workflow deadline duration must be positive, finite, and must not overflow.",
            parameterName
        );

        return duration;
    }

    /// <summary>
    /// Computes <paramref name="anchor"/> plus <paramref name="duration"/>, throwing
    /// <see cref="ArgumentOutOfRangeException"/> if the sum would overflow <see cref="DateTimeOffset.MaxValue"/>.
    /// </summary>
    internal static DateTimeOffset SafeAddOffsetStrict(
        DateTimeOffset anchor,
        TimeSpan duration,
        string parameterName = "duration"
    )
    {
        var maxRemaining = DateTimeOffset.MaxValue - anchor;
        Argument.IsLessThanOrEqualTo(
            duration,
            maxRemaining,
            "Duration overflows the maximum representable UTC instant.",
            parameterName
        );

        return anchor + duration;
    }

    /// <summary>
    /// Computes the authoritative UTC timeout deadline of an armed workflow wait from its immutable
    /// <paramref name="waitArmedAt"/> and <paramref name="waitTimeoutTicks"/> so retry backoff on
    /// <c>ScheduledAt</c> can never extend the deadline or reopen an expired wait.
    /// </summary>
    internal static DateTimeOffset? AuthoritativeWaitDeadline(
        DateTimeOffset? waitArmedAt,
        long? waitTimeoutTicks,
        DateTimeOffset? fallbackScheduledAt
    ) =>
        waitArmedAt is { } armedAt && waitTimeoutTicks is > 0
            ? SafeAddOffsetStrict(armedAt, TimeSpan.FromTicks(waitTimeoutTicks.Value))
            : fallbackScheduledAt;

    /// <summary>
    /// Computes <paramref name="anchor"/> plus <paramref name="duration"/>, clamping to
    /// <see cref="DateTimeOffset.MaxValue"/> if <paramref name="duration"/> would overflow.
    /// </summary>
    internal static DateTimeOffset SafeAddOffset(DateTimeOffset anchor, TimeSpan duration)
    {
        var maxRemaining = DateTimeOffset.MaxValue - anchor;
        return duration >= maxRemaining ? DateTimeOffset.MaxValue : anchor + duration;
    }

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

    /// <summary>
    /// Rejects specifying both a relative deadline duration and an absolute deadline instant, and validates any
    /// supplied duration before opening a workflow store transaction.
    /// </summary>
    internal static void ValidateWorkflowDeadlinePair(
        TimeSpan? deadlineDuration,
        DateTimeOffset? deadlineAt,
        string durationParamName = "deadlineDuration"
    )
    {
        if (deadlineDuration is not null && deadlineAt is not null)
        {
            throw new InvalidOperationException(
                "A workflow cannot specify both a relative deadline duration and an absolute deadline instant."
            );
        }

        if (deadlineDuration is { } validatedDuration)
        {
            ValidateWorkflowDeadline(validatedDuration, durationParamName);
        }
    }

    /// <summary>
    /// Resolves the persisted UTC workflow deadline from either a store-clock relative duration or an explicit
    /// absolute instant, rejecting overflow.
    /// </summary>
    internal static DateTimeOffset? ResolveWorkflowDeadlineAt(
        TimeSpan? deadlineDuration,
        DateTimeOffset? absoluteDeadlineAt,
        DateTimeOffset storeNow,
        string durationParamName = "deadlineDuration"
    ) =>
        deadlineDuration is { } duration
            ? SafeAddOffsetStrict(storeNow, duration, durationParamName)
            : absoluteDeadlineAt?.ToUniversalTime();

    /// <summary>
    /// Returns whether <paramref name="value"/> has no leading or trailing white space, no control characters, and no
    /// unpaired UTF-16 surrogates, so every database engine compares and stores it identically.
    /// </summary>
    internal static bool HasPortableCharacters(string value)
    {
        if (value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            return false;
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
                return false;
            }
        }

        return true;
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

        if (!HasPortableCharacters(value))
        {
            throw new ArgumentException(
                "Job contract identities cannot contain control characters or invalid Unicode.",
                parameterName
            );
        }

        return value;
    }
}
