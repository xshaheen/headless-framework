// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// The longest time after a publish that this host may still read a claimed body: the longest of the failed-message
/// retention and the inbox retention of this host's consumers, plus the longest delivery deadline of the claimed routes.
/// </summary>
/// <remarks>
/// Only windows this host can see count. Consume retries, a broker's own retention, a dashboard resend, held inbox
/// generations, and other applications' consumers are outside it; the retention must leave room for them.
/// </remarks>
internal sealed class ClaimCheckReplayWindow(
    IOptions<MessagingOptions> messagingOptions,
    IMessageMetadataRegistry metadata,
    IConsumerRegistry consumers
)
{
    private readonly Lazy<TimeSpan> _value = new(() => _Compute(messagingOptions.Value, metadata, consumers));

    public TimeSpan Value => _value.Value;

    private static TimeSpan _Compute(
        MessagingOptions options,
        IMessageMetadataRegistry metadata,
        IConsumerRegistry consumers
    )
    {
        var claimed = metadata
            .GetAll()
            .Where(static route =>
                route.ProviderConfigs.Values.Any(static config => config is IMessageClaimCheckContract)
            )
            .ToList();

        // Every consumer counts, not only those of routes this host declares claimed: the publisher declares the
        // threshold, so a consumer-only host sees no claimed route yet still holds inbox rows that refer to bodies,
        // and its cleanup pass must not delete them first.
        var stored = options.FailedMessageRetention;
        foreach (var consumer in consumers.GetAll())
        {
            if (consumer.InboxRetention > stored)
            {
                stored = consumer.InboxRetention;
            }
        }

        var deliverWithin = claimed
            .Select(static route => route.DeliverWithin ?? TimeSpan.Zero)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();

        return stored > TimeSpan.MaxValue - deliverWithin ? TimeSpan.MaxValue : stored + deliverWithin;
    }
}
