// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;

namespace Headless.Messaging.Kafka;

/// <summary>
/// Every reason a consumer keeps partitions paused: an open circuit and a full set of handler slots pause the whole
/// assignment, and a record waiting out its redelivery delay pauses its own partition. A partition is resumed only once
/// no reason holds it, so a circuit that closes never resumes a partition still waiting to redeliver a failed record or
/// a consumer whose handlers are all busy, and a freed slot never resumes a partition while the circuit is open.
/// Not thread-safe: the consumer client guards it with its lock.
/// </summary>
internal sealed class KafkaPartitionPauses(TimeProvider clock)
{
    private readonly Dictionary<TopicPartition, (long Since, TimeSpan Delay)> _redeliveryHolds = [];

    /// <summary>Whether the consumer circuit is open.</summary>
    public bool IsCircuitOpen { get; private set; }

    /// <summary>Whether every handler slot was busy when a record arrived, and none has freed since.</summary>
    public bool IsBackpressured { get; private set; }

    /// <summary>Opens the circuit, and returns whether it was closed.</summary>
    public bool OpenCircuit()
    {
        var changed = !IsCircuitOpen;
        IsCircuitOpen = true;
        return changed;
    }

    /// <summary>Closes the circuit, and returns whether it was open.</summary>
    public bool CloseCircuit()
    {
        var changed = IsCircuitOpen;
        IsCircuitOpen = false;
        return changed;
    }

    /// <summary>Starts the backpressure pause, and returns whether it was not already in effect.</summary>
    public bool StartBackpressure()
    {
        var changed = !IsBackpressured;
        IsBackpressured = true;
        return changed;
    }

    /// <summary>Ends the backpressure pause, and returns whether it was in effect.</summary>
    public bool EndBackpressure()
    {
        var changed = IsBackpressured;
        IsBackpressured = false;
        return changed;
    }

    /// <summary>Holds <paramref name="partition"/> paused until <paramref name="delay"/> has passed.</summary>
    public void HoldForRedelivery(TopicPartition partition, TimeSpan delay)
    {
        _redeliveryHolds[partition] = (clock.GetTimestamp(), delay);
    }

    /// <summary>Whether a redelivery delay of its own keeps <paramref name="partition"/> paused.</summary>
    public bool IsHeld(TopicPartition partition) => _redeliveryHolds.ContainsKey(partition);

    /// <summary>Whether any reason keeps <paramref name="partition"/> paused.</summary>
    public bool IsPaused(TopicPartition partition) => IsCircuitOpen || IsBackpressured || IsHeld(partition);

    /// <summary>
    /// Ends every hold whose delay has passed, and returns those partitions when no reason that pauses the whole
    /// assignment remains; the reason that ends last resumes them.
    /// </summary>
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

        return PausesAssignment ? [] : due;
    }

    /// <summary>
    /// Returns the partitions of <paramref name="partitions"/> no reason keeps paused; none while a reason pauses the
    /// whole assignment, and the same sequence when nothing holds any partition.
    /// </summary>
    public IEnumerable<TopicPartition> Resumable(IEnumerable<TopicPartition> partitions)
    {
        if (PausesAssignment)
        {
            return [];
        }

        return _redeliveryHolds.Count == 0 ? partitions : [.. partitions.Where(partition => !IsHeld(partition))];
    }

    /// <summary>Drops the holds of a partition this consumer was assigned again, or no longer owns.</summary>
    public void Remove(TopicPartition partition)
    {
        _redeliveryHolds.Remove(partition);
    }

    private bool PausesAssignment => IsCircuitOpen || IsBackpressured;
}
