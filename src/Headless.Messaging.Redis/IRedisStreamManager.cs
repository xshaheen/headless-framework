// Copyright (c) Mahmoud Shaheen. All rights reserved.

using StackExchange.Redis;

namespace Headless.Messaging.Redis;

internal interface IRedisStreamManager
{
    /// <summary>
    /// Creates the consumer group, and its stream, when absent. Only a subscription that owns its topology calls it; a
    /// deployed subscription reads a group that <c>resources provision</c> created.
    /// </summary>
    Task CreateStreamWithConsumerGroupAsync(
        string stream,
        string consumerGroup,
        CancellationToken cancellationToken = default
    );

    Task PublishAsync(string stream, NameValueEntry[] message, CancellationToken cancellationToken = default);

    // onRead hears of each read the token did not end: null when it reached the server, or the failure the loop logged
    // and retries through. It is how a consumer learns of an outage the loop otherwise hides. A missing stream or group
    // is not retried: the group reads end with a ResourceProvisioningException that names resources provision.
    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsLatestMessagesAsync(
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

    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsLatestMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        Func<CancellationToken, ValueTask>? waitIfPaused,
        CancellationToken token
    );

    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsPendingMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        CancellationToken token
    );

    /// <summary>
    /// Polls the groups' pending entries with XAUTOCLAIM, claiming for <paramref name="consumerName"/> each entry pending
    /// longer than <paramref name="claimMinIdleTime"/>, and periodically deletes the group's idle consumers that hold no
    /// pending entry. <paramref name="onRead"/> hears of each claim pass the token did not end, as
    /// <c>PollStreamsLatestMessagesAsync</c> describes.
    /// </summary>
    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsStalePendingMessagesAsync(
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

    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsStalePendingMessagesAsync(
        string[] streams,
        string consumerGroup,
        string consumerName,
        TimeSpan claimMinIdleTime,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        Func<CancellationToken, ValueTask>? waitIfPaused,
        CancellationToken token
    );

    /// <summary>
    /// Returns, for each stream, the position just past its newest entry, or the start of an absent stream, so a read
    /// from these positions returns only entries added after this call.
    /// </summary>
    Task<StreamPosition[]> GetStreamTailPositionsAsync(string[] streams, CancellationToken cancellationToken = default);

    /// <summary>
    /// Polls <paramref name="startPositions"/> with group-less XREAD, advancing each stream past the entries it
    /// yields, so the reads need no consumer group and leave nothing on the server. <paramref name="onRead"/> hears of
    /// each read the token did not end, as <c>PollStreamsLatestMessagesAsync</c> describes.
    /// </summary>
    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsFromAsync(
        StreamPosition[] startPositions,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        CancellationToken token
    ) => PollStreamsFromAsync(startPositions, pollDelay, onRead, waitIfPaused: null, token);

    IAsyncEnumerable<IEnumerable<RedisStreamMessages>> PollStreamsFromAsync(
        StreamPosition[] startPositions,
        TimeSpan pollDelay,
        Action<Exception?>? onRead,
        Func<CancellationToken, ValueTask>? waitIfPaused,
        CancellationToken token
    );

    Task Ack(string stream, string consumerGroup, string messageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <paramref name="key"/> to <paramref name="token"/> for <paramref name="leaseTime"/> unless the key exists,
    /// and returns whether it did, so only one live client holds a consumer name.
    /// </summary>
    Task<bool> TryLeaseConsumerNameAsync(
        string key,
        string token,
        TimeSpan leaseTime,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Extends <paramref name="key"/> to <paramref name="leaseTime"/> while it still holds <paramref name="token"/>, and
    /// returns <see langword="false"/> when the key expired or another client holds it.
    /// </summary>
    Task<bool> RenewConsumerNameLeaseAsync(
        string key,
        string token,
        TimeSpan leaseTime,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes <paramref name="key"/> only while it still holds <paramref name="token"/>.</summary>
    Task ReleaseConsumerNameLeaseAsync(string key, string token, CancellationToken cancellationToken = default);
}

/// <summary>
/// The entries one read returned from <paramref name="Key"/>. <paramref name="Exhausted"/> holds the entries a claim or
/// a startup read of the consumer's own pending entries returned past <c>MaxDeliveryCount</c>: they are not to be
/// dispatched, only acknowledged and reported.
/// </summary>
internal readonly record struct RedisStreamMessages(
    RedisKey Key,
    StreamEntry[] Entries,
    RedisExhaustedEntry[]? Exhausted = null
);

/// <summary>An entry the group handed out more times than the delivery budget allows, with the group's count.</summary>
internal readonly record struct RedisExhaustedEntry(RedisValue Id, int DeliveryCount);
