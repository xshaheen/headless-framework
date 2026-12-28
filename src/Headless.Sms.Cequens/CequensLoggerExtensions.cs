// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Microsoft.Extensions.Logging;

namespace Headless.Sms.Cequens;

internal static partial class CequensLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToGetToken",
        Level = LogLevel.Warning,
        Message = "Failed to get authentication token from Cequens API"
    )]
    internal static partial void LogFailedToGetToken(this ILogger logger);

    [LoggerMessage(
        EventId = 2,
        EventName = "SmsSentSuccessfully",
        Level = LogLevel.Information,
        Message = "SMS sent successfully to {DestinationCount} destination(s), status: {StatusCode}"
    )]
    internal static partial void LogSmsSentSuccessfully(
        this ILogger logger,
        int destinationCount,
        HttpStatusCode statusCode
    );

    [LoggerMessage(
        EventId = 3,
        EventName = "FailedToSendSms",
        Level = LogLevel.Warning,
        Message = "Failed to send SMS to {DestinationCount} destination(s), status: {StatusCode}"
    )]
    internal static partial void LogFailedToSendSms(
        this ILogger logger,
        int destinationCount,
        HttpStatusCode statusCode
    );

    [LoggerMessage(
        EventId = 4,
        EventName = "FailedToGetTokenWithStatusCode",
        Level = LogLevel.Warning,
        Message = "Failed to get authentication token, status: {StatusCode}"
    )]
    internal static partial void LogFailedToGetTokenWithStatusCode(this ILogger logger, HttpStatusCode statusCode);

    [LoggerMessage(
        EventId = 5,
        EventName = "SmsSendException",
        Level = LogLevel.Error,
        Message = "Failed to send SMS using Cequens API to {DestinationCount} destination(s). ExceptionType={ExceptionType}"
    )]
    internal static partial void LogSmsSendException(this ILogger logger, int destinationCount, string exceptionType);

    [LoggerMessage(
        EventId = 6,
        EventName = "FailedToGetTokenException",
        Level = LogLevel.Warning,
        Message = "Failed to get authentication token from Cequens API. ExceptionType={ExceptionType}"
    )]
    internal static partial void LogFailedToGetTokenException(this ILogger logger, string exceptionType);
}
