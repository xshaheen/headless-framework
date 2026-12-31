// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AuditLog;

/// <summary>Configuration options for the audit log subsystem.</summary>
public sealed class AuditLogOptions
{
    /// <summary>
    /// Master enable/disable switch. When <see langword="false"/>, no audit entries are captured.
    /// Default: <see langword="true"/>.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Determines whether entities without an explicit Entity Framework audit policy are captured.
    /// Explicit entity inclusion or exclusion configured on the EF model takes precedence.
    /// Default: <see langword="false"/>.
    /// </summary>
    public bool AuditByDefault { get; set; }

    /// <summary>
    /// Strategy for <see cref="SensitiveDataKeys"/> and the default for sensitive Entity Framework properties.
    /// Default: <see cref="SensitiveDataStrategy.Redact"/>.
    /// </summary>
    public SensitiveDataStrategy SensitiveDataStrategy { get; set; } = SensitiveDataStrategy.Redact;

    /// <summary>
    /// JSON property names to protect in <see cref="AuditLogWriteRequest.Data"/> at any depth, including inside
    /// arrays. Matches whole names ignoring case. Empty by default, leaving explicit payloads unchanged.
    /// </summary>
    public HashSet<string> SensitiveDataKeys { get; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Called when the effective strategy is <see cref="SensitiveDataStrategy.Transform"/>.
    /// Must be a pure, synchronous function (mask, hash, truncate — no I/O).
    /// Runs during change capture or before an explicit write. A failure aborts the explicit write.
    /// </summary>
    public Func<SensitiveValueContext, object?>? SensitiveValueTransformer { get; set; }

    /// <summary>
    /// Predicate to exclude specific entity types from change tracking.
    /// The first result for a given entity type is cached process-wide, keyed on this delegate instance —
    /// the memo lives as long as the delegate does and is never re-evaluated for that type.
    /// Return <see langword="true"/> to exclude. The predicate must be pure and deterministic.
    /// </summary>
    public Func<Type, bool>? EntityFilter { get; set; }

    /// <summary>
    /// Predicate to exclude specific properties from change tracking.
    /// The first result for a given entity type and property name is cached process-wide, keyed on this
    /// delegate instance — the memo lives as long as the delegate does and is never re-evaluated for that
    /// pair. Return <see langword="true"/> to exclude. The predicate must be pure and deterministic.
    /// Applied after model policy and default excluded property checks.
    /// </summary>
    public Func<Type, string, bool>? PropertyFilter { get; set; }

    /// <summary>
    /// Framework-managed property names excluded by default during change capture.
    /// Consumers can add, remove, or clear entries to match their model.
    /// </summary>
    public HashSet<string> DefaultExcludedProperties { get; } =
    [
        with(StringComparer.Ordinal),
        "ConcurrencyStamp",
        "CreatedAt",
        "UpdatedAt",
        "DeletedAt",
        "RestoredAt",
        "CreatedById",
        "UpdatedById",
        "DeletedById",
        "RestoredById",
    ];

    /// <summary>
    /// Strategy applied when audit capture (<c>IAuditChangeCapture.CaptureChanges</c>) throws,
    /// for both per-entity capture failures and whole-capture failures.
    /// Default: <see cref="CaptureErrorStrategy.Continue"/> — log an error and continue the entity save;
    /// a per-entity failure skips only that entity's audit entry, a whole-capture failure skips the batch.
    /// Set to <see cref="CaptureErrorStrategy.Throw"/> to abort the save when audit capture fails.
    /// </summary>
    public CaptureErrorStrategy CaptureErrorStrategy { get; set; } = CaptureErrorStrategy.Continue;

    /// <summary>
    /// Strategy applied when a PostgreSQL or SQL Server audit store cannot enroll in the caller's transaction:
    /// no <see cref="IAmbientDbTransactionAccessor"/> is registered, the saving context has no active transaction, or
    /// its connection uses another database driver. Applies to the automatic <c>SaveChanges</c> entries and to
    /// <c>IAuditLog&lt;TContext&gt;.LogAsync(request)</c>. <c>LogAsync(unitOfWork, request)</c> always throws when it
    /// cannot join the unit; <c>IAuditLogWriter&lt;TContext&gt;</c> always commits on its own connection, and Entity
    /// Framework storage always writes in the saving context's transaction.
    /// Default: <see cref="MissingTransactionStrategy.Continue"/> — write the rows on a separate connection and log a
    /// warning once per context type or driver.
    /// Set to <see cref="MissingTransactionStrategy.Throw"/> to fail before any audit row is written.
    /// </summary>
    public MissingTransactionStrategy MissingTransactionStrategy { get; set; } = MissingTransactionStrategy.Continue;
}

/// <summary>Strategy applied when audit capture throws.</summary>
public enum CaptureErrorStrategy
{
    /// <summary>
    /// Log the failure as an error and continue the entity save. A per-entity capture failure
    /// skips only that entity's audit entry; a whole-capture failure skips all audit entries
    /// for the batch.
    /// </summary>
    Continue = 0,

    /// <summary>Log the failure and rethrow so the entity save is aborted.</summary>
    Throw = 1,
}

/// <summary>Strategy applied when an audit store cannot enroll in the caller's transaction.</summary>
public enum MissingTransactionStrategy
{
    /// <summary>
    /// Write the audit rows on a separate connection and log a warning. The rows commit before the caller's
    /// transaction does, so a failed save leaves audit rows for changes that never happened.
    /// </summary>
    Continue = 0,

    /// <summary>
    /// Throw <see cref="InvalidOperationException"/> before any audit row is written, so the caller's save fails and
    /// nothing commits.
    /// </summary>
    Throw = 1,
}
