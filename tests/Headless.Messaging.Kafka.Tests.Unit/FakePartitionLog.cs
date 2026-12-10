// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Confluent.Kafka;

namespace Tests;

/// <summary>
/// A consumer over fixed records that keeps a fetch position per partition the way librdkafka does: <c>Seek</c> moves
/// it, <c>Pause</c> stops a partition from returning records until <c>Resume</c>, and a partition with nothing left to
/// return reports an empty poll. Records are handed out in offset order per partition.
/// </summary>
internal sealed class FakePartitionLog
{
    private readonly Lock _lock = new();
    private readonly Dictionary<TopicPartition, List<ConsumeResult<string, byte[]>>> _records = [];
    private readonly Dictionary<TopicPartition, int> _positions = [];
    private readonly HashSet<TopicPartition> _paused = [];

    public FakePartitionLog(params ConsumeResult<string, byte[]>[] records)
    {
        foreach (var record in records)
        {
            if (!_records.TryGetValue(record.TopicPartition, out var partitionRecords))
            {
                partitionRecords = [];
                _records.Add(record.TopicPartition, partitionRecords);
                _positions.Add(record.TopicPartition, 0);
            }

            partitionRecords.Add(record);
        }

        Consumer = Substitute.For<IConsumer<string, byte[]>>();
        Consumer.Assignment.Returns(_ => [.. _records.Keys]);
        Consumer.Consume(default(TimeSpan)).ReturnsForAnyArgs(_ => _Next()!);
        Consumer
            .WhenForAnyArgs(consumer => consumer.Seek(default!))
            .Do(call => _Seek(call.Arg<TopicPartitionOffset>()));
        Consumer
            .WhenForAnyArgs(consumer => consumer.Pause(default!))
            .Do(call => _SetPaused(call.Arg<IEnumerable<TopicPartition>>(), paused: true));
        Consumer
            .WhenForAnyArgs(consumer => consumer.Resume(default!))
            .Do(call => _SetPaused(call.Arg<IEnumerable<TopicPartition>>(), paused: false));
        Consumer
            .WhenForAnyArgs(consumer => consumer.StoreOffset(default(TopicPartitionOffset)!))
            .Do(call => _Stored(call.Arg<TopicPartitionOffset>()));
    }

    public IConsumer<string, byte[]> Consumer { get; }

    /// <summary>Every offset stored, in order.</summary>
    public ConcurrentQueue<long> StoredOffsets { get; } = new();

    /// <summary>Completes when a store reaches <paramref name="offset"/>.</summary>
    public Task StoredAsync(long offset) => _StoreSignal(offset).Task;

