// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Messaging;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Diagnostics;

// A trace listener in another test would also enable the publish path and hide a broken metrics-only gate.
[Collection(MessagingTelemetryRelayCollection.Name)]
public sealed class MessagingMeterIsolationTests : TestBase
{
    [Fact]
    public async Task should_record_only_direct_sends_from_the_subscribed_host_without_a_trace_listener()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging => messaging.Message(Probe.Topic, MessageLanes.Bus));
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.Options.DefaultDeliveryMode = DeliveryMode.Direct;
        });
        await using var first = services.BuildServiceProvider();
        await using var second = services.BuildServiceProvider();
        await using var firstScope = first.CreateAsyncScope();
        await using var secondScope = second.CreateAsyncScope();
        var firstBus = firstScope.ServiceProvider.GetRequiredService<IBus>();
        var secondBus = secondScope.ServiceProvider.GetRequiredService<IBus>();
        using var firstRecorder = TelemetryRecorder.ForMeterFactory(
            first.GetRequiredService<IMeterFactory>(),
            MessagingDiagnostics.SourceName
        );

        await firstBus.PublishAsync(Probe.Topic, new Probe("one"), AbortToken);
        await secondBus.PublishAsync(Probe.Topic, new Probe("two"), AbortToken);
        firstRecorder.Of("messaging.client.sent.messages").Should().ContainSingle();
        firstRecorder.Of("messaging.client.operation.duration").Should().ContainSingle();

        using var secondRecorder = TelemetryRecorder.ForMeterFactory(
            second.GetRequiredService<IMeterFactory>(),
            MessagingDiagnostics.SourceName
        );
        await secondBus.PublishAsync(Probe.Topic, new Probe("three"), AbortToken);

        firstRecorder.Of("messaging.client.sent.messages").Should().ContainSingle();
        secondRecorder.Of("messaging.client.sent.messages").Should().ContainSingle();
        secondRecorder.Of("messaging.client.operation.duration").Should().ContainSingle();
    }

    private sealed record Probe(string Value)
    {
        public static readonly SignalTopic<Probe> Topic = new("metrics.probe");
    }
}
