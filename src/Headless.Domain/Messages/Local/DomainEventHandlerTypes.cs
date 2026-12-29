// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Hosting;

namespace Headless.Domain;

/// <summary>
/// What the host knows about handler classes: which ones were registered by name, and the order in which the handlers of
/// one event run, which is <see cref="DomainEventHandlerOrderAttribute"/>, then the order in which their projects' modules
/// were added, then the type name.
/// </summary>
/// <remarks>
/// The registration order decides nothing. A handler that is registered by hand before the module of its project would
/// otherwise move to the front.
/// </remarks>
internal sealed class DomainEventHandlerTypes(
    IEnumerable<RegisteredDomainEventHandler> handlers,
    IEnumerable<AddedModule> modules
) : IComparer<Type>
{
    private readonly HashSet<Type> _registered = [.. handlers.Select(handler => handler.Type)];
    private readonly Assembly[] _modules = [.. modules.Select(added => added.Module.Assembly)];

    /// <summary>Whether a handler of every event was registered, so a payload that no route names is covered too.</summary>
    public bool CoverEveryPayload => _registered.Any(type => type.IsGenericTypeDefinition);

    /// <summary>
    /// Whether the class was registered by name. Such a class runs once for each event. Any other class, such as a
    /// decorator that a factory wraps around each handler, runs as often as it is registered, because the dispatcher
    /// cannot tell a duplicate from a second handler.
    /// </summary>
    public bool IsRegistered(Type handlerType) =>
        _registered.Contains(handlerType)
        || (handlerType.IsGenericType && _registered.Contains(handlerType.GetGenericTypeDefinition()));

    public int Compare(Type? x, Type? y)
    {
        if (x is null || y is null || x == y)
        {
            return (x is null ? 0 : 1) - (y is null ? 0 : 1);
        }

        var result = _GetOrder(x).CompareTo(_GetOrder(y));

        if (result == 0)
        {
            result = _GetModule(x).CompareTo(_GetModule(y));
        }

        if (result == 0)
        {
            result = string.CompareOrdinal(x.FullName, y.FullName);
        }

        return result == 0 ? string.CompareOrdinal(x.Assembly.FullName, y.Assembly.FullName) : result;
    }

    private static int _GetOrder(Type handlerType) =>
        handlerType.GetCustomAttribute<DomainEventHandlerOrderAttribute>()?.Order ?? 0;

    // A handler of a project without a module runs after the handlers of every module.
    private int _GetModule(Type handlerType)
    {
        var module = Array.IndexOf(_modules, handlerType.Assembly);

        return module < 0 ? int.MaxValue : module;
    }
}

/// <summary>Records a class that <c>AddDomainEventHandler</c> registered. Recording it twice changes nothing.</summary>
/// <param name="Type">The class. A handler of every event is its generic type definition.</param>
internal sealed record RegisteredDomainEventHandler(Type Type);
