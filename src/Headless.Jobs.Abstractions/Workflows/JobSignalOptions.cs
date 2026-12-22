// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Optional routing metadata for
/// <see cref="IJobScheduler.SignalAsync{T}(JobSignalKey{T},string,T,JobSignalOptions?,CancellationToken)"/>.
/// </summary>
/// <remarks>This record grows by <see langword="init"/> properties.</remarks>
[PublicAPI]
public sealed record JobSignalOptions
{
    /// <summary>
    /// Explicit tenant scope that owns the target workflow wait. When omitted, the scheduler resolves the ambient
    /// tenant, or system scope when none is present. A system-scope webhook or message consumer targeting a
    /// tenant-scoped workflow must supply <see cref="TenantId"/> explicitly.
    /// </summary>
    public string? TenantId { get; init; }
}
