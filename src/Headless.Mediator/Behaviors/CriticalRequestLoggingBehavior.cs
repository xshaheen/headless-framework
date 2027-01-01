// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Checks;
using Headless.Context;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Mediator.Behaviors;

/// <summary>
/// Logs a warning for every request that takes a second or longer. Registered by <see cref="SetupMediator"/>.
/// </summary>
/// <remarks>
/// The warning carries only the request and response type names. The payloads are a separate Debug entry, because they may
/// carry credentials or other sensitive data that must not reach production logs.
/// </remarks>
internal sealed class CriticalRequestLoggingBehavior(
    ILogger<CriticalRequestLoggingBehavior> logger,
    MediatorPayloadLogging payloadLogging
) : IRequestBehavior
{
    private static readonly TimeSpan _CriticalThreshold = TimeSpan.FromSeconds(1);

    private readonly ILogger<CriticalRequestLoggingBehavior> _logger = Argument.IsNotNull(logger);
    private readonly bool _logPayloads = Argument.IsNotNull(payloadLogging).Enabled;

    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        var timestamp = Stopwatch.GetTimestamp();
        var response = await next.Invoke(request, cancellationToken).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(timestamp);

        if (elapsed >= _CriticalThreshold)
        {
            _LogMediatorSlowResponse(
                _logger,
                userId: next.Services.GetService<ICurrentUser>()?.UserId?.ToString(),
                elapsed: elapsed,
                messageName: typeof(TRequest).Name,
                responseName: LoggedResponse.NameOf<TResponse>()
            );

            if (_logPayloads)
            {
                _LogMediatorSlowResponsePayload(
                    _logger,
                    messageName: typeof(TRequest).Name,
                    message: request,
                    responseName: LoggedResponse.NameOf<TResponse>(),
                    response: LoggedResponse.ContentOf(response)
                );
            }
        }

        return response;
    }

    #region Logger

    private static readonly Action<ILogger, string?, TimeSpan, string, string, Exception?> _Log = LoggerMessage.Define<
        string?,
        TimeSpan,
        string,
        string
    >(
        LogLevel.Warning,
        new EventId(3, "Mediator:SlowMessage"),
        "[Mediator:SlowMessage] {UserId} {Elapsed} {MessageName} {ResponseName}"
    );

    private static readonly Action<ILogger, string, object, string, object?, Exception?> _LogPayload =
        LoggerMessage.Define<string, object, string, object?>(
            LogLevel.Debug,
            new EventId(5, "Mediator:SlowMessagePayload"),
            "[Mediator:SlowMessagePayload] {MessageName} {@Message} {ResponseName} {@Response}"
        );

    private static void _LogMediatorSlowResponse(
        ILogger logger,
        string? userId,
        TimeSpan elapsed,
        string messageName,
        string responseName
    )
    {
        _Log(logger, userId, elapsed, messageName, responseName, arg6: null);
    }

    private static void _LogMediatorSlowResponsePayload(
        ILogger logger,
        string messageName,
        object message,
        string responseName,
        object? response
    )
    {
        _LogPayload(logger, messageName, message, responseName, response, arg6: null);
    }

    #endregion
}
