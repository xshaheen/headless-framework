// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NSubstitute.ExceptionExtensions;
using INatsConnectionPool = Headless.Messaging.Nats.INatsConnectionPool;

namespace Tests;

public sealed class NatsHealthCheckProbeTests : TestBase
{
    // The substitute connection completes every PING, so only the JetStream answer decides the status.
    private readonly INatsConnectionPool _pool = Substitute.For<INatsConnectionPool>();
    private readonly INatsJSContext _jetStream = Substitute.For<INatsJSContext>();

    public NatsHealthCheckProbeTests()
    {
        _pool.GetConnection().Returns(Substitute.For<INatsConnection>());
        _pool.GetJetStreamContext().Returns(_jetStream);
    }

    [Fact]
    public async Task should_report_healthy_when_jetstream_returns_the_account_info()
    {
        // given
        _jetStream.GetAccountInfoAsync(Arg.Any<CancellationToken>()).Returns(new AccountInfoResponse());

        // when
        var entry = await _CheckNatsAsync();

        // then - one round trip, on a token the check's timeout can cancel
        entry.Status.Should().Be(HealthStatus.Healthy);
        await _jetStream.Received(1).GetAccountInfoAsync(Arg.Is<CancellationToken>(token => token.CanBeCanceled));
    }

    [Fact]
    public async Task should_report_unhealthy_when_jetstream_refuses_the_account_info_of_a_reachable_server()
    {
        // given
        var error = new ApiError
        {
            Code = 503,
            ErrCode = 10039,
            Description = "jetstream not enabled for account",
        };
        _jetStream.GetAccountInfoAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new NatsJSApiException(error));

        // when
        var entry = await _CheckNatsAsync();

        // then
        entry.Status.Should().Be(HealthStatus.Unhealthy);
    }

    private async Task<HealthReportEntry> _CheckNatsAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup => setup.UseNats("nats://localhost:4222"));
        services.AddSingleton(_pool);
        await using var provider = services.BuildServiceProvider();

        var report = await provider
            .GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(
                registration => string.Equals(registration.Name, "messaging-nats", StringComparison.Ordinal),
                AbortToken
            );

        return report.Entries["messaging-nats"];
    }
}
