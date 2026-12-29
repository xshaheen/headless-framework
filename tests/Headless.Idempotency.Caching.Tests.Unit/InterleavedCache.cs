// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Caching;

namespace Tests;

/// <summary>
/// A real cache with two seams. One runs an action before one of the two writes a tagged completion makes, the
/// record's compare-and-swap and the tag index, whichever order the store makes them in. The other runs an action
/// after a call took effect and before its caller sees the answer, which is where a caller stalls. An action that
/// throws leaves what a process that died there leaves.
/// </summary>
#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type when the proxy is created.
internal class InterleavedCache : DispatchProxy
#pragma warning restore CA1852
{
    private ICache _inner = null!;
    private Func<Task>? _before;
    private int _writesLeft;
    private Func<Task>? _after;
    private string? _afterMethod;
    private Func<string, Task>? _beforeEachReplace;

    /// <summary>Wraps <paramref name="inner" />; every call passes straight through until an action is set.</summary>
    public static (ICache Cache, InterleavedCache Control) Wrap(ICache inner)
    {
        var proxy = Create<ICache, InterleavedCache>();
        var control = (InterleavedCache)(object)proxy;
        control._inner = inner;

        return (proxy, control);
    }

    /// <summary>Runs <paramref name="action" /> once, before write number <paramref name="write" /> from now.</summary>
    public void BeforeWrite(int write, Func<Task> action)
    {
        _writesLeft = write;
        _before = action;
    }

    /// <summary>
    /// Runs <paramref name="action" /> once, after the next call of the <see cref="ICache" /> member
    /// <paramref name="method" /> took effect and before its caller sees the answer.
    /// </summary>
    public void AfterNext(string method, Func<Task> action)
    {
        _afterMethod = method;
        _after = action;
    }

    /// <summary>Runs <paramref name="action" /> before every <see cref="ICache.TryReplaceIfEqualAsync{T}" /> call.</summary>
    public void BeforeEachReplace(Func<string, Task> action)
    {
        _beforeEachReplace = action;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod ?? throw new InvalidOperationException("The proxy was called with no method.");

        if (
            _beforeEachReplace is { } beforeEachReplace
            && string.Equals(method.Name, nameof(ICache.TryReplaceIfEqualAsync), StringComparison.Ordinal)
            && args is [string cacheKey, ..]
        )
        {
            return _Interleave(() => beforeEachReplace(cacheKey), method, args, after: null);
        }

        if (_after is { } after && string.Equals(method.Name, _afterMethod, StringComparison.Ordinal))
        {
            _after = null;

            return _Interleave(before: null, method, args, after);
        }

        if (
            _before is { } before
            && method.Name is nameof(ICache.SetAddAsync) or nameof(ICache.TryReplaceIfEqualAsync)
            && --_writesLeft <= 0
        )
        {
            _before = null;

            return _Interleave(before, method, args, after: null);
        }

        return _Call(method, args);
    }

    private object _Interleave(Func<Task>? before, MethodInfo method, object?[]? args, Func<Task>? after)
    {
        if (method.ReturnType == typeof(ValueTask<bool>))
        {
            return _InterleaveAsync<bool>(before, method, args, after);
        }

        return method.ReturnType == typeof(ValueTask<long>)
            ? _InterleaveAsync<long>(before, method, args, after)
            : _InterleaveAsync<CacheValue<byte[]>>(before, method, args, after);
    }

    private async ValueTask<T> _InterleaveAsync<T>(
        Func<Task>? before,
        MethodInfo method,
        object?[]? args,
        Func<Task>? after
    )
    {
        if (before is not null)
        {
            await before();
        }

        var answer = await (ValueTask<T>)_Call(method, args)!;

        if (after is not null)
        {
            await after();
        }

        return answer;
    }

    private object? _Call(MethodInfo method, object?[]? args)
    {
        return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
