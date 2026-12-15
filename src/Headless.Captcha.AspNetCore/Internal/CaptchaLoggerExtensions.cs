// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Captcha.Internal;

internal static partial class CaptchaLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "CaptchaVerifierFailure",
        Level = LogLevel.Warning,
        Message = "[Captcha] the CAPTCHA verifier failed; the request was refused with 503"
    )]
    internal static partial void LogCaptchaVerifierFailure(this ILogger logger, Exception exception);
}
