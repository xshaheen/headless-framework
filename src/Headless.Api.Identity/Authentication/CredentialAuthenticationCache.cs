// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;

namespace Headless.Api.Identity;

/// <summary>
/// Remembers the principal of a successful Basic or API-key authentication for a short, absolute lifetime, so a client
/// that repeats the same credential skips the full check while its entry is live and its shared version matches.
/// </summary>
/// <remarks>
/// <para>
/// The cache never holds or is keyed by a secret: the key is an HMAC-SHA256 of the scheme and the credential under a
/// random key drawn when the process starts, so a memory dump shows no credential and no key outlives a restart.
/// Only successes are stored; a failed credential always runs the full path, so the cache answers no guess and never
/// bypasses Identity's failed-attempt counting.
/// </para>
/// <para>
/// Like <c>UserAgentParser</c>, it owns private <see cref="MemoryCache"/> instances rather than the host's shared
/// <c>IMemoryCache</c>: entries derive from request credentials, must not compete for the application's cache budget,
/// and never cross a process boundary. Each scheme gets its own size-bounded cache, created on its first use with that
/// scheme's <c>CredentialCacheMaxEntries</c>.
/// </para>
/// </remarks>
internal sealed class CredentialAuthenticationCache(TimeProvider timeProvider) : IDisposable
{
    internal static readonly TimeSpan MaxDuration = TimeSpan.FromHours(1);

    private const int _StackallocThreshold = 256;

    private readonly byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, MemoryCache> _schemes = new(StringComparer.Ordinal);
    private readonly ISystemClock _clock = new TimeProviderClock(timeProvider);
    private Generation? _generation;

    public static CredentialAuthenticationCache? ResolveIfEnabled(HttpContext context, ICredentialCacheOptions options)
    {
        return options.CredentialCacheDuration > TimeSpan.Zero
            ? context.RequestServices.GetRequiredService<CredentialAuthenticationCache>()
            : null;
    }

    public async ValueTask<(CacheKey? Key, ClaimsPrincipal? Principal)> LookupAsync(
        HttpContext context,
        string scheme,
        string credential
    )
    {
        var invalidator = context.RequestServices.GetService<CredentialCacheInvalidator>();
        var generationBeforeRead = Volatile.Read(ref _generation);

        // Read before the full check so a request overlapping revocation cannot cache an old result under the new version.
        if (
            invalidator is null
            || await invalidator.ReadVersionAsync(context.RequestAborted).ConfigureAwait(false) is not { } version
        )
        {
            return default;
        }

        var hash = ComputeKey(scheme, credential);
        CacheKey key;
        ClaimsPrincipal? principal = null;
        lock (_cacheLock)
        {
            var generation = _generation;
            if (generation is null || generation.Version != version)
            {
                // A read that overlaps another rotation cannot tell which different version was published last.
                if (!ReferenceEquals(generation, generationBeforeRead))
                {
                    return default;
                }

                foreach (var cache in _schemes.Values)
                {
                    cache.Clear();
                }

                generation = new Generation(version);
                Volatile.Write(ref _generation, generation);
            }

            key = new CacheKey(hash, generation);
            if (_schemes.TryGetValue(scheme, out var currentCache))
            {
                currentCache.TryGetValue(hash, out principal);
            }
        }

        return (key, principal is null ? null : _Copy(principal));
    }

    /// <summary>Derives the cache key for <paramref name="credential"/> presented to <paramref name="scheme"/>.</summary>
    public string ComputeKey(string scheme, string credential)
    {
        // scheme NUL credential: a scheme name never contains NUL, so two (scheme, credential) pairs never share bytes.
        var length = Encoding.UTF8.GetByteCount(scheme) + 1 + Encoding.UTF8.GetByteCount(credential);
        var rented = length > _StackallocThreshold ? ArrayPool<byte>.Shared.Rent(length) : null;
        var buffer = rented is null ? stackalloc byte[_StackallocThreshold] : rented;

        try
        {
            var written = Encoding.UTF8.GetBytes(scheme, buffer);
            buffer[written++] = 0;
            written += Encoding.UTF8.GetBytes(credential, buffer[written..]);

            Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
            HMACSHA256.HashData(_hmacKey, buffer[..written], hash);

            return Convert.ToBase64String(hash);
        }
        finally
        {
            // The buffer held the raw credential; wipe it before the memory is reused.
            buffer.Clear();

            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Caches a copy of <paramref name="principal"/> under <paramref name="key"/> for the scheme's lifetime.</summary>
    public void Set(string scheme, CacheKey key, ClaimsPrincipal principal, ICredentialCacheOptions options)
    {
        // Store a copy: the caller hands the original to its request, which may add claims to it.
        var copy = _Copy(principal);
        lock (_cacheLock)
        {
            // A credential check may finish after another request has cleared the previous generation.
            if (!ReferenceEquals(key.Generation, _generation))
            {
                return;
            }

            if (!_schemes.TryGetValue(scheme, out var cache))
            {
                cache = new MemoryCache(
                    new MemoryCacheOptions { SizeLimit = options.CredentialCacheMaxEntries, Clock = _clock }
                );
                _schemes.Add(scheme, cache);
            }

            cache.Set(
                key.Hash,
                copy,
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(options.CredentialCacheDuration!.Value)
            );
        }
    }

    public void Dispose()
    {
        lock (_cacheLock)
        {
            foreach (var cache in _schemes.Values)
            {
                cache.Dispose();
            }
        }
    }

    // ClaimsPrincipal.Clone() shares the identities, so a claim one request adds would reach every later hit; clone each
    // identity (and with it each claim) instead.
    private static ClaimsPrincipal _Copy(ClaimsPrincipal principal)
    {
        return new ClaimsPrincipal(principal.Identities.Select(static identity => identity.Clone()));
    }

    public readonly record struct CacheKey(string Hash, Generation Generation);

    public sealed record Generation(Guid Version);

    private sealed class TimeProviderClock(TimeProvider timeProvider) : ISystemClock
    {
        public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    }
}
