// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using MsgHeaders = Headless.Messaging.Headers;

namespace Headless.Messaging.Testing.Internal;

/// <summary>
/// Records one Consumed or Faulted observation per message of each batch a batch consumer handles, so a test waits on a
/// batch consumer's messages the way it waits on a single-message consumer's.
/// </summary>
/// <param name="inner">The pipeline being recorded.</param>
/// <param name="store">The observation store.</param>
/// <param name="awaitPublishedRecord">
/// Whether a recorded transport feeds this pipeline. When it does, each batch first waits for its messages' Published
/// records, so no message is observed Consumed before Published.
/// </param>
/// <param name="publishedRecordTimeout">
/// Upper bound for that wait, <see cref="MessagingTestHarness.DefaultTimeout"/> when omitted; the batch runs regardless
/// once it elapses.
/// </param>
/// <remarks>
/// A message the handler failed records Faulted with the exception it was failed with, and a handler that throws records
/// every message of the batch Faulted with what it threw; every other message records Consumed. Each attempt records,
/// as a single-message attempt does, so a batch retried after a failure records again.
/// </remarks>
internal sealed class RecordingConsumeBatchMiddlewarePipeline(
    IConsumeBatchMiddlewarePipeline inner,
    MessageObservationStore store,
    bool awaitPublishedRecord = false,
    TimeSpan? publishedRecordTimeout = null
) : IConsumeBatchMiddlewarePipeline
{
    private readonly TimeSpan _publishedRecordTimeout = publishedRecordTimeout ?? MessagingTestHarness.DefaultTimeout;

    public async Task ExecuteAsync(ConsumeBatchExecution execution, CancellationToken cancellationToken)
    {
        var generation = store.Generation;

        // A message the transport handed over before a reset cleared its round belongs to no current test: it still runs,
        // but its Published record is gone, so it is neither awaited nor recorded.
        var recorded = new List<int>(execution.Rows.Count);
        for (var i = 0; i < execution.Rows.Count; i++)
        {
            if (!RecordingHeaders.IsFromClearedRound(execution.Rows[i].Origin.Headers, generation))
            {
                recorded.Add(i);
            }
        }

        if (awaitPublishedRecord && recorded.Count > 0)
        {
            await _WaitForPublishedRecordsAsync(execution, recorded, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await inner.ExecuteAsync(execution, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _RecordUnlessCleared(execution, recorded, generation, thrown: ex);
            throw;
        }

        _RecordUnlessCleared(execution, recorded, generation, thrown: null);
    }

    /// <summary>
    /// Waits for every message's Published record at once, skipping the ones already recorded: a batch that runs again
    /// after a failure would otherwise wait out the whole budget for records that arrived before its first attempt.
    /// </summary>
    private async Task _WaitForPublishedRecordsAsync(
        ConsumeBatchExecution execution,
        List<int> recorded,
        CancellationToken cancellationToken
    )
    {
        var published = store.Published.Select(static message => message.MessageId).ToHashSet(StringComparer.Ordinal);
        var waits = new List<Task>(recorded.Count);
        foreach (var index in recorded)
        {
            if (
                execution.Rows[index].Origin.Headers.TryGetValue(MsgHeaders.MessageId, out var messageId)
                && !string.IsNullOrEmpty(messageId)
                && !published.Contains(messageId)
            )
            {
                waits.Add(store.WaitForPublishedRecordAsync(messageId, _publishedRecordTimeout, cancellationToken));
            }
        }

        await Task.WhenAll(waits).ConfigureAwait(false);
    }

    // A reset that lands while the handler runs moves the batch into a cleared round as well.
    private void _RecordUnlessCleared(
        ConsumeBatchExecution execution,
        List<int> recorded,
        long generation,
        Exception? thrown
    )
    {
        if (store.Generation != generation)
        {
            return;
        }

        var failures = execution.Failures;
        var members = execution.Batch.Messages;
        foreach (var index in recorded)
        {
            var member = members[index];
            var exception = thrown ?? (failures.TryGetValue(member, out var failed) ? failed : null);
            var row = execution.Rows[index];
            var instance = member.Message ?? row.Origin.Value ?? row.Origin;

            store.Record(
                RecordedMessage.FromHeaders(
                    row.Origin.Headers,
                    instance,
                    execution.Descriptor.MessageType ?? execution.Batch.MessageType,
                    store.GetUtcNow(),
                    row.Lane,
                    exception
                ),
                exception is null ? MessageObservationType.Consumed : MessageObservationType.Faulted
            );
        }
    }
}
