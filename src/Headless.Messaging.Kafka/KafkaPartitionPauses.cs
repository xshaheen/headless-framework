// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;

namespace Headless.Messaging.Kafka;

/// <summary>
/// The partitions a consumer keeps paused for a reason of their own, beside the circuit's pause of every assigned
/// partition. A partition is resumed only once no reason holds it, so a circuit that closes never resumes a partition
/// still waiting to redeliver a failed record, and a wait that ends while the circuit is open leaves the partition paused.
/// Not thread-safe: the consumer client guards it with its lock.
/// </summary>
internal sealed class KafkaPartitionPauses(TimeProvider clock)
{
    private readonly Dictionary<TopicPartition, (long Since, TimeSpan Delay)> _redeliveryHolds = [];

    /// <summary>Holds <paramref name="partition"/> paused until <paramref name="delay"/> has passed.</summary>
    public void HoldForRedelivery(TopicPartition partition, TimeSpan delay)
    {
        _redeliveryHolds[partition] = (clock.GetTimestamp(), delay);
    }

    /// <summary>Whether a reason of its own keeps <paramref name="partition"/> paused.</summary>
    public bool IsHeld(TopicPartition partition) => _redeliveryHolds.ContainsKey(partition);

    /// <summary>Ends and returns every hold whose delay has passed.</summary>
    public List<TopicPartition> ReleaseDue()
    {
        if (_redeliveryHolds.Count == 0)
        {
            return [];
        }

        List<TopicPartition> due = [];
        foreach (var (partition, (since, delay)) in _redeliveryHolds)
        {
            if (clock.GetElapsedTime(since) >= delay)
            {
                due.Add(partition);
            }
        }

        foreach (var partition in due)
        {
            _redeliveryHolds.Remove(partition);
        }

        return due;
    }

    /// <summary>
    /// Returns the partitions of <paramref name="partitions"/> that no reason of their own holds; with no hold, the
    /// same sequence, so a circuit resume passes the consumer's assignment through unchanged.
    /// </summary>
    public IEnumerable<TopicPartition> Unheld(IEnumerable<TopicPartition> partitions) =>
        _redeliveryHolds.Count == 0 ? partitions : [.. partitions.Where(partition => !IsHeld(partition))];

    /// <summary>Drops the holds of a partition this consumer was assigned again, or no longer owns.</summary>
    public void Remove(TopicPartition partition)
    {
        _redeliveryHolds.Remove(partition);
    }
}
