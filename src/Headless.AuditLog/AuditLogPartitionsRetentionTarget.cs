// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.AuditLog;

/// <summary>
/// Creates the missing months of a partitioned audit log in every retention run, under target name
/// <c>audit_log.partitions</c>. It deletes nothing, so it runs whatever
/// <see cref="AuditLogRetentionOptions.Window"/> is.
/// </summary>
/// <remarks>
/// A target of its own because the runner isolates failures per target: a refused drop must not stop the months that
/// audited writes need.
/// </remarks>
internal sealed class AuditLogPartitionsRetentionTarget(
    IAuditLogPartitionsExecutor partitions,
    ILogger<AuditLogPartitionsRetentionTarget>? logger = null
) : IRetentionTarget
{
    public const string TargetName = "audit_log.partitions";

    private readonly ILogger _logger = logger ?? NullLogger<AuditLogPartitionsRetentionTarget>.Instance;

    public string Name => TargetName;

    public bool IsEnabled => partitions.CanBePartitioned;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        if (await partitions.IsPartitionedAsync(cancellationToken).ConfigureAwait(false))
        {
            var created = await partitions.EnsureAsync(cancellationToken).ConfigureAwait(false);

            if (created > 0)
            {
                _logger.PartitionsCreated(created);
            }
        }

        return RetentionTargetResult.Empty;
    }
}

/// <summary>
/// Non-generic internal bridge to the primary storage's <see cref="IAuditLogPartitions{TContext}"/>. Only a storage
/// whose database can partition the table registers one.
/// </summary>
internal interface IAuditLogPartitionsExecutor
{
    /// <summary>
    /// Gets whether the table may be partitioned, as far as the configuration tells without asking the database.
    /// </summary>
    bool CanBePartitioned { get; }

    /// <summary>Returns whether the framework's partition functions keep the table.</summary>
    Task<bool> IsPartitionedAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="IAuditLogPartitions{TContext}.EnsureAsync"/>
    Task<int> EnsureAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="IAuditLogPartitions{TContext}.DropExpiredAsync"/>
    Task<int> DropExpiredAsync(TimeSpan olderThan, CancellationToken cancellationToken);
}

internal static partial class AuditLogPartitionsLog
{
    [LoggerMessage(
        EventId = 4,
        EventName = "AuditLogPartitionsCreated",
        Level = LogLevel.Information,
        Message = "Created {CreatedCount} monthly audit log partition(s)."
    )]
    internal static partial void PartitionsCreated(this ILogger logger, int createdCount);
}
