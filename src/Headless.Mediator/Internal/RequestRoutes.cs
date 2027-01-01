// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Primitives;

namespace Headless.Mediator.Internal;

/// <summary>Every route of the host, built once from what the modules registered.</summary>
internal sealed class RequestRoutes(IEnumerable<RequestRoute> routes)
{
    private readonly FrozenDictionary<RequestKey, RequestRoute> _routes = routes.ToFrozenDictionary(route => route.Key);

    /// <summary>The route of the exact type of <paramref name="request"/>.</summary>
    /// <exception cref="InvalidOperationException">No handler is registered for it.</exception>
    public RequestRoute Find<TResponse>(IBaseRequest request)
    {
        var key = new RequestKey(request.GetType(), typeof(TResponse));

        return _routes.TryGetValue(key, out var route) ? route : throw _NoHandler(key);
    }

    /// <summary>The one route of <paramref name="request"/>, for code that maps it before any request is sent.</summary>
    /// <exception cref="InvalidOperationException">The request has no handler, or handlers for two responses.</exception>
    public RequestRoute FindOnly(Type request)
    {
        RequestRoute? found = null;

        foreach (var route in _routes.Values)
        {
            if (route.Key.Request != request)
            {
                continue;
            }

            found = found is null
                ? route
                : throw new InvalidOperationException(
                    $"The request '{request}' has handlers for two responses, '{found.Key.Response}' and "
                        + $"'{route.Key.Response}', so an endpoint cannot know which one to answer. Split the request."
                );
        }

        return found
            ?? throw new InvalidOperationException(
                $"No handler is registered for the request '{request}', so it cannot be mapped to an endpoint. Declare "
                    + "one class that implements IRequestHandler for it, and add the module of its project with "
                    + "services.AddModule<TModule>() before the endpoints are mapped."
            );
    }

    private InvalidOperationException _NoHandler(RequestKey key)
    {
        var message =
            $"No handler is registered for the request '{key.Request}'. Declare one class that implements "
            + $"{_Contract(key)}, and add the module of its project with services.AddModule<TModule>(). A project "
            + "that declares no IModule class registers it with services.AddRequestHandler.";

        for (var type = key.Request.BaseType; type is not null; type = type.BaseType)
        {
            if (_routes.TryGetValue(key with { Request = type }, out var route))
            {
                return new InvalidOperationException(
                    $"{message} '{route.HandlerType}' handles its base type '{type}', and a handler serves the exact type only."
                );
            }
        }

        return new InvalidOperationException(message);
    }

    // The form a handler is declared with: IRequestHandler<Order> or IRequestHandler<Order, Result<OrderView>>.
    private static string _Contract(RequestKey key) =>
        key.Response == typeof(Result)
            ? $"IRequestHandler<{key.Request.Name}>"
            : $"IRequestHandler<{key.Request.Name}, {_NameOf(key.Response)}>";

    private static string _NameOf(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var name = type.Name.AsSpan(0, type.Name.IndexOf('`', StringComparison.Ordinal));

        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(_NameOf))}>";
    }
}
