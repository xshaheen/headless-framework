// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Persistence;

internal static partial class RelationalDataStorageLog
{
    [LoggerMessage(
        EventId = 128,
        EventName = "PoisonMessageSkipped",
        Level = LogLevel.Warning,
        Message = "Skipping un-deserializable message {StorageId} during retry pickup from {Table}; the batch proceeds and the row stays leased until its lease expires."
    )]
    internal static partial void LogPoisonMessageSkipped(
        this ILogger logger,
        Guid storageId,
        string table,
        Exception exception
    );

    [LoggerMessage(
        EventId = 129,
        EventName = "SchedulerBatchFetched",
        Level = LogLevel.Debug,
        Message = "Fetched {Count} delayed/queued message(s) for scheduling from {Table}."
    )]
    internal static partial void LogSchedulerBatchFetched(this ILogger logger, int count, string table);

    [LoggerMessage(
        EventId = 130,
        EventName = "PoisonMessageTerminalMarkFailed",
        Level = LogLevel.Warning,
        Message = "Failed to mark poison message {StorageId} terminal in {Table}; the batch proceeds and the row stays leased until its lease expires."
    )]
    internal static partial void LogPoisonMessageTerminalMarkFailed(
        this ILogger logger,
        Guid storageId,
        string table,
        Exception exception
    );

    [LoggerMessage(
        EventId = 131,
        EventName = "InboxCommitProbeFailed",
        Level = LogLevel.Warning,
        Message = "Could not reconcile an ambiguous transactional inbox commit; recovery will treat the outcome as indeterminate."
    )]
    internal static partial void LogInboxCommitProbeFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 135,
        EventName = "ReceivedRowRefusalsUnread",
        Level = LogLevel.Warning,
        Message = "Could not read why {Count} received row(s) were refused by a bulk {Operation}; they are reported as held by another writer."
    )]
    internal static partial void LogReceivedRowRefusalsUnread(
        this ILogger logger,
        int count,
        string operation,
        Exception exception
    );
}
