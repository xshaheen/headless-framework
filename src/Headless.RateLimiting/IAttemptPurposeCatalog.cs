// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Options;

namespace Headless.RateLimiting;

/// <summary>
/// The purposes the application acquires with and the quota each one uses now, for an operator screen or a diagnostic
/// that lists them or reads a subject's counter with the right quota.
/// </summary>
/// <remarks>
/// <c>AddAttemptLimiter</c> registers one that serves <see cref="AttemptLimiterOptions.Purposes"/>. Register your own,
/// before or after that call, when a quota changes while the host runs (an operator setting, a feature flag): the
/// limiter counts a purpose under the quota each acquire passes, so a catalog that keeps the startup quota points a
/// reader at a counter the app no longer writes. <c>AddKeyedAttemptLimiter</c> registers one per limiter, under its key.
/// </remarks>
public interface IAttemptPurposeCatalog
{
    /// <summary>The purposes and their current quotas, keyed by purpose with ordinal comparison.</summary>
    /// <remarks>
    /// Readers call it on every request, so return a value that is already in memory; never read a store here.
    /// </remarks>
    IReadOnlyDictionary<string, AttemptQuota> GetPurposes();
}

/// <summary>Serves the purposes <see cref="AttemptLimiterOptions.Purposes"/> declares at startup.</summary>
internal sealed class OptionsAttemptPurposeCatalog(IOptions<AttemptLimiterOptions> options) : IAttemptPurposeCatalog
{
    private readonly IReadOnlyDictionary<string, AttemptQuota> _purposes = new Dictionary<string, AttemptQuota>(
        options.Value.Purposes,
        StringComparer.Ordinal
    );

    public IReadOnlyDictionary<string, AttemptQuota> GetPurposes() => _purposes;
}
