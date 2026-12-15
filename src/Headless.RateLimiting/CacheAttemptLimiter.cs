// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Checks;

namespace Headless.RateLimiting;

internal sealed class CacheAttemptLimiter(IAttemptLimiterStore store, TimeProvider timeProvider, IGuidGenerator guids)
    : IAttemptLimiter
{
    private readonly ICache _cache = store.Cache;

    public async ValueTask<AttemptResult> AcquireAsync(
        string purpose,
        string subject,
        AttemptQuota quota,
        CancellationToken cancellationToken = default
    )
    {
        var counter = _Locate(purpose, subject, quota);

        long count;

        try
        {
            if (quota.Lockout is { } lockout)
            {
                return await _ChargeRollingAsync(purpose, counter.Key, quota, lockout, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Fixed windows end when the key changes. The expiry only reclaims the previous bucket.
            count = await _cache
                .IncrementAsync(counter.Key, 1L, counter.RetryAfter, cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A missing response leaves the charge unknown, so it is rethrown as one typed, scrubbed exception.
        catch (Exception exception) when (_IsStoreFailure(exception, cancellationToken))
#pragma warning restore CA1031
        {
            throw new AttemptLimiterUnavailableException(purpose, exception);
        }

        return new AttemptResult(purpose, count, quota.Limit, counter.RetryAfter, resetToken: counter.Key);
    }

    public async ValueTask<AttemptSnapshot> PeekAsync(
        string purpose,
        string subject,
        AttemptQuota quota,
        CancellationToken cancellationToken = default
    )
    {
        var counter = _Locate(purpose, subject, quota);

        // A plain read: no increment and no write, so looking a subject up never spends its budget, never creates a
        // counter for an unseen subject, and never moves the counter's expiry.
        CacheValue<long> stored;

        try
        {
            if (quota.Lockout.HasValue)
            {
                var entry = await _cache.GetAsync<RollingAttempt>(counter.Key, cancellationToken).ConfigureAwait(false);
                var now = timeProvider.GetUtcNow();
                var active = entry.Value is { } state && state.EndsAt > now ? state : null;
                var end = active?.EndsAt ?? now.SafeAdd(quota.Window);

                return new AttemptSnapshot(
                    purpose,
                    counter.Fingerprint,
                    active?.Count ?? 0,
                    active?.LockedLimit ?? quota.Limit,
                    active?.StartedAt ?? now,
                    end,
                    end - now
                );
            }

            stored = await _cache.GetAsync<long>(counter.Key, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Any store failure leaves the count unknown; it is rethrown as one typed, scrubbed exception.
        catch (Exception exception) when (_IsStoreFailure(exception, cancellationToken))
#pragma warning restore CA1031
        {
            throw new AttemptLimiterUnavailableException(purpose, exception);
        }

        return new AttemptSnapshot(
            purpose,
            counter.Fingerprint,
            stored.HasValue ? Math.Max(0, stored.Value) : 0,
            quota.Limit,
            counter.WindowStartsAt,
            counter.WindowEndsAt,
            counter.RetryAfter
        );
    }

    public async ValueTask ResetAsync(AttemptResult attempt, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(attempt);

        // A fail-open attempt has no confirmed charge. In particular it cannot safely clear a late write.
        if (attempt.IsFailOpen)
        {
            return;
        }

        // A result without a token was built by hand (a test stub) or by another limiter; removing nothing would
        // report a reset that never happened.
        if (attempt.ResetToken is not { } cacheKey)
        {
            throw new ArgumentException("The attempt carries no reset token from this limiter.", nameof(attempt));
        }

        var rolling = attempt.RollingReset;
        await _RemoveAsync(attempt.Purpose, rolling?.Key ?? cacheKey, rolling?.State, cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask<bool> ResetAsync(
        string purpose,
        string subject,
        AttemptQuota quota,
        CancellationToken cancellationToken = default
    )
    {
        var counter = _Locate(purpose, subject, quota);

        return _RemoveAsync(purpose, counter.Key, expected: null, cancellationToken);
    }

    private async ValueTask<bool> _RemoveAsync(
        string purpose,
        string cacheKey,
        RollingAttempt? expected,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return expected is null
                ? await _cache.RemoveAsync(cacheKey, cancellationToken).ConfigureAwait(false)
                : await _cache.RemoveIfEqualAsync(cacheKey, expected, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A missing response leaves the removal unknown, so it is rethrown as one typed, scrubbed exception.
        catch (Exception exception) when (_IsStoreFailure(exception, cancellationToken))
#pragma warning restore CA1031
        {
            throw new AttemptLimiterUnavailableException(purpose, exception);
        }
    }

    private async ValueTask<AttemptResult> _ChargeRollingAsync(
        string purpose,
        string key,
        AttemptQuota quota,
        TimeSpan lockout,
        CancellationToken cancellationToken
    )
    {
        // A cache may also refuse a write (for example, an entry size limit). Never spin forever on a refusal.
        const int maxAttempts = 128;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stored = await _cache.GetAsync<RollingAttempt>(key, cancellationToken).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            var previous = stored.Value;
            var active = previous is not null && previous.EndsAt > now ? previous : null;
            var count = checked((active?.Count ?? 0) + 1);
            var lockedLimit = active?.LockedLimit;
            var endsAt = active?.EndsAt ?? now.SafeAdd(quota.Window);

            if (lockedLimit is null && count >= quota.Limit)
            {
                lockedLimit = quota.Limit;
                endsAt = now.SafeAdd(lockout);
            }

            var next = new RollingAttempt(
                active?.Generation ?? guids.Create(),
                count,
                active?.StartedAt ?? now,
                endsAt,
                lockedLimit
            );
            var remaining = endsAt - now;
            var written = previous is null
                ? await _cache.TryInsertAsync(key, next, remaining, cancellationToken).ConfigureAwait(false)
                : await _cache
                    .TryReplaceIfEqualAsync(key, previous, next, remaining, cancellationToken)
                    .ConfigureAwait(false);

            if (written)
            {
                // A token copied onto a hand-built result must never turn into an unconditional delete of the key.
                var token = string.Create(CultureInfo.InvariantCulture, $"{next.Generation:N}:{count}");
                return new AttemptResult(purpose, count, lockedLimit ?? quota.Limit, remaining, token)
                {
                    RollingReset = (key, next),
                };
            }
        }

        throw new InvalidOperationException("The cache repeatedly refused to update the rolling attempt budget.");
    }

    /// <summary>
    /// Finds the counter of the current window for a purpose, subject, and quota. Acquire, peek, and reset all go
    /// through here, so they can never disagree on which window or key a budget lives in.
    /// </summary>
    private CounterLocation _Locate(string purpose, string subject, AttemptQuota quota)
    {
        Argument.IsNotNullOrEmpty(purpose);
        Argument.IsNotNullOrEmpty(subject);
        Argument.IsNotNull(quota);

        var fingerprint = store.Fingerprinter.Compute(purpose, subject);
        var windowSeconds = (long)quota.Window.TotalSeconds;
        if (quota.Lockout.HasValue)
        {
            // Place the discriminator where a fixed key always has a numeric window id, even for colon-separated purposes.
            var key = string.Create(
                CultureInfo.InvariantCulture,
                $"{store.KeyPrefix}:{AttemptSubjectFingerprinter.KeyVersion}:{purpose}:{windowSeconds}:rolling:{fingerprint}"
            );
            return new CounterLocation(key, fingerprint, default, default, default);
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var windowId = now / windowSeconds;
        var windowStart = windowId * windowSeconds;
        var windowEnd = windowStart + windowSeconds;

        // The window length is in the key so a changed window starts fresh rather than reinterpreting a bucket
        // numbered for another length.
        var cacheKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{store.KeyPrefix}:{AttemptSubjectFingerprinter.KeyVersion}:{purpose}:{windowSeconds}:{windowId}:{fingerprint}"
        );

        return new CounterLocation(
            cacheKey,
            fingerprint,
            DateTimeOffset.FromUnixTimeSeconds(windowStart),
            DateTimeOffset.FromUnixTimeSeconds(windowEnd),
            TimeSpan.FromSeconds(Math.Max(1, windowEnd - now))
        );
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is the store failing rather than the caller cancelling: the caller's own
    /// cancellation must surface as cancellation, so the request is reported as aborted, not as a 503.
    /// </summary>
    private static bool _IsStoreFailure(Exception exception, CancellationToken cancellationToken)
    {
        return !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);
    }

    private readonly record struct CounterLocation(
        string Key,
        string Fingerprint,
        DateTimeOffset WindowStartsAt,
        DateTimeOffset WindowEndsAt,
        TimeSpan RetryAfter
    );
}

// Count fences later attempts in the same window. Generation also fences a reset and reinsert at the same instant.
internal sealed record RollingAttempt(
    Guid Generation,
    long Count,
    DateTimeOffset StartedAt,
    DateTimeOffset EndsAt,
    int? LockedLimit
);
