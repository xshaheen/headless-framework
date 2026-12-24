// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;

namespace Headless.Messaging.Kafka;

/// <summary>
/// Counts how many times the transport itself failed each record a consumer has not settled yet, because Kafka keeps no
/// delivery count of its own. Only the records currently failing hold a count, so it stays as small as the set of
/// failing records. Not thread-safe: the consumer client guards it with its lock.
/// </summary>
internal sealed class KafkaDeliveryBudget
{
    private readonly Dictionary<TopicPartition, Dictionary<long, int>> _failures = [];

    /// <summary>Records one more failure of the record at <paramref name="offset"/> and returns its failures so far.</summary>
    public int RecordFailure(TopicPartition partition, long offset)
    {
        if (!_failures.TryGetValue(partition, out var offsets))
        {
            offsets = [];
            _failures.Add(partition, offsets);
        }

        var failures = offsets.GetValueOrDefault(offset) + 1;
        offsets[offset] = failures;

        return failures;
    }

    /// <summary>
    /// Forgets the record at <paramref name="offset"/> once it is settled. Only that offset: with handlers running
    /// concurrently, a record above can settle while a lower one is still failing.
    /// </summary>
    public void Forget(TopicPartition partition, long offset)
    {
        if (_failures.TryGetValue(partition, out var offsets) && offsets.Remove(offset) && offsets.Count == 0)
        {
            _failures.Remove(partition);
        }
    }

    /// <summary>Forgets every count of a partition this consumer was assigned again, or no longer owns.</summary>
    public void Reset(TopicPartition partition)
    {
        _failures.Remove(partition);
    }
}
