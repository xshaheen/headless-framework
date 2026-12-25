// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Persistence-backed options for recurring job definitions and their occurrences.</summary>
/// <remarks>
/// Priority is generated from <c>[Job]</c> metadata and is intentionally not a per-definition option.
/// </remarks>
[PublicAPI]
public sealed record RecurringJobOptions
{
    /// <summary>Optional root business correlation captured by each materialized occurrence.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Optional immediate business cause captured by each materialized occurrence.</summary>
    public string? CausationId { get; init; }

    /// <summary>Optional IANA timezone identifier. A <see langword="null"/> value uses the scheduler-global timezone.</summary>
    public string? TimeZoneId { get; init; }

    /// <summary>
    /// Optional explicit formatting culture tag (<c>CultureInfo.CurrentCulture</c>) captured by each materialized
    /// occurrence. When set with <see cref="UICulture"/> omitted, both formatting and UI culture use this value.
    /// Recurring definitions never capture ambient culture.
    /// </summary>
    public string? Culture { get; init; }

    /// <summary>
    /// Optional explicit UI culture tag (<c>CultureInfo.CurrentUICulture</c>) captured by each materialized occurrence.
    /// </summary>
    public string? UICulture { get; init; }

    /// <summary>Optional human-readable description displayed by operational tooling.</summary>
    public string? Description { get; init; }

    /// <summary>Maximum durable retries per occurrence; null inherits configured defaults.</summary>
    public int? Retries { get; init; }

    /// <summary>Optional delay before each retry; the last one repeats for any further retry.</summary>
    public TimeSpan[]? RetryDelays { get; init; }

    /// <summary>Policy applied when the node executing an occurrence dies; null inherits configured defaults.</summary>
    public NodeDeathPolicy? OnNodeDeath { get; init; }
}
