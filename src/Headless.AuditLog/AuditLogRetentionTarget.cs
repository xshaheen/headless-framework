// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

/// <summary>
/// Registers opt-in audit-log retention with <see cref="IRetentionRunner"/> under target name <c>audit_log</c>.
/// Disabled while <see cref="AuditLogRetentionOptions.Window"/> is <see langword="null"/>. It drops whole months of a
/// partitioned table, and deletes rows of any other.
/// </summary>
internal sealed class AuditLogRetentionTarget(
    IOptionsMonitor<AuditLogRetentionOptions> options,
    IAuditLogRetentionExecutor? executor = null,
    IAuditLogPartitionsExecutor? partitions = null,
    TimeProvider? timeProvider = null
) : IRetentionTarget
{
    public const string TargetName = "audit_log";

    public string Name => TargetName;

    public bool IsEnabled => options.CurrentValue.Window is not null;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var current = options.CurrentValue;
        if (current.Window is not { } window)
        {
            return RetentionTargetResult.Empty;
        }

        if (partitions is not null && await partitions.IsPartitionedAsync(cancellationToken).ConfigureAwait(false))
        {
            return RetentionTargetResult.Empty with
            {
                DroppedPartitionCount = await partitions
                    .DropExpiredAsync(window, cancellationToken)
                    .ConfigureAwait(false),
            };
        }

        if (executor is null)
        {
            throw new InvalidOperationException(
                "No audit log retention executor is registered for the configured storage provider."
            );
        }

        return await RetentionDrainRunner
            .RunAsync(
                current.ToBatchOptions(),
                async (batchSize, ct) => await executor.PurgeAsync(window, batchSize, ct).ConfigureAwait(false),
                timeProvider ?? TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Non-generic internal bridge to the primary configured <see cref="IAuditLogRetention{TContext}"/>, letting
/// <see cref="AuditLogRetentionTarget"/> purge rows without knowing the consumer's <c>TContext</c> type at compile
/// time.
/// </summary>
internal interface IAuditLogRetentionExecutor
{
    Task<int> PurgeAsync(TimeSpan olderThan, int limit, CancellationToken cancellationToken = default);
}

internal sealed class AuditLogRetentionExecutor<TContext>(IAuditLogRetention<TContext> retention)
    : IAuditLogRetentionExecutor
{
    public Task<int> PurgeAsync(TimeSpan olderThan, int limit, CancellationToken cancellationToken = default) =>
        retention.PurgeAsync(olderThan, limit, cancellationToken);
}

internal static partial class AuditLogRetentionLog
{
    [LoggerMessage(
        EventId = 3,
        EventName = "AuditLogEntriesPurged",
        Level = LogLevel.Information,
        Message = "Purged {DeletedCount} audit log entries from {Storage} storage."
    )]
    internal static partial void PurgedEntries(this ILogger logger, int deletedCount, string storage);
}
