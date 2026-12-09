// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Retry;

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

    /// <summary>
    /// Runs a row of a batch consumer that the retry pickup claimed, as a batch of one. A retried row never goes back
    /// into the batcher: it runs alone, so a message that failed inside a batch is judged on its own.
    /// </summary>
    /// <param name="message">The claimed row, holding the pickup's lease.</param>
    /// <param name="descriptor">The row's batch consumer.</param>
    /// <param name="dispatchServices">The dispatch scope <c>OnTerminal</c> sees; the handler runs in a scope of its own.</param>
    /// <param name="executionState">Records whether a write ended the claim, so the pickup does not release it again.</param>
    /// <param name="cancellationToken">The dispatch token.</param>
    ValueTask ExecuteRetryAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        CancellationToken cancellationToken
    );
}
