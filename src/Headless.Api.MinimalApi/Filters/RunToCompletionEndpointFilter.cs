// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>Detaches a handler from the client's connection, so a disconnect does not cancel work it has started.</summary>
/// <remarks>
/// Filters run after binding, so reading the body still stops when the client disconnects.
/// </remarks>
internal sealed class RunToCompletionEndpointFilter : IEndpointFilter
{
    private static readonly RunToCompletionEndpointFilter _Instance = new();
    private static readonly object _NotCancelled = CancellationToken.None;

    /// <summary>Adds the filter to <paramref name="endpoint"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// The handler takes its token inside an <c>[AsParameters]</c> type, which is created before filters run.
    /// </exception>
    public static void Apply(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.OfType<MethodInfo>().FirstOrDefault() is { } method)
        {
            _EnsureTokensAreReplaceable(endpoint, method);
        }

        endpoint.FilterFactories.Add(static (_, next) => context => _Instance.InvokeAsync(context, next));
    }

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        // Services that read the token from the request, such as ICancellationTokenProvider, see the same one. It is not
        // put back afterwards, because a filter or middleware around the handler may still have the work to commit.
        context.HttpContext.RequestAborted = CancellationToken.None;

        for (var index = 0; index < context.Arguments.Count; index++)
        {
            if (context.Arguments[index] is CancellationToken)
            {
                context.Arguments[index] = _NotCancelled;
            }
        }

        return next(context);
    }

    private static void _EnsureTokensAreReplaceable(EndpointBuilder endpoint, MethodInfo method)
    {
        foreach (var parameter in method.GetParameters())
        {
            if (!parameter.IsDefined(typeof(AsParametersAttribute), inherit: true))
            {
                continue;
            }

            foreach (var (_, type, name) in AsParametersMembers.Of(parameter.ParameterType))
            {
                if (type == typeof(CancellationToken))
                {
                    throw new InvalidOperationException(
                        $"The endpoint '{endpoint.DisplayName}' uses RunToCompletion(), but '{parameter.ParameterType.Name}.{name}' holds the request's CancellationToken, which is copied before the filter can replace it. Take the CancellationToken as a parameter of the handler instead."
                    );
                }
            }
        }
    }
}
