// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Mediator.Behaviors;

/// <summary>
/// Logs every response at Debug after the handler returns it. Registered by <see cref="SetupMediator"/>.
/// </summary>
internal sealed class ResponseLoggingBehavior(
    ILogger<ResponseLoggingBehavior> logger,
    MediatorPayloadLogging payloadLogging
) : IRequestBehavior
{
    private readonly ILogger<ResponseLoggingBehavior> _logger = Argument.IsNotNull(logger);
    private readonly bool _logPayloads = Argument.IsNotNull(payloadLogging).Enabled;

    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        // With Debug off there is nothing to do after the handler, so nothing waits for it either.
        return _logger.IsEnabled(LogLevel.Debug)
            ? _HandleAsync(request, next, cancellationToken)
            : next.Invoke(request, cancellationToken);
    }

    private async ValueTask<TResponse> _HandleAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        var response = await next.Invoke(request, cancellationToken).ConfigureAwait(false);
        var userId = next.Services.GetService<ICurrentUser>()?.UserId?.ToString();

        if (_logPayloads)
        {
            _LogWithPayload(
                _logger,
                userId,
                typeof(TRequest).Name,
                request,
                LoggedResponse.NameOf<TResponse>(),
                LoggedResponse.ContentOf(response),
                arg7: null
            );
        }
        else
        {
            _Log(_logger, userId, typeof(TRequest).Name, LoggedResponse.NameOf<TResponse>(), arg5: null);
        }

        return response;
    }

    #region Logs

    private static readonly Action<ILogger, string?, string, string, Exception?> _Log = LoggerMessage.Define<
        string?,
        string,
        string
    >(LogLevel.Debug, new EventId(2, "Mediator:Response"), "[Mediator:Response] {UserId} {MessageName} {ResponseName}");

    private static readonly Action<ILogger, string?, string, object, string, object?, Exception?> _LogWithPayload =
        LoggerMessage.Define<string?, string, object, string, object?>(
            LogLevel.Debug,
            new EventId(2, "Mediator:Response"),
            "[Mediator:Response] {UserId} {MessageName} {@Message} {ResponseName} {@Response}"
        );

    #endregion
}
