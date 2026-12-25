// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Tus;
using tusdotnet.Interfaces;

namespace Tests;

/// <summary>
/// A store under test whose process stops before one named call reaches it: that call throws and stores nothing, and
/// every other call goes through. What the store holds afterwards is what a crash at that point leaves.
/// </summary>
public class InterruptedTusStore : DispatchProxy
{
    private ITusStore _inner = null!;
    private string _stopBefore = null!;

    public static ITusStore Create(ITusStore inner, string stopBefore)
    {
        var proxy = Create<ILifecycleStore, InterruptedTusStore>();
        var self = (InterruptedTusStore)(object)proxy;
        self._inner = inner;
        self._stopBefore = stopBefore;

        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (string.Equals(targetMethod!.Name, _stopBefore, StringComparison.Ordinal))
        {
            throw new IOException($"The process stopped before {_stopBefore}.");
        }

        return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }

    /// <summary>What an upload endpoint uses of a store; the scenarios call for no concatenation.</summary>
    public interface ILifecycleStore
        : ITusPipelineStore,
            ITusCreationStore,
            ITusCreationDeferLengthStore,
            ITusReadableStore,
            ITusTerminationStore,
            ITusChecksumStore,
            ITusExpirationStore,
            ITusUploadLifecycleStore,
            ITusUploadClaimStore;
}