    /// <summary>Completes on the next <c>Pause</c> of <paramref name="partition"/>.</summary>
    public Task NextPauseAsync(TopicPartition partition)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _pauseWaiters.Add((partition, signal));
        }

        return signal.Task;
    }

    /// <summary>Completes once <paramref name="polls"/> more polls have been served, empty ones included.</summary>
    public Task PolledAsync(int polls = 2)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _pollWaiters.Add((polls, signal));
        }

        return signal.Task;
    }

    /// <summary>Whether <paramref name="partition"/> is paused now.</summary>
    public bool IsPaused(TopicPartition partition)
    {
        lock (_lock)
        {
            return _paused.Contains(partition);
        }
    }

    /// <summary>
    /// Returns <paramref name="record"/> from the next poll whatever the partition's position or pause, as librdkafka
    /// can for a record it fetched before a pause or seek took effect. <paramref name="whileServing"/> runs on the poll
    /// thread after the record left the fetch queue and before <c>Consume</c> returns it, as a seek from another thread
    /// can.
    /// </summary>
    public void ServeStale(ConsumeResult<string, byte[]> record, Action? whileServing = null)
    {
        lock (_lock)
        {
            _stale.Enqueue((record, whileServing));
        }
    }

    /// <summary>
    /// Removes the record at <paramref name="offset"/>, as compaction or retention can remove a record after the consumer
    /// read it. The partition's fetch position stays on the record it would return next.
    /// </summary>
    public void Remove(TopicPartition partition, long offset)
    {
        lock (_lock)
        {
            var records = _records[partition];
            var index = records.FindIndex(record => record.Offset == offset);
            records.RemoveAt(index);

            if (_positions[partition] > index)
            {
                _positions[partition]--;
            }
        }
    }

    /// <summary>Makes the next <c>Seek</c> throw without moving the fetch position, as a failed librdkafka seek does.</summary>
    public void FailNextSeek()
    {
        lock (_lock)
        {
            _failNextSeek = true;
        }
    }

    /// <summary>Unpauses <paramref name="partition"/>, as librdkafka does for a partition it assigns again.</summary>
    public void Reassign(TopicPartition partition) => _SetPaused([partition], paused: false);

    private readonly List<(TopicPartition Partition, TaskCompletionSource Signal)> _pauseWaiters = [];
    private readonly List<(int Remaining, TaskCompletionSource Signal)> _pollWaiters = [];
    private readonly Queue<(ConsumeResult<string, byte[]> Record, Action? WhileServing)> _stale = new();
    private bool _failNextSeek;
    private readonly ConcurrentDictionary<long, TaskCompletionSource> _storeSignals = new();

    private ConsumeResult<string, byte[]>? _Next()
    {
        (ConsumeResult<string, byte[]> Record, Action? WhileServing) stale;

        lock (_lock)
        {
            for (var i = _pollWaiters.Count - 1; i >= 0; i--)
            {
                var (remaining, signal) = _pollWaiters[i];
                if (remaining <= 1)
                {
                    signal.TrySetResult();
                    _pollWaiters.RemoveAt(i);
                }
                else
                {
                    _pollWaiters[i] = (remaining - 1, signal);
                }
            }

            if (!_stale.TryDequeue(out stale))
            {
                foreach (var (partition, records) in _records)
                {
                    var position = _positions[partition];
                    if (!_paused.Contains(partition) && position < records.Count)
                    {
                        _positions[partition] = position + 1;
                        return records[position];
                    }
                }

                // A real consumer blocks for the poll timeout when nothing is fetchable; yielding keeps an idle loop
                // from starving the threads the test's own continuations run on.
                Thread.Yield();
                return null;
            }
        }

        // Outside the lock, so the action can seek or pause this log as another thread would.
        stale.WhileServing?.Invoke();
        return stale.Record;
    }

    private void _Seek(TopicPartitionOffset target)
    {
        lock (_lock)
        {
            if (_failNextSeek)
            {
                _failNextSeek = false;

                throw new KafkaException(ErrorCode.Local_State);
            }

            // Like a real log, a seek to an offset that no longer exists lands on the next record after it.
            var records = _records[target.TopicPartition];
            var position = records.FindIndex(record => record.Offset >= target.Offset);
            _positions[target.TopicPartition] = position < 0 ? records.Count : position;
        }
    }

    private void _SetPaused(IEnumerable<TopicPartition> partitions, bool paused)
    {
        List<TaskCompletionSource> signals = [];
        lock (_lock)
        {
            foreach (var partition in partitions)
            {
                if (!paused)
                {
                    _paused.Remove(partition);
                    continue;
                }

                _paused.Add(partition);
                signals.AddRange(_pauseWaiters.Where(w => w.Partition == partition).Select(w => w.Signal));
                _pauseWaiters.RemoveAll(w => w.Partition == partition);
            }
        }

        foreach (var signal in signals)
        {
            signal.TrySetResult();
        }
    }

    private void _Stored(TopicPartitionOffset offset)
    {
        StoredOffsets.Enqueue(offset.Offset.Value);
        _StoreSignal(offset.Offset.Value).TrySetResult();
    }

    private TaskCompletionSource _StoreSignal(long offset) =>
        _storeSignals.GetOrAdd(
            offset,
            static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
}
