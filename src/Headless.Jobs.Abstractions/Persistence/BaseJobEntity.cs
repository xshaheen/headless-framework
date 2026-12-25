// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Base entity shared by <c>TimeJobEntity</c> and <c>CronJobEntity</c>. Carries the identity,
/// function binding, and audit timestamps common to all job types.
/// </summary>
[PublicAPI]
public class BaseJobEntity
{
    /// <summary>
    /// Unique identifier for this job row. The Jobs manager assigns an <c>IGuidGenerator</c> value when this is empty.
    /// </summary>
    public virtual Guid Id { get; set; }

    /// <summary>
    /// The registered function name that binds this job to its handler delegate. Must match a name
    /// registered via <c>JobAttribute</c>.
    /// </summary>
    public virtual string Function { get; set; } = null!;

    /// <summary>Payload schema version captured when the job is scheduled.</summary>
    public virtual string ContractVersion { get; set; } = JobContract.InitialVersion;

    /// <summary>Root business correlation; independent of W3C trace context.</summary>
    public virtual string? CorrelationId { get; set; }

    /// <summary>Immediate business cause, when this work was scheduled by another occurrence.</summary>
    public virtual string? CausationId { get; set; }

    /// <summary>
    /// Optional human-readable description of this job instance, used for display in the dashboard.
    /// <see langword="null"/> when no description was supplied.
    /// </summary>
    public virtual string? Description { get; set; }

    /// <summary>
    /// The seed marker of a cron definition the seed step created, or <see langword="null"/> for a row created at
    /// runtime. The marker names the seed owner and the seeded function or declaration key
    /// (<c>headless.jobs.seed:{owner}:cron:{function}</c> or <c>headless.jobs.seed:{owner}:decl:{key}</c>), and the
    /// seed reconciles only rows whose marker starts with its own owner's prefix, so it never rewrites or deletes a
    /// runtime row or another owner's row.
    /// </summary>
    public virtual string? InitIdentifier { get; internal set; }

    /// <summary>
    /// Tenant that owns this job, resolved at schedule time (explicit value wins, otherwise ambient capture when
    /// propagation is enabled). <see langword="null"/> means system scope. Cron definitions and occurrences are
    /// always system scope and reject a non-null value.
    /// </summary>
    public virtual string? TenantId { get; set; }

    /// <summary>
    /// Formatting culture tag (<c>CultureInfo.CurrentCulture</c>) captured at schedule time (or explicitly configured
    /// on a cron definition) and restored when the job executes. <see langword="null"/> leaves the executing host's
    /// default culture unchanged.
    /// </summary>
    public virtual string? Culture { get; set; }

    /// <summary>
    /// UI culture tag (<c>CultureInfo.CurrentUICulture</c>) captured at schedule time (or explicitly configured on a
    /// cron definition) and restored when the job executes. <see langword="null"/> leaves the executing host's default
    /// UI culture unchanged.
    /// </summary>
    public virtual string? UICulture { get; set; }

    /// <summary>
    /// Transient schedule-time flag marking a deliberate system-scope (tenantless) job. Rejected when an ambient
    /// tenant is present so tenant code cannot escalate into system scope. Never persisted.
    /// </summary>
    public virtual bool IsSystemJob { get; set; }

    /// <summary>UTC timestamp when this row was first persisted.</summary>
    public virtual DateTimeOffset CreatedAt { get; internal set; }

    /// <summary>UTC timestamp of the most recent update to this row.</summary>
    public virtual DateTimeOffset UpdatedAt { get; internal set; }

    /// <summary>
    /// The row's change marker: a UTC instant the store stamps on every write that changes what an operator sees of
    /// the row, and that only ever moves forward for one row. Change reads
    /// (<see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.ReadChangesAsync"/>) order rows by it, and
    /// <see cref="DateTimeOffset.UtcTicks"/> of it is the row's version.
    /// </summary>
    /// <remarks>
    /// Each write sets the marker to the later of the store's statement clock and the row's previous marker plus one
    /// tick of the store's precision, so two writes in one clock tick, or a write after the store clock steps back,
    /// still raise it. A relational store stamps it in the statement that writes the row; the in-memory store stamps
    /// it under its lock. The store owns the value: a caller's value is ignored on insert and update. The setter is
    /// public so a third-party persistence provider can stamp it.
    /// </remarks>
    public virtual DateTimeOffset ChangedAt { get; set; }
}
