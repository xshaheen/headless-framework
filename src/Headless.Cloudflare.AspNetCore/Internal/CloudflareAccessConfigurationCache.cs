// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Cloudflare;

/// <summary>
/// Holds each Cloudflare Access scheme's signing keys, fetched from the team's certificate endpoint, and fetches them
/// again when they age past <see cref="CloudflareAccessOptions.JwksAutomaticRefreshInterval"/> or a token names a key
/// they lack.
/// </summary>
/// <remarks>
/// <para>
/// The handler is created per request, so the keys live here, one entry per scheme. Every fetch for a scheme runs
/// under one gate, so concurrent requests that need new keys share one fetch, and fetches are at least
/// <see cref="CloudflareAccessOptions.JwksRefreshCooldown"/> apart, successful or not. Both intervals are measured on
/// the clock the caller passes, so a test drives them with a fake clock.
/// </para>
/// <para>
/// A failed fetch keeps the last keys that were fetched; with none ever fetched, every token fails. The caller asks for
/// a key only after the token passed every check that needs no key, and an in-flight fetch runs independently of any
/// single caller's abort while still recording the attempt against <see cref="CloudflareAccessOptions.JwksRefreshCooldown"/>.
/// </para>
/// </remarks>
internal sealed class CloudflareAccessConfigurationCache(
    IHttpClientFactory httpClientFactory,
    ILogger<CloudflareAccessConfigurationCache> logger
) : IDisposable
{
    internal const string HttpClientName = "Headless.Cloudflare.Access";

    private readonly ConcurrentDictionary<string, SchemeKeys> _schemes = new(StringComparer.Ordinal);
#pragma warning disable CA2213 // Fix makes the code worse: disposing _disposeCts races with in-flight refreshes using its token; Cancel() already releases callbacks and production code allocates no timer or WaitHandle.
    private readonly CancellationTokenSource _disposeCts = new();
#pragma warning restore CA2213
    private int _disposed;

    internal CancellationToken DisposeToken => _disposeCts.Token;

    /// <summary>
    /// Returns the signing key named <paramref name="keyId"/>, fetching the keys first when they are stale or lack it
    /// and the cooldown allows; <see langword="null"/> when the scheme has no such key or the cache has been disposed.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<SecurityKey?> GetSigningKeyAsync(
        string scheme,
        CloudflareAccessOptions options,
        string keyId,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var state = _schemes.GetOrAdd(scheme, static _ => new SchemeKeys());
        var snapshot = state.Snapshot;
        var key = snapshot?.Find(keyId);

        if (key is not null)
        {
            if (!snapshot!.IsStale(timeProvider, timeProvider.GetTimestamp(), options))
            {
                return key;
            }

            // The keys aged out but still hold this one: one request starts the refresh while the rest keep using the
            // current keys instead of queueing behind the fetch.
            if (
                !_TryGetOrStartRefresh(
                    state,
                    scheme,
                    options,
                    keyId,
                    timeProvider,
                    joinExisting: false,
                    out var staleRefresh
                )
            )
            {
                return Volatile.Read(ref _disposed) != 0 ? null : key;
            }

            await staleRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);

            return Volatile.Read(ref _disposed) != 0 ? null : state.Snapshot?.Find(keyId);
        }

        // No keys yet, or a key they lack (a rotation): this request cannot authenticate without a fetch, so it joins
        // the one in flight or starts one if the cooldown allows.
        if (_TryGetOrStartRefresh(state, scheme, options, keyId, timeProvider, joinExisting: true, out var refresh))
        {
            await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return Volatile.Read(ref _disposed) != 0 ? null : state.Snapshot?.Find(keyId);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();

        foreach (var (_, state) in _schemes)
        {
            state.Snapshot = null;
        }
    }

    private bool _TryGetOrStartRefresh(
        SchemeKeys state,
        string scheme,
        CloudflareAccessOptions options,
        string keyId,
        TimeProvider timeProvider,
        bool joinExisting,
        [NotNullWhen(true)] out Task? refreshTask
    )
    {
        lock (state.Gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                refreshTask = null;

                return false;
            }

            var nowTimestamp = timeProvider.GetTimestamp();
            var snapshot = state.Snapshot;

            if (snapshot?.Find(keyId) is not null && !snapshot.IsStale(timeProvider, nowTimestamp, options))
            {
                refreshTask = null;

                return false;
            }

            if (state.InFlightRefresh is { } existing)
            {
                refreshTask = joinExisting ? existing : null;

                return refreshTask is not null;
            }

            if (
                state.LastAttemptTimestamp is { } lastAttempt
                && timeProvider.GetElapsedTime(lastAttempt, nowTimestamp) < options.JwksRefreshCooldown
            )
            {
                refreshTask = null;

                return false;
            }

            // Record the attempt before starting the fetch so an aborted caller cannot skip the cooldown.
            state.LastAttemptTimestamp = nowTimestamp;
            refreshTask = _RunRefreshAsync(state, scheme, options, nowTimestamp);

            // A synchronous completion already ran its finally block on this thread; only publish an active task.
            if (!refreshTask.IsCompleted)
            {
                state.InFlightRefresh = refreshTask;
            }

            return true;
        }
    }

    private async Task _RunRefreshAsync(
        SchemeKeys state,
        string scheme,
        CloudflareAccessOptions options,
        long startedTimestamp
    )
    {
        try
        {
            // Driven by the cache's lifetime, not a single caller's RequestAborted, so one client dropping its
            // connection cannot cancel a shared key rotation fetch other requests are awaiting.
            var keys = await _FetchAsync(scheme, options, _disposeCts.Token).ConfigureAwait(false);

            if (keys is not null && Volatile.Read(ref _disposed) == 0)
            {
                state.Snapshot = new KeySnapshot(keys, startedTimestamp);
                logger.LogAccessKeysRefreshed(scheme, keys.Count);
            }
        }
        finally
        {
            lock (state.Gate)
            {
                state.InFlightRefresh = null;
            }
        }
    }

    private async Task<Dictionary<string, SecurityKey>?> _FetchAsync(
        string scheme,
        CloudflareAccessOptions options,
        CancellationToken cancellationToken
    )
    {
        string body;

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client
                .GetAsync(new Uri(options.EffectiveMetadataAddress, UriKind.Absolute), cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogAccessKeysRejected(
                    scheme,
                    string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)response.StatusCode}")
                );

                return null;
            }

            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
