// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// Decides whether this node runs an expired-upload cleanup pass, so a multi-node deployment sweeps the shared store
/// once per interval instead of once per node.
/// </summary>
/// <remarks>
/// Internal because only <c>Headless.Tus.DistributedLocks</c> supplies one (through
/// <c>UseDistributedLocks</c>); with no gate registered every node runs every pass.
/// </remarks>
internal interface ITusExpiredUploadsCleanupGate
{
    /// <summary>
    /// Claims the next cleanup pass without waiting. On a TTL-backed lock backend, the claim stays held for
    /// <paramref name="holdFor"/> after the pass ends so other nodes skip their ticks inside that window; on a
    /// connection-scoped backend without TTL, the returned handle holds the lock for the pass and releases it on
    /// disposal.
    /// </summary>
    /// <returns>
    /// A handle to dispose when the pass ends if this node should run the pass; <see langword="null"/> to skip it.
    /// </returns>
    Task<IAsyncDisposable?> TryClaimPassAsync(TimeSpan holdFor, CancellationToken cancellationToken);
}
