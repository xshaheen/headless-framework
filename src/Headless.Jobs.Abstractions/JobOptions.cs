// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Persistence-backed options for immediate and delayed one-shot jobs.</summary>
/// <remarks>
/// Priority is generated from <c>[Job]</c> metadata and is intentionally not a per-enqueue option.
/// Keyed scheduling captures resolved retries, retry delays, and node-death policy when a generation is created.
/// These fields, including explicit overrides, do not change keyed intent or update a matching existing generation.
/// Generation-fenced replacement captures the replacement call's resolved policy. Options validation still applies
/// to every call, including observation of an existing key.
/// </remarks>
public sealed record JobOptions
{
    /// <summary>
    /// Root business correlation; defaults to the executing parent's correlation, else the consumed message's
    /// correlation, else the new row ID. At most <c>CausalScope.IdMaxLength</c> (200) characters.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Immediate business cause; defaults to the executing parent row ID, else the consumed message's received-row
    /// storage ID. At most <c>CausalScope.IdMaxLength</c> (200) characters.
    /// </summary>
    public string? CausationId { get; init; }

    /// <summary>Optional human-readable description displayed by operational tooling.</summary>
    public string? Description { get; init; }

    /// <summary>Maximum durable retries; null inherits configured defaults and zero disables retries.</summary>
    public int? Retries { get; init; }

    /// <summary>Optional delay before each retry; the last one repeats for any further retry.</summary>
    public TimeSpan[]? RetryDelays { get; init; }

    /// <summary>Policy applied when the node executing the job dies; null inherits configured defaults.</summary>
    public NodeDeathPolicy? OnNodeDeath { get; init; }

    /// <summary>
    /// Explicit tenant to stamp on the scheduled job; wins over ambient capture. <see langword="null"/> defers to
    /// ambient capture when tenant propagation is enabled.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Explicit formatting culture tag (<c>CultureInfo.CurrentCulture</c>) to stamp on the scheduled job, such as
    /// <c>"en-US"</c> or <c>"ar-EG"</c>. When set with <see cref="UICulture"/> omitted, both formatting and UI
    /// culture use this value. <see langword="null"/> defers to ambient capture when culture propagation is enabled.
    /// </summary>
    public string? Culture { get; init; }

    /// <summary>
    /// Explicit UI culture tag (<c>CultureInfo.CurrentUICulture</c>) to stamp on the scheduled job, such as
    /// <c>"ar-EG"</c>. Set alongside <see cref="Culture"/> when formatting and UI localization differ.
    /// </summary>
    public string? UICulture { get; init; }

    /// <summary>
    /// Marks a deliberate system-scope (tenantless) job that bypasses the tenant-required check. Rejected when an
    /// ambient tenant is present or an explicit <see cref="TenantId"/> is supplied.
    /// </summary>
    public bool IsSystemJob { get; init; }

    /// <summary>
    /// Deduplicates this enqueue against other enqueues that resolve the same function, contract version, tenant
    /// scope, and key within the idempotency window. A repeat call inside the window returns the first call's job
    /// ID without inserting a second job or emitting a second set of enqueue side effects.
    /// </summary>
    /// <remarks>
    /// Idempotency is an enqueue deduplication window, not exactly-once execution: the payload is not part of the
    /// identity, so a repeat with different payload bytes still observes the first job. The key survives job
    /// completion, failure, cancellation, and retention deletion; it is released only by expiry. Honored by
    /// <c>EnqueueAsync</c>, <c>ScheduleAsync</c>, and <c>ScheduleAfterAsync</c>; rejected by keyed, recurring,
    /// and chain scheduling.
    /// </remarks>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Lifetime of the idempotency window opened by <see cref="IdempotencyKey"/>. Required whenever the key is
    /// supplied; must be at least 1 second and at most 30 days. There is no host-level default.
    /// </summary>
    public TimeSpan? IdempotencyTtl { get; init; }

    /// <summary>
    /// The longest a standalone job or workflow root may wait past its due time for its first attempt. A first
    /// attempt that would start later is not run: the job, or the whole workflow, is stored as skipped.
    /// </summary>
    /// <remarks>
    /// The store clock judges the limit. It applies only to the first attempt, so a retry, a run interrupted after
    /// it started, and an attempted job that is requeued are never skipped by it. Recurring runs and workflow steps
    /// other than the root ignore an inherited value. <see langword="null"/> inherits the host's per-job policy.
    /// </remarks>
    public TimeSpan? MaxLateness { get; init; }

    /// <summary>
    /// Removes any <see cref="MaxLateness"/> this call would inherit from a host policy. It cannot be combined with
    /// <see cref="MaxLateness"/>, and a host policy cannot set it.
    /// </summary>
    public bool DisableMaxLateness { get; init; }

    /// <summary>
    /// The stored schedule policy that admits the due time of a one-time job or workflow root.
    /// <see langword="null"/> applies none.
    /// </summary>
    public string? SchedulePolicyName { get; init; }

    /// <summary>
    /// What to do when <see cref="SchedulePolicyName"/> excludes the due time. It has no effect without a policy name.
    /// </summary>
    public SchedulePolicyViolationAction SchedulePolicyViolationAction { get; init; }
}
