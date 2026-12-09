// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Processor;

/// <summary>Runs one closed batch of a batch consumer, from leasing its rows to settling each of them.</summary>
/// <remarks>
/// <para>
/// The batcher calls it on a thread of its own, never on a transport callback's thread, with at most the consumer's
/// concurrency of batches in flight. Once called, the executor owns every row of the batch: the lease, the handler call,
/// the outcome each row is settled with, the circuit report, and the release of each row's half-open probe epoch.
/// </para>
/// <para>
/// The token fires when the host's shutdown deadline passes. An executor that sees it before it leased the rows throws
/// <see cref="OperationCanceledException"/> without touching them; the batcher then puts every row back due at once and
/// releases its probe. The store refuses that put-back for any row the executor still holds a lease on, so throwing
/// after the lease was taken loses nothing either.
/// </para>
/// </remarks>
internal interface IConsumeBatchExecutor
{
    /// <summary>Runs <paramref name="batch"/> to the end of its attempt.</summary>
    /// <param name="batch">The closed batch.</param>
    /// <param name="cancellationToken">Fires when the host's shutdown deadline passes.</param>
    ValueTask ExecuteAsync(ClosedConsumeBatch batch, CancellationToken cancellationToken);
}
