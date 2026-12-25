// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Tus;

internal static partial class TusAzureLoggerExtensions
{
    [LoggerMessage(
        EventId = 3204,
        EventName = "CreatedPartialFile",
        Level = LogLevel.Debug,
        Message = "Created partial file {FileId} with upload length {UploadLength}"
    )]
    internal static partial void LogCreatedPartialFile(this ILogger logger, string fileId, long uploadLength);

    [LoggerMessage(
        EventId = 3205,
        EventName = "FailedToCreatePartialFile",
        Level = LogLevel.Error,
        Message = "Failed to create partial file with upload length {UploadLength}"
    )]
    internal static partial void LogFailedToCreatePartialFile(
        this ILogger logger,
        Exception exception,
        long uploadLength
    );

    [LoggerMessage(
        EventId = 3241,
        EventName = "StageBlockFromUriNotSupported",
        Level = LogLevel.Warning,
        Message = "Server-side StageBlockFromUri unavailable (HTTP {Status}); falling back to streaming copy"
    )]
    internal static partial void LogStageBlockFromUriNotSupported(this ILogger logger, int status);

    [LoggerMessage(
        EventId = 3242,
        EventName = "CreatedFinalFile",
        Level = LogLevel.Debug,
        Message = "Created final file {FileId} from {PartCount} partial file(s), total size: {TotalSize}"
    )]
    internal static partial void LogCreatedFinalFile(this ILogger logger, string fileId, int partCount, long totalSize);

    [LoggerMessage(
        EventId = 3243,
        EventName = "FailedToCreateFinalFile",
        Level = LogLevel.Error,
        Message = "Failed to create final file from partial files: {PartialFiles}"
    )]
    internal static partial void LogFailedToCreateFinalFile(
        this ILogger logger,
        Exception exception,
        string partialFiles
    );

    [LoggerMessage(
        EventId = 3250,
        EventName = "FailedToDeletePartialFileAfterConcat",
        Level = LogLevel.Warning,
        Message = "Failed to delete partial file {PartialFileId} after concatenation; the final upload is unaffected"
    )]
    internal static partial void LogFailedToDeletePartialFileAfterConcat(
        this ILogger logger,
        Exception exception,
        string partialFileId
    );

    [LoggerMessage(
        EventId = 3338,
        EventName = "FailedToFinishDeletingPartialFiles",
        Level = LogLevel.Warning,
        Message = "Failed to finish deleting the partial files of final file {FileId}; the next expired-upload cleanup pass tries again"
    )]
    internal static partial void LogFailedToFinishDeletingPartialFiles(
        this ILogger logger,
        Exception exception,
        string fileId
    );
}
