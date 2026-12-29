// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Headless.Messaging.Redis;

internal sealed class RedisStreamManager(
    IRedisConnectionPool connectionsPool,
    IOptions<RedisMessagingOptions> options,
    ILogger<RedisStreamManager> logger,
    TimeProvider? timeProvider = null,
    TimeProvider? trimClock = null
) : IRedisStreamManager
{
    // Checks and deletes in one atomic step: XGROUP DELCONSUMER discards the consumer's pending entries, so a
    // consumer that read between a separate check and the delete would lose what it read. RESP2 returns each
    // XINFO CONSUMERS row as a flat name/value list. pcall turns a missing stream or group into "nothing deleted".
    private const string _DeleteIdleConsumersScript = """
        local consumers = redis.pcall('XINFO', 'CONSUMERS', KEYS[1], ARGV[1])
        if type(consumers) ~= 'table' or consumers.err then
            return 0
        end
        local minIdle = tonumber(ARGV[2])
        local deleted = 0
        for _, consumer in ipairs(consumers) do
            local name, pending, idle
            for i = 1, #consumer, 2 do
                local field = consumer[i]
                if field == 'name' then
                    name = consumer[i + 1]
                elseif field == 'pending' then
                    pending = consumer[i + 1]
                elseif field == 'idle' then
                    idle = consumer[i + 1]
                end
            end
            if name and pending == 0 and idle and idle >= minIdle then
                redis.call('XGROUP', 'DELCONSUMER', KEYS[1], ARGV[1], name)
                deleted = deleted + 1
            end
        end
        return deleted
        """;

    // Compare and act in one step: a separate GET would let the key expire and pass to another client between the
    // check and the PEXPIRE or DEL, which would then extend or delete that client's lease.
    private const string _RenewConsumerNameLeaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            return redis.call('PEXPIRE', KEYS[1], ARGV[2])
        end
        return 0
        """;

    private const string _ReleaseConsumerNameLeaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            return redis.call('DEL', KEYS[1])
        end
        return 0
        """;

    // Whether each published-to stream has a consumer group. A stream with one keeps it while the host runs (only the
    // deploy step deletes a group), so that answer is cached for good; a stream without one is checked again later.
    private readonly ConcurrentDictionary<string, StreamGroupCheck> _streamGroups = new(StringComparer.Ordinal);

    private readonly RedisMessagingOptions _options = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // Redis generates stream entry IDs from the server's real UTC wall clock, so XADD MINID trimming must use real UTC
    // time rather than a test or backoff clock that can be frozen or shifted ahead of Redis.
    private readonly TimeProvider _trimClock = trimClock ?? TimeProvider.System;
    private IConnectionMultiplexer? _redis;

    public async Task CreateStreamWithConsumerGroupAsync(
        string stream,
        string consumerGroup,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);

        //The object returned from GetDatabase is a cheap pass - thru object, and does not need to be stored
        var database = _redis!.GetDatabase();

        await _WaitOrObserveAsync(database.EnsureConsumerGroupAsync(stream, consumerGroup), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task PublishAsync(
        string stream,
        NameValueEntry[] message,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);
        var redis = _redis!;

        //The object returned from GetDatabase is a cheap pass - thru object, and does not need to be stored
        var database = redis.GetDatabase();
        var maxAge = await _HasConsumerGroupAsync(database, stream, cancellationToken).ConfigureAwait(false)
            ? _options.StreamMaxAge
            : _options.EveryInstanceStreamMaxAge;

        // The Redis client takes no token, so a server that does not answer would hold the publish past its timeout. An
        // XADD this wait gives up on can still land: delivery is at-least-once.
        await _WaitOrObserveAsync(
                database.StreamAddAsync(stream, message, _CreateAddOptions(maxAge)),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (_options.WakeConsumersOnPublish)
        {
            _AnnounceEntry(redis, stream);
        }
    }

    // Sent only after the XADD has completed, so a consumer it wakes always finds the entry. Fire-and-forget: a lost
    // wake-up only delays the entry to the consumers' next poll, so it must neither fail nor slow the publish.
    private void _AnnounceEntry(IConnectionMultiplexer redis, string stream)
    {
        try
        {
            _ = redis
                .GetSubscriber()
                .PublishAsync(
                    RedisChannel.Literal(RedisPhysicalAddress.WakeChannel(stream)),
                    RedisValue.EmptyString,
                    CommandFlags.FireAndForget
                );
        }
        catch (Exception ex)
        {
            logger.LogWakePublishFailed(ex, stream);
        }
    }

    public IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsLatestMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        CancellationToken token
    ) =>
        PollStreamsLatestMessagesAsync(
            streams,
            consumerGroup,
            consumerName,
            pollDelay,
            onRead,
            waitIfPaused: null,
            token
        );

    public async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsLatestMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        Func<CancellationToken, ValueTask>? waitIfPaused,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        // Subscription set is fixed for the consumer's lifetime, so materialize positions once
        // instead of rebuilding the StreamPosition[] on every poll iteration.
        var positions = streams.Select(stream => new StreamPosition(stream, StreamPosition.NewMessages)).ToArray();

        var errorDelay = pollDelay;
        await using var wake = _CreateWake(streams);

        while (true)
        {
            if (waitIfPaused is not null)
            {
                await waitIfPaused(token).ConfigureAwait(false);
            }

            await wake.EnsureSubscribedAsync(token).ConfigureAwait(false);
            var readStartedAt = _timeProvider.GetTimestamp();

            var (failure, streamsRead) = await _TryReadConsumerGroupAsync(consumerGroup, consumerName, positions, token)
                .ConfigureAwait(false);
            _ReportRead(onRead, failure, token);

            // Materialized once: it is yielded and then inspected for a full batch.
            var result = streamsRead.ToArray();

            yield return result;

            if (failure is null)
            {
                errorDelay = pollDelay;

                // A full batch means a backlog: read on at once instead of waiting a poll interval per batch.
                if (!_HasFullBatch(result))
                {
                    await wake.WaitAsync(pollDelay, readStartedAt, token).ConfigureAwait(false);
                }
            }
            else
            {
                // During a Redis outage back off instead of re-hammering at the fixed poll cadence.
                errorDelay = _NextBackoff(errorDelay);
                await _timeProvider.Delay(errorDelay, token).ConfigureAwait(false);
            }
        }

        // ReSharper disable once IteratorNeverReturns
    }

    public async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsPendingMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        // XREADGROUP only returns pending entries after the supplied id. Advance independently for each stream so a
        // delivery left unacknowledged does not keep the startup pass from reaching newer entries.
        var positions = streams.Select(stream => new StreamPosition(stream, StreamPosition.Beginning)).ToArray();
        var positionIndexes = positions
            .Select(static (position, index) => (position.Key, Index: index))
            .ToDictionary(static item => item.Key, static item => item.Index);

        var errorDelay = pollDelay;

        while (true)
        {
            token.ThrowIfCancellationRequested();

            var (failure, streamsRead) = await _TryReadConsumerGroupAsync(consumerGroup, consumerName, positions, token)
                .ConfigureAwait(false);
            _ReportRead(onRead, failure, token);

            // Materialize the lazy SelectMany result once: it is both yielded to the consumer and
            // re-inspected by the All() check below, so leaving it deferred would flatten it twice.
            var read = streamsRead.ToArray();

            // A restart re-reads entries this consumer already received, so one at its budget is given up on here
            // rather than handed out once more.
            yield return await _SeparateExhaustedAsync(read, consumerGroup, consumerName, token).ConfigureAwait(false);

            foreach (var stream in read)
            {
                var lastValid = Array.FindLast(stream.Entries, static entry => !entry.IsNull && !entry.Id.IsNull);
                if (!lastValid.IsNull)
                {
                    positions[positionIndexes[stream.Key]] = new StreamPosition(stream.Key, lastValid.Id);
                }
            }

            if (failure is not null)
            {
                // Do not treat an empty or partial failed read as the end of the pending backlog: back off and retry
                // so startup recovery drains this consumer's own pending entries before reading new ones.
                errorDelay = _NextBackoff(errorDelay);
                await _timeProvider.Delay(errorDelay, token).ConfigureAwait(false);
                continue;
            }

            errorDelay = pollDelay;

            // A short batch on every stream means the startup scan has reached the end of its pending entries. The
            // read as returned decides, so exhausted entries neither end the scan early nor stall its position.
            if (read.All(s => s.Entries.Length < _options.StreamEntriesCount))
            {
                break;
            }

            await _timeProvider.Delay(pollDelay, token).ConfigureAwait(false);
        }
    }

    public IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsStalePendingMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan claimMinIdleTime,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        CancellationToken token
    ) =>
        PollStreamsStalePendingMessagesAsync(
            streams,
            consumerGroup,
            consumerName,
            claimMinIdleTime,
            pollDelay,
            onRead,
            waitIfPaused: null,
            token
        );

    public async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsStalePendingMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan claimMinIdleTime,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        Func<CancellationToken, ValueTask>? waitIfPaused,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        var positions = streams.Select(stream => new StreamPosition(stream, StreamPosition.Beginning)).ToArray();
        var nextStartIds = streams.ToDictionary(stream => (RedisKey)stream, _ => StreamPosition.Beginning);
        var errorDelay = pollDelay;

        // The sweep runs on the first pass and then once per claim interval: dead consumers only need to go
        // eventually, and the script reads every consumer of the group.
        long? lastSweep = null;

        while (true)
        {
            if (waitIfPaused is not null)
            {
                await waitIfPaused(token).ConfigureAwait(false);
            }

            if (
                _options.IdleConsumerDeleteAfter > TimeSpan.Zero
                && (lastSweep is null || _timeProvider.GetElapsedTime(lastSweep.Value) >= claimMinIdleTime)
            )
            {
                lastSweep = _timeProvider.GetTimestamp();
                await _TryDeleteIdleConsumersAsync(streams, consumerGroup, token).ConfigureAwait(false);
            }

            var (failure, result) = await _TryAutoClaimStalePendingAsync(
                    consumerGroup,
                    consumerName,
                    positions,
                    nextStartIds,
                    claimMinIdleTime,
                    _options.StreamEntriesCount,
                    token
                )
                .ConfigureAwait(false);
            _ReportRead(onRead, failure, token);

            yield return result;

            if (failure is null)
            {
                errorDelay = pollDelay;

                // A full batch of stale entries, such as a crashed consumer's backlog, is claimed on at once.
                if (!_HasFullBatch(result))
                {
                    await _timeProvider.Delay(pollDelay, token).ConfigureAwait(false);
                }
            }
            else
            {
                errorDelay = _NextBackoff(errorDelay);
                await _timeProvider.Delay(errorDelay, token).ConfigureAwait(false);
            }
        }

        // ReSharper disable once IteratorNeverReturns
    }

    public async Task<StreamPosition[]> GetStreamTailPositionsAsync(
        string[] streams,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);

        var database = _redis!.GetDatabase();
        var positions = new StreamPosition[streams.Length];

        for (var i = 0; i < streams.Length; i++)
        {
            // XREVRANGE COUNT 1 answers an absent stream with no entries instead of an error, unlike XINFO STREAM.
            var newest = await _WaitOrObserveAsync(
                    database.StreamRangeAsync(streams[i], count: 1, messageOrder: Order.Descending),
                    cancellationToken
                )
                .ConfigureAwait(false);

            // "0-0" reads an absent stream from its first entry, and every entry it gets is newer than this call.
            positions[i] = new StreamPosition(streams[i], newest.Length > 0 ? newest[0].Id : StreamPosition.Beginning);
        }

        return positions;
    }

    public IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsFromAsync(
        StreamPosition[] startPositions,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        CancellationToken token
    ) => PollStreamsFromAsync(startPositions, pollDelay, onRead, waitIfPaused: null, token);

    public async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsFromAsync(
        StreamPosition[] startPositions,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        Func<CancellationToken, ValueTask>? waitIfPaused,
        [EnumeratorCancellation] CancellationToken token
    )
    {
        // StackExchange.Redis never sends blocking commands, which would stall its shared multiplexer, so XREAD
        // polls at the same cadence as the consumer-group reads, woken early by publishes. Resuming from the last id
        // read keeps a reconnect gap-free for as long as the stream retains the entries.
        var positions = startPositions.ToArray();
        var errorDelay = pollDelay;
        await using var wake = _CreateWake(positions.Select(position => position.Key.ToString()));

        while (true)
        {
            if (waitIfPaused is not null)
            {
                await waitIfPaused(token).ConfigureAwait(false);
            }

            await wake.EnsureSubscribedAsync(token).ConfigureAwait(false);
            var readStartedAt = _timeProvider.GetTimestamp();

            var (failure, result) = await _TryReadAsync(positions, token).ConfigureAwait(false);
            _ReportRead(onRead, failure, token);

            yield return result;

            if (failure is not null)
            {
                errorDelay = _NextBackoff(errorDelay);
                await _timeProvider.Delay(errorDelay, token).ConfigureAwait(false);
                continue;
            }

            errorDelay = pollDelay;

            // A full batch means a backlog: read on at once instead of waiting a poll interval per batch.
            if (!_HasFullBatch(result))
            {
                await wake.WaitAsync(pollDelay, readStartedAt, token).ConfigureAwait(false);
            }
        }

        // ReSharper disable once IteratorNeverReturns
    }

    public async Task Ack(
        string stream,
        string consumerGroup,
        string messageId,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);

        await _WaitOrObserveAsync(
                _redis!.GetDatabase().StreamAcknowledgeAsync(stream, consumerGroup, messageId),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // A read that a canceled token ended says nothing about the server, so the caller is told only of real outcomes.
    private static void _ReportRead(Action<Exception?>? onRead, Exception? failure, CancellationToken token)
    {
        if (!token.IsCancellationRequested)
        {
            onRead?.Invoke(failure);
        }
    }

    private async Task<(Exception? Failure, IEnumerable<RedisStreamMessages> Streams)> _TryReadConsumerGroupAsync(
        string consumerGroup,
        string consumerName,
        StreamPosition[] positions,
        CancellationToken token
    )
    {
        try
        {
            token.ThrowIfCancellationRequested();

            await _ConnectAsync(token).ConfigureAwait(false);

            var database = _redis!.GetDatabase();

            // A multi-key XREADGROUP must stay within one hash slot on a cluster. Each slot runs in isolation so a
            // failure on one shard does not discard entries already delivered into the PEL from healthy shards.
            var reads = positions
                .GroupBy(s => _redis.GetHashSlot(s.Key))
                .Select(async group =>
                {
                    var slotPositions = group.ToArray();
                    try
                    {
                        var set = await _WaitOrObserveAsync(
                                database.StreamReadGroupAsync(
                                    slotPositions,
                                    consumerGroup,
                                    consumerName,
                                    _options.StreamEntriesCount,
                                    noAck: false
                                ),
                                token
                            )
                            .ConfigureAwait(false);
                        return (Failure: (Exception?)null, Streams: set);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (RedisServerException ex) when (ex.IsNoGroup())
                    {
                        // The deployment never provisioned the group, or something deleted it while the host ran. The
                        // host does not create it: the read ends instead of retrying, which fails the subscription and
                        // holds readiness.
                        throw RedisStreamManagerExtensions.MissingConsumerGroup(
                            consumerGroup,
                            _StreamNames(slotPositions),
                            ex
                        );
                    }
                    catch (Exception ex)
                    {
                        logger.LogReadConsumerGroupFailed(ex, consumerGroup);
                        return (Failure: ex, Streams: Array.Empty<RedisStream>());
                    }
                });

            var slotResults = await Task.WhenAll(reads).ConfigureAwait(false);
            Exception? firstFailure = null;
            List<RedisStreamMessages> streams = [];

            foreach (var (slotFailure, slotStreams) in slotResults)
            {
                firstFailure ??= slotFailure;

                foreach (var stream in slotStreams)
                {
                    streams.Add(new RedisStreamMessages(stream.Key, stream.Entries));
                }
            }

            return (Failure: firstFailure, Streams: streams);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is not a read failure; the caller's next Delay(token) ends the poll loop.
            return (Failure: null, Streams: []);
        }
        catch (ResourceProvisioningException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogReadConsumerGroupFailed(ex, consumerGroup);
            return (Failure: ex, Streams: []);
        }
    }

    private static string _StreamNames(IEnumerable<StreamPosition> positions)
    {
        return string.Join("', '", positions.Select(position => position.Key.ToString()));
    }

    private async Task<(Exception? Failure, RedisStreamMessages[] Streams)> _TryReadAsync(
        StreamPosition[] positions,
        CancellationToken token
    )
    {
        try
        {
            token.ThrowIfCancellationRequested();

            await _ConnectAsync(token).ConfigureAwait(false);

            var database = _redis!.GetDatabase();

            // A multi-key XREAD must stay within one hash slot on a cluster. Isolate per-slot faults so healthy shards
            // still advance and deliver their entries while the failure is reported.
            var reads = positions
                .Select((position, index) => (position, index))
                .GroupBy(x => _redis.GetHashSlot(x.position.Key))
                .Select(async group =>
                {
                    var members = group.ToArray();
                    try
                    {
                        var read = await _WaitOrObserveAsync(
                                database.StreamReadAsync(
                                    [.. members.Select(x => x.position)],
                                    _options.StreamEntriesCount
                                ),
                                token
                            )
                            .ConfigureAwait(false);
                        return (Failure: (Exception?)null, Members: members, Read: read);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogReadStreamsFailed(ex);
                        return (Failure: ex, Members: members, Read: Array.Empty<RedisStream>());
                    }
                });

            var results = await Task.WhenAll(reads).ConfigureAwait(false);
            Exception? firstFailure = null;
            List<RedisStreamMessages> streams = [];

            foreach (var (failure, members, read) in results)
            {
                firstFailure ??= failure;

                foreach (var stream in read)
                {
                    if (stream.Entries.Length == 0)
                    {
                        continue;
                    }

                    var index = Array.Find(members, x => x.position.Key == stream.Key).index;
                    positions[index] = new StreamPosition(stream.Key, stream.Entries[^1].Id);
                    streams.Add(new RedisStreamMessages(stream.Key, stream.Entries));
                }
            }

            return (Failure: firstFailure, Streams: [.. streams]);
        }
        catch (OperationCanceledException)
        {
            return (Failure: null, Streams: []);
        }
        catch (Exception ex)
        {
            logger.LogReadStreamsFailed(ex);
            return (Failure: ex, Streams: []);
        }
    }

    private async Task<(Exception? Failure, RedisStreamMessages[] Streams)> _TryAutoClaimStalePendingAsync(
        string consumerGroup,
        string consumerName,
        StreamPosition[] positions,
        Dictionary<RedisKey, RedisValue> nextStartIds,
        TimeSpan claimMinIdleTime,
        int count,
        CancellationToken token
    )
    {
        try
        {
            token.ThrowIfCancellationRequested();

            List<RedisStreamMessages> streams = [];
            Exception? firstFailure = null;

            await _ConnectAsync(token).ConfigureAwait(false);

            var database = _redis!.GetDatabase();
            var minIdleTimeMilliseconds = _ToRedisMilliseconds(claimMinIdleTime);

            foreach (var position in positions)
            {
                token.ThrowIfCancellationRequested();

                if (!nextStartIds.TryGetValue(position.Key, out var startId))
                {
                    startId = StreamPosition.Beginning;
                }

                StreamAutoClaimResult result;
                try
                {
                    result = await _WaitOrObserveAsync(
                            database.StreamAutoClaimAsync(
                                position.Key,
                                consumerGroup,
                                consumerName,
                                minIdleTimeMilliseconds,
                                startId,
                                count
                            ),
                            token
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (RedisServerException ex) when (ex.IsNoGroup())
                {
                    // As in the group read: a missing group ends the read, and the host does not create it.
                    throw RedisStreamManagerExtensions.MissingConsumerGroup(consumerGroup, position.Key.ToString(), ex);
                }
                catch (Exception ex)
                {
                    // Do not discard entries already claimed from earlier streams: XAUTOCLAIM already raised their
                    // delivery counts and reset their idle timers, so keep going and yield them while reporting this
                    // failure.
                    logger.LogAutoClaimConsumerGroupFailed(ex, consumerGroup);
                    firstFailure ??= ex;
                    continue;
                }

                if (result.IsNull)
                {
                    continue;
                }

                nextStartIds[position.Key] = result.NextStartId;

                if (result.ClaimedEntries.Length > 0)
                {
                    streams.Add(new RedisStreamMessages(position.Key, result.ClaimedEntries));
                }
            }

            return (
                Failure: firstFailure,
                Streams: await _SeparateExhaustedAsync([.. streams], consumerGroup, consumerName, token)
                    .ConfigureAwait(false)
            );
        }
        catch (OperationCanceledException)
        {
            return (Failure: null, Streams: []);
        }
        catch (Exception ex) when (ex is not ResourceProvisioningException)
        {
            logger.LogAutoClaimConsumerGroupFailed(ex, consumerGroup);
            return (Failure: ex, Streams: []);
        }
    }

    /// <summary>
    /// Moves each entry the group has handed out more than <c>MaxDeliveryCount</c> times into
    /// <see cref="RedisStreamMessages.Exhausted"/>. XAUTOCLAIM and a history read raise the group's delivery counter
    /// without returning it, so one <c>XPENDING &lt;id&gt; &lt;id&gt; 1</c> per entry reads it back, all sent as one
    /// batch. A range over the first and last id would be one command, but this consumer's other pending entries in that
    /// range could fill its count and leave a returned entry out. Only claims and the startup read call this, never the
    /// read of new entries, whose count is always one.
    /// </summary>
    private async Task<RedisStreamMessages[]> _SeparateExhaustedAsync(
        RedisStreamMessages[] streams,
        string consumerGroup,
        string consumerName,
        CancellationToken token
    )
    {
        if (streams.All(static s => s.Entries.Length == 0))
        {
            return streams;
        }

        if (_options.MaxDeliveryCount is not { } maxDeliveryCount)
        {
            return _StripNullEntries(streams);
        }

        var batch = _redis!.GetDatabase().CreateBatch();
        var lookups = streams
            .Select(stream =>
                stream
                    .Entries.Select(entry =>
                        entry.IsNull
                            ? Task.FromResult<StreamPendingMessageInfo[]>([])
                            : batch.StreamPendingMessagesAsync(
                                stream.Key,
                                consumerGroup,
                                count: 1,
                                consumerName,
                                minId: entry.Id,
                                maxId: entry.Id
                            )
                    )
                    .ToArray()
            )
            .ToArray();
        batch.Execute();

        try
        {
            await _WaitOrObserveAsync(Task.WhenAll(lookups.SelectMany(static lookup => lookup)), token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The claim already raised each count and reset its idle time, so dropping the entries now would spend a
            // delivery without an attempt. They are handed out as within budget, and the next claim checks again.
            logger.LogDeliveryCountLookupFailed(ex, consumerGroup);
            return _StripNullEntries(streams);
        }

        var separated = new RedisStreamMessages[streams.Length];
        for (var i = 0; i < streams.Length; i++)
        {
            List<StreamEntry> entries = [];
            List<RedisExhaustedEntry> exhausted = [];
            var stream = streams[i];

            for (var j = 0; j < stream.Entries.Length; j++)
            {
                if (stream.Entries[j].IsNull)
                {
                    continue;
                }

                // An entry trimmed or acknowledged since the claim has no pending row; it is handed out as before.
                var pending = await lookups[i][j].ConfigureAwait(false);
                if (pending.Length > 0 && pending[0].DeliveryCount > maxDeliveryCount)
                {
                    exhausted.Add(new RedisExhaustedEntry(stream.Entries[j].Id, pending[0].DeliveryCount));
                }
                else
                {
                    entries.Add(stream.Entries[j]);
                }
            }

            separated[i] =
                exhausted.Count == 0 && entries.Count == stream.Entries.Length
                    ? stream
                    : new RedisStreamMessages(stream.Key, [.. entries], exhausted.Count == 0 ? null : [.. exhausted]);
        }

        return separated;
    }

    private static RedisStreamMessages[] _StripNullEntries(RedisStreamMessages[] streams)
    {
        if (!Array.Exists(streams, static s => Array.Exists(s.Entries, static e => e.IsNull)))
        {
            return streams;
        }

        var cleaned = new RedisStreamMessages[streams.Length];
        for (var i = 0; i < streams.Length; i++)
        {
            var stream = streams[i];
            cleaned[i] = Array.Exists(stream.Entries, static e => e.IsNull)
                ? new RedisStreamMessages(
                    stream.Key,
                    [.. stream.Entries.Where(static e => !e.IsNull)],
                    stream.Exhausted
                )
                : stream;
        }

        return cleaned;
    }

    private static async Task<T> _WaitOrObserveAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ObserveFault(task);
            throw;
        }
    }

    private static async Task _WaitOrObserveAsync(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ObserveFault(task);
            throw;
        }
    }

    private static void _ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private async Task _TryDeleteIdleConsumersAsync(string[] streams, string consumerGroup, CancellationToken token)
    {
        try
        {
            await _ConnectAsync(token).ConfigureAwait(false);

            var database = _redis!.GetDatabase();
            RedisValue[] args = [consumerGroup, _ToRedisMilliseconds(_options.IdleConsumerDeleteAfter)];

            foreach (var stream in streams)
            {
                var deleted = (long)
                    await _WaitOrObserveAsync(
                            database.ScriptEvaluateAsync(_DeleteIdleConsumersScript, [stream], args),
                            token
                        )
                        .ConfigureAwait(false);

                if (deleted > 0)
                {
                    logger.LogIdleConsumersDeleted(deleted, consumerGroup, stream);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown: the claim loop's next Delay(token) ends it.
        }
        catch (Exception ex)
        {
            // A failed sweep only leaves dead consumer names listed until the next one.
            logger.LogDeleteIdleConsumersFailed(ex, consumerGroup);
        }
    }

    private RedisStreamWake _CreateWake(IEnumerable<string> streams)
    {
        return new RedisStreamWake(
            _options.WakeConsumersOnPublish ? streams : [],
            connectionsPool,
            _timeProvider,
            logger
        );
    }

    // Only a consumer group reads an entry after the publish that added it has long passed: a group-less every-instance
    // reader starts at the tail it found on subscribe, and a group starts at the entries added after its creation. So a
    // stream with no group needs its entries only until the live every-instance readers have polled past them.
    private async ValueTask<bool> _HasConsumerGroupAsync(
        IDatabase database,
        string stream,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetTimestamp();

        // Rechecked at half the every-instance age: a group created since the last check reads only entries added after
        // its creation, which are younger than that age, so the short trim in between never reaches them.
        if (
            _streamGroups.TryGetValue(stream, out var known)
            && (
                known.HasGroup
                || _timeProvider.GetElapsedTime(known.CheckedAt, now) < _options.EveryInstanceStreamMaxAge / 2
            )
        )
        {
            return known.HasGroup;
        }

        bool hasGroup;

        try
        {
            var groups = await _WaitOrObserveAsync(database.StreamGroupInfoAsync(stream), cancellationToken)
                .ConfigureAwait(false);
            hasGroup = groups.Length > 0;
        }
        catch (RedisServerException ex) when (ex.GetRedisErrorType() == RedisErrorTypes.NoGroupInfoExists)
        {
            // XINFO answers an absent stream with an error; the XADD that follows creates it without a group.
            hasGroup = false;
        }
        catch (RedisServerException ex) when (!RedisBrokerFailures.IsUnreachable(ex))
        {
            // A server that refuses XINFO, such as under an ACL without it, keeps the long retention: trimming a stream
            // whose groups are unknown could drop entries a group has yet to read.
            logger.LogStreamGroupCheckFailed(ex, stream);
            hasGroup = true;
        }

        _streamGroups[stream] = new StreamGroupCheck(hasGroup, now);

        return hasGroup;
    }

    private StreamAddOptions _CreateAddOptions(TimeSpan maxAge)
    {
        if (maxAge <= TimeSpan.Zero)
        {
            return default;
        }

        // Entry ids lead with the server's millisecond clock, so the smallest id to keep encodes the age limit.
        // "~" lets Redis trim whole internal nodes only, which keeps the trim cheap and only ever keeps entries longer.
        var minIdMilliseconds = Math.Max(
            0,
            _trimClock.GetUtcNow().ToUnixTimeMilliseconds() - _ToRedisMilliseconds(maxAge)
        );

        return new StreamAddOptions
        {
            MinId = string.Create(CultureInfo.InvariantCulture, $"{minIdMilliseconds}-0"),
            Approximate = true,
        };
    }

    // Entries given up on were read too, so they count toward the batch a read returned.
    private bool _HasFullBatch(RedisStreamMessages[] streams)
    {
        return Array.Exists(streams, stream =>
            stream.Entries.Length + (stream.Exhausted?.Length ?? 0) >= _options.StreamEntriesCount
        );
    }

    private static long _ToRedisMilliseconds(TimeSpan value)
    {
        return Math.Max(1, (long)Math.Ceiling(value.TotalMilliseconds));
    }

    private static TimeSpan _NextBackoff(TimeSpan current)
    {
        var floor = TimeSpan.FromMilliseconds(200);
        var ceiling = TimeSpan.FromSeconds(30);
        var doubled = TimeSpan.FromTicks(Math.Max(current.Ticks * 2, floor.Ticks));
        var capped = doubled > ceiling ? ceiling : doubled;
#pragma warning disable CA5394 // Non-security jitter for retry backoff; cryptographic RNG is unnecessary here.
        var jitterMs = Random.Shared.Next(0, (int)Math.Max(1, capped.TotalMilliseconds / 4));
#pragma warning restore CA5394
        return capped + TimeSpan.FromMilliseconds(jitterMs);
    }

    public async Task<bool> TryLeaseConsumerNameAsync(
        string key,
        string token,
        TimeSpan leaseTime,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);

        return await _WaitOrObserveAsync(
                _redis!.GetDatabase().StringSetAsync(key, token, expiry: leaseTime, when: When.NotExists),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<bool> RenewConsumerNameLeaseAsync(
        string key,
        string token,
        TimeSpan leaseTime,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);

        var renewed = await _WaitOrObserveAsync(
                _redis!
                    .GetDatabase()
                    .ScriptEvaluateAsync(
                        _RenewConsumerNameLeaseScript,
                        [key],
                        [token, _ToRedisMilliseconds(leaseTime)]
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return (long)renewed == 1;
    }

    public async Task ReleaseConsumerNameLeaseAsync(
        string key,
        string token,
        CancellationToken cancellationToken = default
    )
    {
        await _ConnectAsync(cancellationToken).ConfigureAwait(false);

        await _WaitOrObserveAsync(
                _redis!.GetDatabase().ScriptEvaluateAsync(_ReleaseConsumerNameLeaseScript, [key], [token]),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task _ConnectAsync(CancellationToken cancellationToken = default)
    {
        _redis = await connectionsPool.ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct StreamGroupCheck(bool HasGroup, long CheckedAt);
}

internal static partial class RedisStreamManagerLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "ReadConsumerGroupFailed",
        Level = LogLevel.Error,
        Message = "Redis error when trying read consumer group {ConsumerGroup}"
    )]
    internal static partial void LogReadConsumerGroupFailed(
        this ILogger logger,
        Exception exception,
        string consumerGroup
    );

    [LoggerMessage(
        EventId = 3,
        EventName = "ReadStreamsFailed",
        Level = LogLevel.Error,
        Message = "Redis error when trying to read streams without a consumer group"
    )]
    internal static partial void LogReadStreamsFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2,
        EventName = "AutoClaimConsumerGroupFailed",
        Level = LogLevel.Error,
        Message = "Redis error when trying to auto-claim pending messages for consumer group {ConsumerGroup}"
    )]
    internal static partial void LogAutoClaimConsumerGroupFailed(
        this ILogger logger,
        Exception exception,
        string consumerGroup
    );

    [LoggerMessage(
        EventId = 4,
        EventName = "IdleConsumersDeleted",
        Level = LogLevel.Information,
        Message = "Deleted {Count} idle Redis consumers with no pending entries from group {ConsumerGroup} of stream {Stream}"
    )]
    internal static partial void LogIdleConsumersDeleted(
        this ILogger logger,
        long count,
        string consumerGroup,
        string stream
    );

    [LoggerMessage(
        EventId = 7,
        EventName = "WakePublishFailed",
        Level = LogLevel.Warning,
        Message = "Redis error when announcing a new entry on stream {Stream}; its consumers read it at their next poll"
    )]
    internal static partial void LogWakePublishFailed(this ILogger logger, Exception exception, string stream);

    [LoggerMessage(
        EventId = 8,
        EventName = "StreamGroupCheckFailed",
        Level = LogLevel.Warning,
        Message = "Redis refused to list the consumer groups of stream {Stream}; it keeps entries for StreamMaxAge"
    )]
    internal static partial void LogStreamGroupCheckFailed(this ILogger logger, Exception exception, string stream);

    [LoggerMessage(
        EventId = 9,
        EventName = "DeliveryCountLookupFailed",
        Level = LogLevel.Warning,
        Message = "Redis error when reading the delivery counts of claimed entries of consumer group {ConsumerGroup}; they are delivered as within the delivery budget"
    )]
    internal static partial void LogDeliveryCountLookupFailed(
        this ILogger logger,
        Exception exception,
        string consumerGroup
    );

    [LoggerMessage(
        EventId = 5,
        EventName = "DeleteIdleConsumersFailed",
        Level = LogLevel.Warning,
        Message = "Redis error when trying to delete idle consumers of consumer group {ConsumerGroup}"
    )]
    internal static partial void LogDeleteIdleConsumersFailed(
        this ILogger logger,
        Exception exception,
        string consumerGroup
    );
}
