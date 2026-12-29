// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// An L2 remote cache whose factory-store read (TryGetEntryAsync) and write (SetEntryAsync) can each be held
/// open behind an optional gate, so tests can cancel the caller while an L2 phase is in flight. The gate waits
/// honor the operation's cancellation token (a cancelled wait throws an OperationCanceledException carrying the
/// caller's token, like a real remote client). All other operations delegate to a real in-memory cache.
/// </summary>
internal sealed class GatedRemoteCache(TimeProvider timeProvider)
    : OwnedRemoteCacheAdapter(timeProvider, new InMemoryCacheOptions { CloneValues = true })
{
    /// <summary>When set, TryGetEntryAsync blocks on this gate (honoring the token) before reading.</summary>
    public TaskCompletionSource? ReadGate { get; set; }

    public TaskCompletionSource? ReadResponseGate { get; set; }

    public TaskCompletionSource ReadSnapshotCaptured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When set, SetEntryAsync blocks on this gate (honoring the token) before writing.</summary>
    public TaskCompletionSource? WriteGate { get; set; }

    /// <summary>
    /// When set, the scalar UpsertAsync and bulk UpsertAllAsync block on this gate (honoring the token) before
    /// writing, so tests can assert a caller returns before a backgrounded scalar/bulk L2 write completes.
    /// </summary>
    public TaskCompletionSource? UpsertGate { get; set; }

    public TaskCompletionSource? ReplaceIfEqualResponseGate { get; set; }

    public TaskCompletionSource ReplaceIfEqualCommitted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When set, every read (TryGetEntryAsync, GetWithExpirationAsync, …) throws this before the gate.</summary>
    public Exception? ReadFault { get; set; }

    /// <summary>When set, the factory-store SetEntryAsync throws this before the gate.</summary>
    public Exception? WriteFault { get; set; }

    /// <summary>When set, RemoveAsync throws this exception.</summary>
    public Exception? RemoveFault { get; set; }

    /// <summary>When set, ExpireAsync throws this exception.</summary>
    public Exception? ExpireFault { get; set; }

    /// <summary>Completed when a gated TryGetEntryAsync has started and is parked on the gate.</summary>
    public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed when a gated SetEntryAsync has started and is parked on the gate.</summary>
    public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed when a gated UpsertAsync/UpsertAllAsync has started and is parked on the gate.</summary>
    public TaskCompletionSource UpsertStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed when a gated SetEntryAsync has written to the inner cache after its gate opened.</summary>
    public TaskCompletionSource WriteCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed when a gated UpsertAsync/UpsertAllAsync has written to the inner cache after its gate opened.</summary>
    public TaskCompletionSource UpsertCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int ReadAttempts { get; private set; }

    public int SetEntryAttempts { get; private set; }

    public override async ValueTask<CacheStoreEntry<T>> TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        var entry = await base.TryGetEntryAsync<T>(key, readOptions, cancellationToken);
        if (ReadResponseGate is { } gate)
        {
            ReadSnapshotCaptured.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        return entry;
    }

    public override async ValueTask<CacheStoreEntry<T>[]> TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        // One gate wait for the whole bulk read (mirrors the single MGET boundary the real store issues), then
        // delegate to the inner cache's bulk primitive.
        await _WaitReadGateAsync(cancellationToken);

        return await base.TryGetAllEntriesAsync<T>(keys, readOptions, cancellationToken);
    }

    private async ValueTask _WaitReadGateAsync(CancellationToken cancellationToken)
    {
        ReadAttempts++;

        if (ReadFault is { } fault)
        {
            throw fault;
        }

        if (ReadGate is { } gate)
        {
            ReadStarted.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }
    }

    // Non-async forwarder: `in` parameters are not allowed on async methods, so copy the descriptor by value.
    public override ValueTask<bool> SetEntryAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
    {
        return _SetEntryCoreAsync(key, entry, cancellationToken);
    }

    private async ValueTask<bool> _SetEntryCoreAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
    {
        SetEntryAttempts++;

        if (WriteFault is { } fault)
        {
            throw fault;
        }

        if (WriteGate is { } gate)
        {
            WriteStarted.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        var written = await base.SetEntryAsync(key, in entry, cancellationToken);

        if (WriteGate is not null)
        {
            WriteCompleted.TrySetResult();
        }

        return written;
    }

    public override async ValueTask<bool> UpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        if (UpsertGate is { } gate)
        {
            UpsertStarted.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        var upserted = await base.UpsertAsync(key, value, expiration, cancellationToken);

        if (UpsertGate is not null)
        {
            UpsertCompleted.TrySetResult();
        }

        return upserted;
    }

    public override async ValueTask<int> UpsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        if (UpsertGate is { } gate)
        {
            UpsertStarted.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        var upserted = await base.UpsertAllAsync(value, expiration, cancellationToken);

        if (UpsertGate is not null)
        {
            UpsertCompleted.TrySetResult();
        }

        return upserted;
    }

    public override async ValueTask<bool> TryReplaceIfEqualAsync<T>(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        var gate = ReplaceIfEqualResponseGate;
        var replaced = await base.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken);
        if (gate is not null)
        {
            ReplaceIfEqualCommitted.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        return replaced;
    }

    public override async ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAllAsync<T>(cacheKeys, cancellationToken);
    }

    public override async ValueTask<CacheValueWithExpiration<T>> GetWithExpirationAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetWithExpirationAsync<T>(key, cancellationToken);
    }

    public override async ValueTask<IDictionary<string, CacheValueWithExpiration<T>>> GetAllWithExpirationAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAllWithExpirationAsync<T>(cacheKeys, cancellationToken);
    }

    public override async ValueTask<CacheValue<T>> GetAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAsync<T>(key, cancellationToken);
    }

    public override async ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.ExistsAsync(key, cancellationToken);
    }

    public override async ValueTask<TimeSpan?> GetExpirationAsync(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetExpirationAsync(key, cancellationToken);
    }

    public override async ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetSetAsync<T>(key, pageIndex, pageSize, cancellationToken);
    }

    public override async ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAllSetMembersAsync<T>(key, cancellationToken);
    }

    public override async ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        await _WaitReadGateAsync(cancellationToken);
        await base.RefreshAsync(key, cancellationToken);
    }

    public override ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        if (RemoveFault is { } fault)
        {
            throw fault;
        }

        return base.RemoveAsync(key, cancellationToken);
    }

    public override ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default)
    {
        if (ExpireFault is { } fault)
        {
            throw fault;
        }

        return base.ExpireAsync(key, cancellationToken);
    }
}
