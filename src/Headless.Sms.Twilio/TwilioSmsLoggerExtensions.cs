// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Sms.Twilio;

internal static partial class TwilioSmsLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToSendSms",
        Level = LogLevel.Warning,
        Message = "Failed to send SMS using Twilio API to {DestinationCount} destination(s): {FailureError} ({FailureKind})"
    )]
    internal static partial void LogFailedToSendSms(
        this ILogger logger,
        int destinationCount,
        string failureError,
        SmsFailureKind failureKind
    );
}
