// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Authentication.Internal;

internal static partial class AuthenticationLoggerExtensions
{
    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Warning,
        Message = "Refresh token reuse detected outside grace window for session {SessionId}; entire session chain revoked."
    )]
    internal static partial void LogRefreshTokenReuseDetected(this ILogger logger, Guid sessionId);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "Impersonation session {ImpersonationSessionId} started by session {ImpersonatorSessionId}."
    )]
    internal static partial void LogImpersonationStarted(
        this ILogger logger,
        Guid impersonationSessionId,
        Guid impersonatorSessionId
    );

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Information,
        Message = "Impersonation session {ImpersonationSessionId} stopped."
    )]
    internal static partial void LogImpersonationStopped(this ILogger logger, Guid impersonationSessionId);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Error,
        Message = "Session lifecycle hook {HookType} failed during {EventName} for session {SessionId}."
    )]
    internal static partial void LogSessionLifecycleHookFailed(
        this ILogger logger,
        string hookType,
        string eventName,
        Guid sessionId,
        Exception exception
    );
}
