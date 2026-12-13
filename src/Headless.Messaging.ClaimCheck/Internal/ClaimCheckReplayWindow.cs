// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// The longest time after a publish that this host may still read a claimed body: the longest of the failed-message
/// expiry and the inbox retention of the consumers of claimed messages, plus the longest delivery deadline of the
/// claimed routes.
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

        var claimedRoutes = claimed.Select(static route => (route.Route.MessageName, route.Route.Lane)).ToHashSet();

        var stored = TimeSpan.FromSeconds(options.FailedMessageExpiredAfter);
        foreach (var consumer in consumers.GetAll())
        {
            if (claimedRoutes.Contains((consumer.MessageName, consumer.Lane)) && consumer.InboxRetention > stored)
            {
                stored = consumer.InboxRetention;
            }
        }

        var deliverWithin = claimed
            .Select(static route => route.DeliverWithin ?? TimeSpan.Zero)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();

        return stored + deliverWithin;
    }
}
