// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Headless.RateLimiting;

/// <summary>Shares the built-in limiter's single-tier cache and subject identity with custom quotas.</summary>
/// <remarks>
/// Resolve this singleton for custom counters. The application owns their atomic updates, expiry and failure policy.
/// Implementations must keep the cache, prefix and fingerprinter stable. New members will have defaults.
/// </remarks>
[PublicAPI]
public interface IAttemptLimiterStore
{
    /// <summary>The selected cache. Its lifetime belongs to the host.</summary>
    ICache Cache { get; }

    /// <summary>The configured prefix, before the version and purpose.</summary>
    string KeyPrefix { get; }

    /// <summary>The same purpose-scoped HMAC used by the built-in limiter.</summary>
    AttemptSubjectFingerprinter Fingerprinter { get; }

    /// <summary>Builds a key for custom state in a namespace separate from built-in counters.</summary>
    /// <param name="purpose">A non-personal name for the custom flow.</param>
    /// <param name="subject">The normalized identifier to fingerprint.</param>
    /// <exception cref="ArgumentException">The purpose or subject is null or empty.</exception>
    string GetKey(string purpose, string subject);
}

internal sealed class AttemptLimiterStore(ICache cache, string keyPrefix, AttemptSubjectFingerprinter fingerprinter)
    : IAttemptLimiterStore
{
    public ICache Cache { get; } = cache;
    public string KeyPrefix { get; } = keyPrefix;
    public AttemptSubjectFingerprinter Fingerprinter { get; } = fingerprinter;

    public string GetKey(string purpose, string subject) =>
        $"{KeyPrefix}:custom:{AttemptSubjectFingerprinter.KeyVersion}:{purpose}:{Fingerprinter.Compute(purpose, subject)}";
}
