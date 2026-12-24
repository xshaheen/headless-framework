// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Capabilities;

namespace Tests;

[Collection<RabbitMqFixture>]
public sealed class RabbitMqConsumerClientHarnessTests(RabbitMqFixture fixture) : ConsumerClientTestsBase
{
    private readonly IServiceProvider _serviceProvider = new ServiceCollection().BuildServiceProvider();
    private readonly List<ConnectionChannelPool> _connectionPools = [];

    protected override ConsumerClientCapabilities Capabilities =>
        new()
        {
            SupportsFetchTopics = true,
            SupportsConcurrentProcessing = true,
            SupportsReject = true,
            SupportsGracefulShutdown = true,
        };

    protected override Task<IConsumerClient> GetConsumerClientAsync()
    {
        var messagingOptions = Options.Create(new MessagingOptions { Version = "v1" });
        var rabbitOptions = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = fixture.HostName,
                VirtualHost = fixture.VirtualHost,
                Port = fixture.Port,
                UserName = fixture.UserName,
                Password = fixture.Password,
                ExchangeName = $"consumer-tests-{Guid.NewGuid():N}",
            }
        );

        var pool = new ConnectionChannelPool(
            NullLogger<ConnectionChannelPool>.Instance,
            messagingOptions,
            rabbitOptions
        );
        _connectionPools.Add(pool);

        return Task.FromResult<IConsumerClient>(
            new RabbitMqConsumerClient(
                $"test-group-{Guid.NewGuid():N}",
                1,
                pool,
                rabbitOptions,
                _serviceProvider,
                provisionsTopology: true
            )
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var pool in _connectionPools)
        {
            await pool.DisposeAsync();
        }

        _connectionPools.Clear();

        if (_serviceProvider is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}
