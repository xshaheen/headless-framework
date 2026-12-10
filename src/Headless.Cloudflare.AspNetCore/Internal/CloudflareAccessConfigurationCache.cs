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
/// a key only after the token passed every check that needs no key, so a forged token cannot spend the cooldown.
/// </para>
/// </remarks>
internal sealed class CloudflareAccessConfigurationCache(
    IHttpClientFactory httpClientFactory,
    ILogger<CloudflareAccessConfigurationCache> logger
) : IDisposable
{
    internal const string HttpClientName = "Headless.Cloudflare.Access";

    private readonly ConcurrentDictionary<string, SchemeKeys> _schemes = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the signing key named <paramref name="keyId"/>, fetching the keys first when they are stale or lack it
    /// and the cooldown allows; <see langword="null"/> when the scheme has no such key.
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
        var state = _schemes.GetOrAdd(scheme, static _ => new SchemeKeys());
        var snapshot = state.Snapshot;
        var key = snapshot?.Find(keyId);

        if (key is not null)
        {
            if (!snapshot!.IsStale(timeProvider.GetUtcNow(), options))
            {
                return key;
            }

            // The keys aged out but still hold this one: one request refreshes them while the rest keep using the
            // current keys instead of queueing behind the fetch.
            if (!state.Gate.Wait(0, CancellationToken.None))
            {
                return key;
            }

            try
            {
                await _RefreshIfDueAsync(state, scheme, options, keyId, timeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                state.Gate.Release();
            }

            return state.Snapshot?.Find(keyId);
        }

        // No keys yet, or a key they lack (a rotation): this request cannot authenticate without a fetch, so it waits
        // for the one in flight or runs it.
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await _RefreshIfDueAsync(state, scheme, options, keyId, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }

        return state.Snapshot?.Find(keyId);
    }

    public void Dispose()
    {
        foreach (var state in _schemes.Values)
        {
            state.Gate.Dispose();
        }
    }

    // Runs under the scheme's gate.
    private async Task _RefreshIfDueAsync(
        SchemeKeys state,
        string scheme,
        CloudflareAccessOptions options,
        string keyId,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        var now = timeProvider.GetUtcNow();
        var snapshot = state.Snapshot;

        // The fetch this request waited on may already have brought the key.
        if (snapshot?.Find(keyId) is not null && !snapshot.IsStale(now, options))
        {
            return;
        }

        if (state.LastAttemptAt is { } lastAttempt && now < lastAttempt + options.JwksRefreshCooldown)
        {
            return;
        }

        var keys = await _FetchAsync(scheme, options, cancellationToken).ConfigureAwait(false);

        // Recorded only once the fetch ran to an outcome: a fetch the caller cancelled leaves the next request free to
        // try at once.
        state.LastAttemptAt = now;

        if (keys is not null)
        {
            state.Snapshot = new KeySnapshot(keys, now);
            logger.LogAccessKeysRefreshed(scheme, keys.Count);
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
            throw;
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
        public SemaphoreSlim Gate { get; } = new(1, 1);

        // Read without the gate on the fast path; replaced whole, never mutated.
        public KeySnapshot? Snapshot
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        // Read and written only under the gate.
        public DateTimeOffset? LastAttemptAt { get; set; }
    }

    private sealed class KeySnapshot(Dictionary<string, SecurityKey> keys, DateTimeOffset fetchedAt)
    {
        public SecurityKey? Find(string keyId) => keys.GetValueOrDefault(keyId);

        public bool IsStale(DateTimeOffset now, CloudflareAccessOptions options) =>
            now >= fetchedAt + options.JwksAutomaticRefreshInterval;
    }
}
