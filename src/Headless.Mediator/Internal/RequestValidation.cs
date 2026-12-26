// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.Results;
using Headless.Hosting;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Mediator.Internal;

/// <summary>Runs every validator of a request before anything else sees it.</summary>
internal sealed class RequestValidation
{
    // The failures stay in both shapes as "Property: message", which is what a caller needs to see why the request was
    // rejected. A validator message that embeds {PropertyValue} writes the rejected value here too.
    private static readonly Action<ILogger, string, IReadOnlyList<string>, Exception?> _Log = LoggerMessage.Define<
        string,
        IReadOnlyList<string>
    >(LogLevel.Debug, new EventId(4, "Mediator:Validation"), "[Mediator:Validation] {MessageName} {Failures}");

    private static readonly Action<ILogger, string, object, IReadOnlyList<string>, Exception?> _LogWithPayload =
        LoggerMessage.Define<string, object, IReadOnlyList<string>>(
            LogLevel.Debug,
            new EventId(4, "Mediator:Validation"),
            "[Mediator:Validation] {MessageName} {@Message} {Failures}"
        );

    private RequestValidation() { }

    /// <summary>Runs <paramref name="validators"/> and throws the failures of all of them together.</summary>
    /// <exception cref="ValidationFailedException">A validator returned a failure.</exception>
    public static async ValueTask ThrowIfInvalidAsync<TRequest>(
        TRequest request,
        IValidator<TRequest>[] validators,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
    {
        List<ValidationFailure>? failures = null;

        // One at a time, one context each: validators commonly share scoped services such as a DbContext that are not
        // safe for concurrent use, and a shared context would hand every validator's failures to every result.
        for (var index = 0; index < validators.Length; index++)
        {
            if (validators.IsRepeated(index, services))
            {
                continue;
            }

            var result = await validators[index]
                .ValidateAsync(new ValidationContext<TRequest>(request), cancellationToken)
                .ConfigureAwait(false);

            if (!result.IsValid)
            {
                (failures ??= []).AddRange(result.Errors);
            }
        }

        if (failures is null)
        {
            return;
        }

        _LogRefusal(request, failures, services);

        throw Error.Validation(failures.ToValidationErrors());
    }

    private static void _LogRefusal<TRequest>(
        TRequest request,
        List<ValidationFailure> failures,
        IServiceProvider services
    )
        where TRequest : IBaseRequest
    {
        if (services.GetService<ILogger<RequestValidation>>() is not { } logger || !logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        // ValidationFailure.ToString() is the message alone, so name the property explicitly.
        string[] described =
        [
            .. failures.Select(static failure =>
                $"{failure.PropertyName}: {failure.ErrorMessage ?? failure.ErrorCode}"
            ),
        ];

        if (services.GetRequiredService<MediatorPayloadLogging>().Enabled)
        {
            _LogWithPayload(logger, typeof(TRequest).Name, request, described, arg5: null);
        }
        else
        {
            _Log(logger, typeof(TRequest).Name, described, arg4: null);
        }
    }
}