#pragma warning disable CA1031 // An authentication boundary: any failed fetch (network, timeout, open circuit, oversized body) keeps the last keys and fails the token closed, never the request with a 500.
        catch (Exception e)
#pragma warning restore CA1031
        {
            logger.LogAccessKeysFetchFailed(e, scheme);

            return null;
        }

        IList<SecurityKey> signingKeys;

        try
        {
            signingKeys = JsonWebKeySet.Create(body).GetSigningKeys();
        }
        catch (ArgumentException)
        {
            logger.LogAccessKeysRejected(scheme, "the response is not a JSON Web Key Set");

            return null;
        }

        var keys = new Dictionary<string, SecurityKey>(StringComparer.Ordinal);

        foreach (var key in signingKeys)
        {
            if (!string.IsNullOrEmpty(key.KeyId))
            {
                keys.TryAdd(key.KeyId, key);
            }
        }

        if (keys.Count == 0)
        {
            logger.LogAccessKeysRejected(scheme, "the key set has no signing key with a key ID");

            return null;
        }

        return keys;
    }

    private sealed class SchemeKeys
    {
        public Lock Gate { get; } = new();

        // Read without the gate on the fast path; replaced whole, never mutated.
        public KeySnapshot? Snapshot
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        // Read and written only under the gate.
        public long? LastAttemptTimestamp { get; set; }

        public Task? InFlightRefresh { get; set; }
    }

    private sealed class KeySnapshot(Dictionary<string, SecurityKey> keys, long fetchedTimestamp)
    {
        public SecurityKey? Find(string keyId) => keys.GetValueOrDefault(keyId);

        public bool IsStale(TimeProvider timeProvider, long nowTimestamp, CloudflareAccessOptions options) =>
            timeProvider.GetElapsedTime(fetchedTimestamp, nowTimestamp) >= options.JwksAutomaticRefreshInterval;
    }
}
