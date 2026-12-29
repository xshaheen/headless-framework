// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;
using StackExchange.Redis;

namespace Headless.Redis;

/// <summary>
/// Manages loading and evaluating Lua scripts on a Redis cluster, with automatic recovery from
/// NOSCRIPT errors caused by topology changes (failover, node restart, script-cache flush).
/// </summary>
/// <remarks>
/// Callers pass <see cref="RedisScriptDefinition"/> singletons straight to <see cref="EvaluateAsync"/>.
/// The first evaluation of a script loads it onto every writable node via <c>SCRIPT LOAD</c>, and
/// later evaluations run it by SHA using <c>EVALSHA</c>. Never preload in the host start, which would block it on a
/// Redis round trip: a package that wants its scripts ready before first use calls <see cref="LoadAsync"/> from a
/// warm-up that does not gate readiness, as the Redis cache, lock, and coordination packages do.
/// When a node returns <c>NOSCRIPT</c> (for example after a promoted replica or a cache flush), the
/// loader falls back to plain <c>EVAL</c> for the affected call and resets the internal SHA cache so
/// the next caller triggers a fresh reload.
/// <para>
/// Each concrete <see cref="RedisScriptDefinition"/> type must be represented by a single shared
/// instance; the loader keys its cache on the concrete type and rejects duplicate instances of the
/// same type.
/// </para>
/// </remarks>
// ReSharper disable InconsistentNaming
public sealed class HeadlessRedisScriptsLoader(
    IConnectionMultiplexer multiplexer,
    TimeProvider? timeProvider = null,
    ILogger<HeadlessRedisScriptsLoader>? logger = null
) : IDisposable
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly AsyncLock _loadScriptsLock = new();

    // Synchronizes ConnectionRestored attach/detach against Dispose so a concurrent load never leaves
    // a handler attached after Dispose. _OnConnectionRestored is lock-free, so holding this lock around
    // event subscription cannot deadlock.
    private readonly Lock _subscriptionLock = new();
    private bool _eventsSubscribed;
    private bool _disposed;

    // Bounds a single SCRIPT LOAD round-trip so a stalled load cannot wedge _loadScriptsLock
    // indefinitely (the load runs while the lock is held and previously ignored the caller's CT).
    private static readonly TimeSpan _ScriptLoadTimeout = TimeSpan.FromSeconds(30);

    private ScriptsLoadState _state = new(1, new Dictionary<Type, LoadedRedisScript>());

    /// <summary>
    /// Loads all <paramref name="scriptDefinitions"/> onto every writable Redis node via
    /// <c>SCRIPT LOAD</c>, skipping any already loaded. Safe to call concurrently and idempotently.
    /// </summary>
    /// <param name="scriptDefinitions">
    /// The script definitions to load. Each concrete type must appear only once across all calls
    /// (the same singleton instance). Duplicate types with the same instance are de-duplicated
    /// silently; duplicate types with different instances throw <see cref="InvalidOperationException"/>.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the load operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="scriptDefinitions"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when multiple distinct instances of the same <see cref="RedisScriptDefinition"/>
    /// concrete type are provided.
    /// </exception>
    /// <exception cref="RedisConnectionException">
    /// Thrown when no writable Redis endpoints are reachable during the load.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is canceled or the per-load 30-second
    /// timeout elapses.
    /// </exception>
    public async ValueTask LoadAsync(
        IEnumerable<RedisScriptDefinition> scriptDefinitions,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scriptDefinitions);

        var definitions = _GetDistinctDefinitions(scriptDefinitions);
        if (definitions.Count is 0)
        {
            return;
        }

        var state = Volatile.Read(ref _state);

        if (state.IsLoaded && _ContainsAll(definitions, state))
        {
            return;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var timestamp = _timeProvider.GetTimestamp();

            using (await _loadScriptsLock.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                _SubscribeConnectionRestored();

                state = Volatile.Read(ref _state);

                if (state.IsLoaded && _ContainsAll(definitions, state))
                {
                    return;
                }

                var missingDefinitions = _GetMissingDefinitions(definitions, state);

                if (missingDefinitions.Length is 0)
                {
                    return;
                }

                logger?.LogPreparingLuaScript();

                var loadedScripts = new Dictionary<Type, LoadedRedisScript>(state.LoadedScripts);
                var loadedEndpointCount = 0;

                foreach (var endpoint in multiplexer.GetEndPoints())
                {
                    var server = multiplexer.GetServer(endpoint);

                    if (server.IsReplica || !server.IsConnected)
                    {
                        continue;
                    }

                    logger?.LogLoadingLuaScripts(endpoint);

                    // Bound the bulk SCRIPT LOAD with real time: it runs while _loadScriptsLock is held and
                    // StackExchange.Redis does not honor a CancellationToken, so a stalled load would wedge
                    // the lock. Real time keeps an app or test FakeTimeProvider from freezing or prematurely
                    // aborting the I/O wait.
                    var loadTasks = missingDefinitions.Select(script => script.LoadAsync(server)).ToArray();
                    var loadAllTask = Task.WhenAll(loadTasks).WithAggregatedExceptions();
                    LoadedLuaScript[] results;

                    using (var timeoutCts = TimeProvider.System.CreateCancellationTokenSource(_ScriptLoadTimeout))
                    using (
                        var loadCts = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            timeoutCts.Token
                        )
                    )
                    {
                        try
                        {
                            results = await loadAllTask.WaitAsync(loadCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
                        {
                            loadAllTask.Forget();
                            throw;
                        }
                    }

                    for (var index = 0; index < missingDefinitions.Length; index++)
                    {
                        var definition = missingDefinitions[index];
                        loadedScripts[definition.GetType()] = new LoadedRedisScript(definition, results[index]);
                    }

                    loadedEndpointCount++;
                }

                if (loadedEndpointCount == 0)
                {
                    throw _NoWritableEndpointsException();
                }

                if (!_TryPublishLoadedScripts(state, loadedScripts))
                {
                    continue;
                }

                var elapsed = _timeProvider.GetElapsedTime(timestamp);
                logger?.LogScriptsLoadedSuccessfully(elapsed);

                return;
            }
        }
    }

    /// <summary>
    /// Evaluates a Lua script on <paramref name="db"/> with automatic recovery from NOSCRIPT errors.
    /// </summary>
    /// <param name="db">The Redis database to execute the script on.</param>
    /// <param name="scriptDefinition">The script to evaluate. A script not yet loaded is loaded onto every writable node before it runs.</param>
    /// <param name="parameters">Parameters passed to the Lua script (keys and argv), or <see langword="null"/> if the script takes no parameters.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The raw result returned by the Lua script.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="db"/> or <paramref name="scriptDefinition"/> is <see langword="null"/>.</exception>
    /// <exception cref="RedisConnectionException">
    /// Thrown when no writable Redis endpoints are reachable during an on-demand script load.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is canceled.
    /// </exception>
    public async Task<RedisResult> EvaluateAsync(
        IDatabase db,
        RedisScriptDefinition scriptDefinition,
        object? parameters,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(db);
        Argument.IsNotNull(scriptDefinition);

        cancellationToken.ThrowIfCancellationRequested();

        var script = await _GetOrLoadScriptAsync(scriptDefinition, cancellationToken).ConfigureAwait(false);
        var versionAtStart = Volatile.Read(ref _state).Version;

        try
        {
            return await db.ScriptEvaluateAsync(script, parameters).ConfigureAwait(false);
        }
        catch (RedisServerException e) when (IsNoScriptError(e))
        {
            logger?.LogNoScriptRetry();

            // The node that served this EVALSHA is missing the script — typically a replica that
            // was promoted to primary after the initial SCRIPT LOAD, or a flushed/cold cache.
            // Recover by re-running the full body via EVAL, which cannot raise NOSCRIPT and
            // re-populates that node's script cache as a side effect. The version-guarded reset
            // (skipped if another caller already reloaded) drops the stale SHA handles so the next
            // caller reloads against the current topology and resumes the fast EVALSHA path.
            _ResetScripts(versionAtStart);
            cancellationToken.ThrowIfCancellationRequested();

            return await scriptDefinition.EvaluateWithoutScriptCacheAsync(db, parameters).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Clears all cached script SHAs, forcing a full reload on the next <see cref="LoadAsync"/>
    /// or <see cref="EvaluateAsync"/> call.
    /// </summary>
    /// <remarks>
    /// Called automatically when the multiplexer raises <c>ConnectionRestored</c> (a reconnected
    /// node may have lost its script cache). May also be called manually after an out-of-band
    /// topology change. The method is lock-free and safe to call concurrently.
    /// </remarks>
    public void ResetScripts()
    {
        while (true)
        {
            var state = Volatile.Read(ref _state);

            var resetVersion = state.IsLoaded ? state.Version + 1 : state.Version + 2;
            var resetState = new ScriptsLoadState(resetVersion, new Dictionary<Type, LoadedRedisScript>());

            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, resetState, state), state))
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_subscriptionLock)
        {
            _disposed = true;

            if (!_eventsSubscribed)
            {
                return;
            }

            _eventsSubscribed = false;
            multiplexer.ConnectionRestored -= _OnConnectionRestored;
        }
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="e"/> is a NOSCRIPT error from Redis.</summary>
    /// <param name="e">The server exception to inspect.</param>
    /// <returns><see langword="true"/> when the exception message starts with <c>NOSCRIPT</c>; otherwise <see langword="false"/>.</returns>
    public static bool IsNoScriptError(RedisServerException e)
    {
        return e.Message.StartsWith("NOSCRIPT", StringComparison.Ordinal);
    }

    private void _OnConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        logger?.LogConnectionRestored();
        ResetScripts();
    }

    // ValueTask: the loaded case completes synchronously on every script call, and a completed Task<T> of a
    // reference type is allocated per call while a synchronously completed ValueTask<T> is not.
    private async ValueTask<LoadedLuaScript> _GetOrLoadScriptAsync(
        RedisScriptDefinition scriptDefinition,
        CancellationToken cancellationToken
    )
    {
        var state = Volatile.Read(ref _state);

        if (state.IsLoaded && _GetLoadedScript(scriptDefinition, state) is { } current)
        {
            return current;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (await _loadScriptsLock.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                _SubscribeConnectionRestored();

                state = Volatile.Read(ref _state);

                if (state.IsLoaded && _GetLoadedScript(scriptDefinition, state) is { } currentAfterLock)
                {
                    return currentAfterLock;
                }

                logger?.LogPreparingLuaScript();

                LoadedLuaScript? loadedScript = null;
                var loadedEndpointCount = 0;

                foreach (var endpoint in multiplexer.GetEndPoints())
                {
                    var server = multiplexer.GetServer(endpoint);

                    if (server.IsReplica || !server.IsConnected)
                    {
                        continue;
                    }

                    logger?.LogLoadingLuaScripts(endpoint);

                    // Bound the SCRIPT LOAD with real time: it runs while _loadScriptsLock is held and
                    // StackExchange.Redis does not honor a CancellationToken, so a stalled load would wedge
                    // the lock. Real time keeps an app or test FakeTimeProvider from freezing or prematurely
                    // aborting the I/O wait.
                    using (var timeoutCts = TimeProvider.System.CreateCancellationTokenSource(_ScriptLoadTimeout))
                    using (
                        var loadCts = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            timeoutCts.Token
                        )
                    )
                    {
                        var loadTask = scriptDefinition.LoadAsync(server);

                        try
                        {
                            loadedScript = await loadTask.WaitAsync(loadCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
                        {
                            loadTask.Forget();
                            throw;
                        }
                    }

                    loadedEndpointCount++;
                }

                if (loadedEndpointCount == 0 || loadedScript is null)
                {
                    throw _NoWritableEndpointsException();
                }

                var loadedScripts = new Dictionary<Type, LoadedRedisScript>(state.LoadedScripts)
                {
                    [scriptDefinition.GetType()] = new LoadedRedisScript(scriptDefinition, loadedScript),
                };

                if (!_TryPublishLoadedScripts(state, loadedScripts))
                {
                    continue;
                }

                return loadedScript;
            }
        }
    }

    private static LoadedLuaScript? _GetLoadedScript(RedisScriptDefinition scriptDefinition, ScriptsLoadState state)
    {
        if (!state.LoadedScripts.TryGetValue(scriptDefinition.GetType(), out var loadedScript))
        {
            return null;
        }

        _EnsureSameDefinitionInstance(scriptDefinition, loadedScript.Definition);

        return loadedScript.Script;
    }

    private static bool _ContainsAll(IReadOnlyList<RedisScriptDefinition> scriptDefinitions, ScriptsLoadState state)
    {
        return scriptDefinitions.All(scriptDefinition => _GetLoadedScript(scriptDefinition, state) is not null);
    }

    private static RedisScriptDefinition[] _GetMissingDefinitions(
        List<RedisScriptDefinition> definitions,
        ScriptsLoadState state
    )
    {
        return [.. definitions.Where(scriptDefinition => _GetLoadedScript(scriptDefinition, state) is null)];
    }

    private void _ResetScripts(int expectedVersion)
    {
        while (true)
        {
            var state = Volatile.Read(ref _state);

            if (state.Version != expectedVersion || !state.IsLoaded)
            {
                return;
            }

            var resetState = new ScriptsLoadState(state.Version + 1, new Dictionary<Type, LoadedRedisScript>());

            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, resetState, state), state))
            {
                return;
            }
        }
    }

    private bool _TryPublishLoadedScripts(
        ScriptsLoadState expectedState,
        Dictionary<Type, LoadedRedisScript> loadedScripts
    )
    {
        var loadedVersion = expectedState.IsLoaded ? expectedState.Version : expectedState.Version + 1;
        var loadedState = new ScriptsLoadState(loadedVersion, loadedScripts);

        return ReferenceEquals(Interlocked.CompareExchange(ref _state, loadedState, expectedState), expectedState);
    }

    private void _SubscribeConnectionRestored()
    {
        lock (_subscriptionLock)
        {
            if (_disposed || _eventsSubscribed)
            {
                return;
            }

            multiplexer.ConnectionRestored += _OnConnectionRestored;
            _eventsSubscribed = true;
        }
    }

    private static List<RedisScriptDefinition> _GetDistinctDefinitions(
        IEnumerable<RedisScriptDefinition> scriptDefinitions
    )
    {
        var definitions = new List<RedisScriptDefinition>();
        var definitionsByType = new Dictionary<Type, RedisScriptDefinition>();

        foreach (var scriptDefinition in scriptDefinitions)
        {
            Argument.IsNotNull(scriptDefinition);

            var definitionType = scriptDefinition.GetType();

            if (definitionsByType.TryGetValue(definitionType, out var existingDefinition))
            {
                _EnsureSameDefinitionInstance(scriptDefinition, existingDefinition);
                continue;
            }

            definitionsByType.Add(definitionType, scriptDefinition);
            definitions.Add(scriptDefinition);
        }

        return definitions;
    }

    private static RedisConnectionException _NoWritableEndpointsException()
    {
#pragma warning disable CS0618 // The replacement overload swaps CommandRetryNever for caller-chosen flags; keep that retry contract.
        return new RedisConnectionException(
            ConnectionFailureType.UnableToConnect,
            "No writable Redis endpoints were available for Lua script loading."
        );
#pragma warning restore CS0618
    }

    private static void _EnsureSameDefinitionInstance(
        RedisScriptDefinition scriptDefinition,
        RedisScriptDefinition existingDefinition
    )
    {
        if (!ReferenceEquals(scriptDefinition, existingDefinition))
        {
            throw new InvalidOperationException(
                $"Redis script definition type '{scriptDefinition.GetType().FullName}' was provided by multiple instances. "
                    + "Redis script definitions must be immutable singleton instances per concrete type."
            );
        }
    }

    private sealed record ScriptsLoadState(int Version, IReadOnlyDictionary<Type, LoadedRedisScript> LoadedScripts)
    {
        public bool IsLoaded => (Version & 1) == 0;
    }

    private sealed record LoadedRedisScript(RedisScriptDefinition Definition, LoadedLuaScript Script);
}
