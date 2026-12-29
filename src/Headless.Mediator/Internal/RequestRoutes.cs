// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;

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

    private static string _Contract(RequestKey key) =>
        key.Response == typeof(NoResponse)
            ? $"IRequestHandler<{key.Request.Name}>"
            : $"IRequestHandler<{key.Request.Name}, {key.Response.Name}>";
}
