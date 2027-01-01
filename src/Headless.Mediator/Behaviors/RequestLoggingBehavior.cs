// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Mediator.Behaviors;

/// <summary>
/// Logs every request at Debug before its handler runs. Registered by <see cref="SetupMediator"/>.
/// </summary>
internal sealed class RequestLoggingBehavior(
    ILogger<RequestLoggingBehavior> logger,
    MediatorPayloadLogging payloadLogging
) : IRequestBehavior
{
    private readonly ILogger<RequestLoggingBehavior> _logger = Argument.IsNotNull(logger);
    private readonly bool _logPayloads = Argument.IsNotNull(payloadLogging).Enabled;

    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        // Gate before building args: LoggerMessage.Define checks IsEnabled inside the delegate, but the user ID string
        // is allocated first.
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var userId = next.Services.GetService<ICurrentUser>()?.UserId?.ToString();

            if (_logPayloads)
            {
                _LogWithPayload(_logger, userId, typeof(TRequest).Name, request, arg5: null);
            }
            else
            {
                _Log(_logger, userId, typeof(TRequest).Name, arg4: null);
            }
        }

        return next.Invoke(request, cancellationToken);
    }

    #region Logs

    private static readonly Action<ILogger, string?, string, Exception?> _Log = LoggerMessage.Define<string?, string>(
        LogLevel.Debug,
        new EventId(1, "Mediator:Message"),
        "[Mediator:Message] {UserId} {MessageName}"
    );

    private static readonly Action<ILogger, string?, string, object, Exception?> _LogWithPayload = LoggerMessage.Define<
        string?,
        string,
        object
    >(LogLevel.Debug, new EventId(1, "Mediator:Message"), "[Mediator:Message] {UserId} {MessageName} {@Message}");

    #endregion
}
