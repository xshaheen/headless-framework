// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Redis;

internal sealed class RedisConsumerClientFactory(
    IOptions<RedisMessagingOptions> redisOptions,
    IRedisStreamManager redis,
    IHostIdentityAccessor hostIdentity,
    ILogger<RedisConsumerClient> logger,
    IServiceProvider? serviceProvider = null
) : IConsumerClientFactory
{
    // The host name, not the machine name, starts each consumer name, so a pod gets its namespace/name. Two processes
    // that still report the same host name take different slots, because a slot is leased in Redis.
    private readonly RedisConsumerNames _consumerNames = new(
        hostIdentity.HostName,
        redisOptions.Value.HostPrefix,
        redis,
        logger
    );

    public async Task<IConsumerClient> CreateAsync(
        ConsumerClientRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        cancellationToken.ThrowIfCancellationRequested();

        // An every-instance client reads without a consumer group, so it needs no consumer name.
        RedisConsumerNameLease? consumerName = null;
        if (request.Kind is ConsumerSubscriptionKind.Competing)
        {
            // Outside the try, so an invalid subscription name surfaces as itself rather than as a broker outage.
            var consumerGroup = RedisPhysicalAddress.ConsumerGroup(request.Lane, request.SubscriptionName);
            try
            {
                consumerName = await _consumerNames
                    .AcquireAsync(request.Lane, consumerGroup, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is not InvalidOperationException)
            {
                // Redis being unreachable is a broker outage the core retries; every slot being held is not.
                throw BrokerConnectGuard.ConnectFailure(e, cancellationToken);
            }
        }

        try
        {
            return new RedisConsumerClient(
                request.SubscriptionName,
                request.Concurrency,
                redis,
                redisOptions,
                logger,
                request.Lane,
                kind: request.Kind,
                consumerName: consumerName,
                serviceProvider: serviceProvider,
                provisionsTopology: request.ProvisionsTopology
            );
        }
        catch
        {
            // The lease renews itself until released, so a client that never came to be must not keep the name.
            if (consumerName is not null)
            {
                await consumerName.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }
}
