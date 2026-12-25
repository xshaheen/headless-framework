// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Supported policy overrides and identity metadata for a static (<c>CompensateWith</c>) or dynamic
/// (<see cref="JobContext.RegisterCompensationAsync{TRequest}(TRequest, JobCompensationOptions?, CancellationToken)"/>)
/// workflow compensation registration.
/// </summary>
/// <remarks>
/// Tenant scope, correlation, and <see cref="NodeDeathPolicy.Retry"/> are inherited from the step and workflow; tenant
/// overrides, enqueue deduplication, and incompatible node-death policies are intentionally unsupported. This record
/// grows by <see langword="init"/> properties.
/// </remarks>
[PublicAPI]
public sealed record JobCompensationOptions
{
    /// <summary>Optional human-readable description displayed by operational tooling.</summary>
    public string? Description { get; init; }

    /// <summary>Maximum durable retries for the undo job; <see langword="null"/> inherits configured defaults and zero disables retries.</summary>
    public int? Retries { get; init; }

    /// <summary>Optional delay before each retry; the last one repeats for any further retry.</summary>
    public TimeSpan[]? RetryDelays { get; init; }

    /// <summary>
    /// Explicit formatting culture tag (<c>CultureInfo.CurrentCulture</c>) captured for the undo job. When set with
    /// <see cref="UICulture"/> omitted, both formatting and UI culture use this value.
    /// </summary>
    public string? Culture { get; init; }

    /// <summary>Explicit UI culture tag (<c>CultureInfo.CurrentUICulture</c>) captured for the undo job.</summary>
    public string? UICulture { get; init; }

    /// <summary>
    /// Optional stable operation key used with the undo function name to deduplicate dynamic registrations across
    /// retries of the same step. When omitted, identity defaults to the canonical serialized request bytes. Validated
    /// against <see cref="JobContract"/> name rules and compared ordinally.
    /// </summary>
    public string? OperationKey { get; init; }

    /// <summary>
    /// Optional maximum lifetime of a single undo execution attempt, enforced on the store clock during lease claim,
    /// renewal, and reclaim. When omitted, the host's configured default compensation attempt timeout applies.
    /// </summary>
    public TimeSpan? AttemptTimeout { get; init; }
}
