// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Nats;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.Core;
using INatsConnection = NATS.Client.Core.INatsConnection;
using MsOptions = Microsoft.Extensions.Options;
using NatsOpts = NATS.Client.Core.NatsOpts;

namespace Tests;

public sealed class NatsConnectionPoolTests : TestBase
{
    private readonly ILogger<NatsConnectionPool> _logger = NullLogger<NatsConnectionPool>.Instance;

    private readonly MsOptions.IOptions<NatsMessagingOptions> _options = MsOptions.Options.Create(
        new NatsMessagingOptions { Servers = "nats://localhost:4222", ConnectionPoolSize = 3 }
    );

    [Fact]
    public async Task should_initialize_with_correct_server_address()
    {
        await using var pool = new NatsConnectionPool(_logger, _options);
        pool.ServersAddress.Should().Be("nats://localhost:4222");
    }

    [Fact]
    public async Task should_redact_credentials_from_server_address()
    {
        var options = MsOptions.Options.Create(
            new NatsMessagingOptions { Servers = "nats://user:password@localhost:4222", ConnectionPoolSize = 1 }
        );

        await using var pool = new NatsConnectionPool(_logger, options);
        pool.ServersAddress.Should().Be("nats://localhost:4222");
    }

    [Fact]
    public async Task should_return_connection_via_round_robin()
    {
        await using var pool = new NatsConnectionPool(_logger, _options);

        var conn1 = pool.GetConnection();
        var conn2 = pool.GetConnection();
        var conn3 = pool.GetConnection();
        var conn4 = pool.GetConnection(); // wraps around

        conn1.Should().NotBeNull();
        conn2.Should().NotBeNull();
        conn3.Should().NotBeNull();
        conn4.Should().BeSameAs(conn1); // round-robin wraps
    }

    [Fact]
    public async Task should_create_pool_size_connections()
    {
        var options = MsOptions.Options.Create(
            new NatsMessagingOptions { Servers = "nats://localhost:4222", ConnectionPoolSize = 5 }
        );

        await using var pool = new NatsConnectionPool(_logger, options);

        var connections = Enumerable.Range(0, 5).Select(_ => pool.GetConnection()).ToList();
        connections.Distinct().Should().HaveCount(5);
    }

    [Fact]
    public async Task should_log_configuration_on_creation()
    {
        var mockLogger = Substitute.For<ILogger<NatsConnectionPool>>();
        mockLogger.IsEnabled(LogLevel.Debug).Returns(true);

        await using var pool = new NatsConnectionPool(mockLogger, _options);

        mockLogger.ReceivedCalls().Should().ContainSingle(call => _IsDebugLog(call));
    }

    [Fact]
    public async Task should_throw_object_disposed_when_getting_connection_after_dispose()
    {
        var pool = new NatsConnectionPool(_logger, _options);
        await pool.DisposeAsync();

        var act = () => pool.GetConnection();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_serve_the_supplied_connection_when_use_connection()
    {
        // given
        var supplied = _CreateSuppliedConnection("nats://app:secret@app-host:4222");
        var options = MsOptions.Options.Create(new NatsMessagingOptions().UseConnection(_ => supplied));

        // when
        await using var pool = new NatsConnectionPool(_logger, options, Substitute.For<IServiceProvider>());

        // then
        pool.GetConnection().Should().BeSameAs(supplied);
        pool.GetConnection().Should().BeSameAs(supplied);
        pool.ConnectionOpts.Should().BeSameAs(supplied.Opts);
        pool.ServersAddress.Should().Be("nats://app-host:4222");
    }

    [Fact]
    public async Task should_not_dispose_the_supplied_connection_when_disposed()
    {
        // given
        var supplied = _CreateSuppliedConnection("nats://app-host:4222");
        var options = MsOptions.Options.Create(new NatsMessagingOptions().UseConnection(_ => supplied));
        var pool = new NatsConnectionPool(_logger, options, Substitute.For<IServiceProvider>());

        // when
        await pool.DisposeAsync();

        // then
        await supplied.DidNotReceive().DisposeAsync();
        var act = () => pool.GetConnection();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_expose_its_own_options_when_no_connection_is_supplied()
    {
        // when
        await using var pool = new NatsConnectionPool(_logger, _options);

        // then
        pool.ConnectionOpts.Url.Should().Be("nats://localhost:4222");
    }

    [Fact]
    public async Task should_format_servers_address_from_configure_connection_url_override()
    {
        var options = MsOptions.Options.Create(
            new NatsMessagingOptions
            {
                Servers = "nats://127.0.0.1:4222",
                ConfigureConnection = opts => opts with { Url = "nats://prod-broker:4222" },
            }
        );

        await using var pool = new NatsConnectionPool(_logger, options);

        pool.ServersAddress.Should().Be("nats://prod-broker:4222");
    }

    [Fact]
    public async Task should_emit_distinct_event_ids_for_connection_pool_and_transport_logs()
    {
        using var logs = new Headless.Testing.RecordingLoggerProvider();
        var poolLogger = logs.CreateLogger<NatsConnectionPool>();
        var transportLogger = logs.CreateLogger<NatsTransport>();

        await using var pool = new NatsConnectionPool(poolLogger, _options);
        transportLogger.LogNatsStreamMessagePublished("orders.placed", 1);

        var poolEntry = logs.Entries.Single(e =>
            string.Equals(e.EventId.Name, "NatsConnectionPoolCreated", StringComparison.Ordinal)
        );
        var transportEntry = logs.Entries.Single(e =>
            string.Equals(e.EventId.Name, "NatsStreamMessagePublished", StringComparison.Ordinal)
        );
        poolEntry.EventId.Id.Should().NotBe(transportEntry.EventId.Id);
    }

    private static INatsConnection _CreateSuppliedConnection(string url)
    {
        var connection = Substitute.For<INatsConnection>();
        connection.Opts.Returns(NatsOpts.Default with { Url = url });
        return connection;
    }

    private static bool _IsDebugLog(ICall call)
    {
        if (!string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal))
        {
            return false;
        }

        return call.GetArguments()[0] is LogLevel.Debug;
    }
}
