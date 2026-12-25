// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Caching;

namespace Tests;

/// <summary>
/// A real cache with one seam: a test runs an action between the two writes a tagged completion makes, the record's
/// compare-and-swap and the tag entry, whichever order the store makes them in. An action that throws leaves what a
/// process that died there leaves: the first write applied and the second never made.
/// </summary>
#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type when the proxy is created.
internal class SecondWriteCache : DispatchProxy
#pragma warning restore CA1852
{
    private ICache _inner = null!;
    private Func<Task>? _action;
    private int _writes;

    /// <summary>Wraps <paramref name="inner" />; every call passes straight through until an action is set.</summary>
    public static (ICache Cache, SecondWriteCache Control) Wrap(ICache inner)
    {
        var proxy = Create<ICache, SecondWriteCache>();
        var control = (SecondWriteCache)(object)proxy;
        control._inner = inner;

        return (proxy, control);
    }

    /// <summary>Runs <paramref name="action" /> once, before the second write from now.</summary>
    public void BeforeSecondWrite(Func<Task> action)
    {
        _writes = 0;
        _action = action;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod ?? throw new InvalidOperationException("The proxy was called with no method.");

        if (
            _action is not { } action
            || method.Name is not (nameof(ICache.SetAddAsync) or nameof(ICache.TryReplaceIfEqualAsync))
            || ++_writes < 2
        )
        {
            return _Call(method, args);
        }

        _action = null;

        return method.ReturnType == typeof(ValueTask<bool>)
            ? _CallAfterAsync<bool>(action, method, args)
            : _CallAfterAsync<long>(action, method, args);
    }

    private async ValueTask<T> _CallAfterAsync<T>(Func<Task> action, MethodInfo method, object?[]? args)
    {
        await action();

        return await (ValueTask<T>)_Call(method, args)!;
    }

    private object? _Call(MethodInfo method, object?[]? args)
    {
        return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
