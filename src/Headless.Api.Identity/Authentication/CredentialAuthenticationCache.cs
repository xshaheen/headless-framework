// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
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
/// that repeats the same credential skips the full check while its entry is live and its user's shared version matches.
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
/// scheme's <c>CredentialCacheMaxEntries</c>, and publishes its hits and misses under a name that ends in the scheme.
/// </para>
/// </remarks>
internal sealed class CredentialAuthenticationCache(TimeProvider timeProvider, IMeterFactory? meterFactory = null)
    : IDisposable
{
    internal const string CacheNamePrefix = "Headless.Api.Identity.Credentials.";

    internal static readonly TimeSpan MaxDuration = TimeSpan.FromHours(1);

    private const int _StackallocThreshold = 256;

    private readonly byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
    private readonly Lock _createLock = new();
    private readonly ConcurrentDictionary<string, MemoryCache> _schemes = new(StringComparer.Ordinal);
    private readonly ISystemClock _clock = new TimeProviderClock(timeProvider);

    public static CredentialAuthenticationCache? ResolveIfEnabled(HttpContext context, ICredentialCacheOptions options)
    {
        return options.CredentialCacheDuration > TimeSpan.Zero
            ? context.RequestServices.GetRequiredService<CredentialAuthenticationCache>()
            : null;
    }

    /// <summary>
    /// Returns the cached principal for <paramref name="credential"/> when its user's shared version still matches,
    /// or the key to pass to <see cref="Set"/> after a full check, or neither when the request must not be cached.
    /// </summary>
    /// <remarks>
    /// A credential with no entry has no user to read a version for, so its result is stored as filled under no
    /// version. That is the oldest state a user can be in: if a version exists, the next request sees the mismatch
    /// and runs the full check again after reading it.
    /// </remarks>
    public async ValueTask<(CacheKey? Key, ClaimsPrincipal? Principal)> LookupAsync(
        HttpContext context,
        string scheme,
        string credential
    )
    {
        // Options validation refuses a positive duration without an invalidator, so one is always registered here.
        var invalidator = context.RequestServices.GetRequiredService<CredentialCacheInvalidator>();
        // An entry's age counts from before its check, so a check that outlasts a version cannot outlive it.
        var startedTimestamp = timeProvider.GetTimestamp();
        var hash = ComputeKey(scheme, credential);

        if (
            !_schemes.TryGetValue(scheme, out var cache)
            || !cache.TryGetValue(hash, out Entry? entry)
            || entry is null
            // A version must outlive every entry, and entries must end on time whatever the wall clock does.
            || timeProvider.GetElapsedTime(entry.FilledTimestamp) >= entry.Duration
        )
        {
            return (new CacheKey(hash, UserId: null, Version: null, startedTimestamp), null);
        }

        // Read before the full check so a request overlapping revocation cannot cache an old result under the new version.
        var read = await invalidator.ReadVersionAsync(entry.UserId, context.RequestAborted).ConfigureAwait(false);

        if (!read.IsReadable)
        {
            return default;
        }

        var key = new CacheKey(hash, entry.UserId, read.Version, startedTimestamp);

        return entry.Version == read.Version ? (key, _Copy(entry.Principal)) : (key, null);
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

    /// <summary>
    /// Caches a copy of <paramref name="principal"/> under the version <paramref name="key"/> read for
    /// <paramref name="userId"/> before the full check, or under no version when it read none for that user.
    /// </summary>
    public void Set(
        string scheme,
        CacheKey key,
        string userId,
        ClaimsPrincipal principal,
        ICredentialCacheOptions options
    )
    {
        // A version read for the credential's previous owner says nothing about this user.
        var version = string.Equals(key.UserId, userId, StringComparison.Ordinal) ? key.Version : null;

        // Store a copy: the caller hands the original to its request, which may add claims to it.
        var duration = options.CredentialCacheDuration!.Value;
        var entry = new Entry(userId, version, _Copy(principal), key.StartedTimestamp, duration);

        _GetOrCreate(scheme, options)
            .Set(key.Hash, entry, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(duration));
    }

    public void Dispose()
    {
        foreach (var cache in _schemes.Values)
        {
            cache.Dispose();
        }
    }

    private MemoryCache _GetOrCreate(string scheme, ICredentialCacheOptions options)
    {
        if (_schemes.TryGetValue(scheme, out var cache))
        {
            return cache;
        }

        // GetOrAdd may run its factory twice and leave the losing MemoryCache undisposed.
        lock (_createLock)
        {
            if (!_schemes.TryGetValue(scheme, out cache))
            {
                cache = new MemoryCache(
                    new MemoryCacheOptions
                    {
                        Name = CacheNamePrefix + scheme,
                        SizeLimit = options.CredentialCacheMaxEntries,
                        Clock = _clock,
                        TrackStatistics = true,
                    },
                    loggerFactory: null,
                    meterFactory
                );
                _schemes[scheme] = cache;
            }
        }

        return cache;
    }

    // ClaimsPrincipal.Clone() shares the identities, so a claim one request adds would reach every later hit; clone each
    // identity (and with it each claim) instead.
    private static ClaimsPrincipal _Copy(ClaimsPrincipal principal)
    {
        return new ClaimsPrincipal(principal.Identities.Select(static identity => identity.Clone()));
    }

    /// <summary>
    /// A credential's hash, the user and version its lookup read when it had a user to read for, and when the lookup
    /// started.
    /// </summary>
    public readonly record struct CacheKey(string Hash, string? UserId, Guid? Version, long StartedTimestamp);

    private sealed record Entry(
        string UserId,
        Guid? Version,
        ClaimsPrincipal Principal,
        long FilledTimestamp,
        TimeSpan Duration
    );

    private sealed class TimeProviderClock(TimeProvider timeProvider) : ISystemClock
    {
        public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    }
}
