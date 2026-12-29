// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Sms.VictoryLink;

internal static partial class VictoryLinkLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "EmptyResponse",
        Level = LogLevel.Warning,
        Message = "Received empty response from VictoryLink API"
    )]
    internal static partial void LogEmptyResponse(this ILogger logger);

    [LoggerMessage(
        EventId = 2,
        EventName = "FailedToSendSms",
        Level = LogLevel.Warning,
        Message = "Failed to send SMS to {DestinationCount} destination(s): {ResponseMessage}"
    )]
    internal static partial void LogFailedToSendSms(this ILogger logger, int destinationCount, string responseMessage);

    [LoggerMessage(
        EventId = 3,
        EventName = "SmsSendException",
        Level = LogLevel.Error,
        Message = "Failed to send SMS using VictoryLink API to {DestinationCount} destination(s). ExceptionType={ExceptionType}"
    )]
    internal static partial void LogSmsSendException(this ILogger logger, int destinationCount, string exceptionType);
}
