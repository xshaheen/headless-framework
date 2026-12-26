// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Coordination;

/// <summary>
/// Messaging reclaim sink for the shared dead-owner recovery bridge. Accelerates
/// retry visibility for the outbox (published) and inbox (received) rows still leased by a dead node
/// identity by revoking their active row lease, which also fences the dead holder's generation out of any later
/// state write; the conditional, holder-scoped storage UPDATE keeps a repeated reclaim idempotent.
/// </summary>
internal sealed class MessagingDeadOwnerReclaimer(
    IDataStorage storage,
    IOptions<MessagingOptions> options,
    ILogger<MessagingDeadOwnerReclaimer> logger,
    MessagingOutboxes? outboxes = null
) : IDeadOwnerReclaimer
{
    /// <summary>The configured reconcile cadence; the bridge derives the default and clamps it.</summary>
    public TimeSpan? ReconcileInterval => options.Value.DeadNodeReconcileInterval;

    public Task ReclaimAsync(IReadOnlyCollection<string> owners, CancellationToken cancellationToken)
    {
        // A reclaim racing host shutdown must complete to avoid a half-reclaim, so the bridge hands us
        // CancellationToken.None and we deliberately do not re-thread the incoming token into the writes.
        // The tables are reclaimed at the same time, because a store waits for a row another transaction has locked:
        // neither such a row nor an unreachable outbox database holds back the other tables. The failures propagate to
        // the bridge once every table is done; it logs them and re-queues the batch for the next reconcile tick, and
        // the idempotent UPDATE makes repeating the tables that succeeded safe.
        return Task.WhenAll([
                _ReclaimPublishedAsync(storage, "Published", owners),
                _ReclaimReceivedAsync(owners),
                .. (outboxes?.Secondaries ?? []).Select(outbox =>
                    _ReclaimPublishedAsync(outbox.Storage, $"Published ({outbox.Name})", owners)
                ),
            ])
            .WithAggregatedExceptions();
    }

    private async Task _ReclaimPublishedAsync(IDataStorage target, string kind, IReadOnlyCollection<string> owners)
    {
        var publishedReclaimed = await target
            .ReclaimDeadPublishedOwnersAsync(owners, CancellationToken.None)
            .ConfigureAwait(false);

        if (publishedReclaimed > 0 && logger.IsEnabled(LogLevel.Information))
        {
            logger.MessagingDeadOwnerRowsReclaimed(kind, publishedReclaimed);
        }
    }

    private async Task _ReclaimReceivedAsync(IReadOnlyCollection<string> owners)
    {
        var receivedReclaimed = await storage
            .ReclaimDeadReceivedOwnersAsync(owners, CancellationToken.None)
            .ConfigureAwait(false);

        if (receivedReclaimed > 0 && logger.IsEnabled(LogLevel.Information))
        {
            logger.MessagingDeadOwnerRowsReclaimed("Received", receivedReclaimed);
        }
    }
}
