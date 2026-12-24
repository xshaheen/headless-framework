// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.RateLimiting;

namespace Tests;

/// <summary>A purpose catalog whose quotas a test changes while the host runs, as an operator setting would.</summary>
internal sealed class MutablePurposeCatalog : IAttemptPurposeCatalog
{
    private readonly Dictionary<string, AttemptQuota> _purposes = [with(StringComparer.Ordinal)];

    public AttemptQuota this[string purpose]
    {
        set => _purposes[purpose] = value;
    }

    public IReadOnlyDictionary<string, AttemptQuota> GetPurposes() => _purposes;
}
