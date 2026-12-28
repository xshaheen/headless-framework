// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Proves that a <see cref="MessagingTestHarness.ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/> that
/// gives up on in-flight work still drops the deliveries queued in the in-memory transport, so none of them runs after
/// the caller has moved on.
/// </summary>
public sealed class ResetTimeoutDrainTests : TestBase
{
    [Fact]
    public async Task should_drop_deliveries_queued_behind_a_running_consumer_when_the_reset_times_out()
    {
        // given: the first delivery holds the consumer, and a second one waits in the transport behind it
        await using var harness = await _CreateHarnessAsync();
        var consumer = harness.GetRequiredService<FirstHeldConsumer>();

        await harness.Publisher.PublishAsync(HeldEvent.Topic, new HeldEvent("first"), cancellationToken: AbortToken);
        await consumer.FirstStarted.WaitAsync(AbortToken);
        await harness.Publisher.PublishAsync(HeldEvent.Topic, new HeldEvent("queued"), cancellationToken: AbortToken);
        await harness.WaitForPublishedAsync<HeldEvent>(
            e => string.Equals(e.Id, "queued", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );

        try
        {
            // when
            var act = () => harness.ResetAsync(TimeSpan.FromMilliseconds(200), AbortToken);

            // then
            await act.Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            consumer.Release();
        }

        // A second reset settles everything still in flight before it returns, so a delivery the first reset left in
        // the transport would run here.
        await harness.ResetAsync(cancellationToken: AbortToken);

        consumer.Ran.Should().Equal("first");
    }

    [Fact]
    public async Task should_drop_deliveries_queued_on_named_in_memory_transport_when_reset_times_out()
    {
        // given: a named in-memory transport where the first delivery holds the consumer and a second waits behind it
        const string partner = "partner";
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddSingleton<FirstHeldConsumer>();
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.AddTransport(partner).UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Tune("tests.messaging-testing.held", consumer => consumer.Transport(partner));
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(HeldEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<FirstHeldModule>();
                });
            },
            AbortToken
        );

        var consumer = harness.GetRequiredService<FirstHeldConsumer>();
        var namedBus = harness.ServiceProvider.GetRequiredKeyedService<IBus>(partner);

        await namedBus.PublishAsync(HeldEvent.Topic, new HeldEvent("first"), cancellationToken: AbortToken);
        await consumer.FirstStarted.WaitAsync(AbortToken);
        await namedBus.PublishAsync(HeldEvent.Topic, new HeldEvent("queued"), cancellationToken: AbortToken);
        await harness.WaitForPublishedAsync<HeldEvent>(
            e => string.Equals(e.Id, "queued", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );

        try
        {
            // when
            var act = () => harness.ResetAsync(TimeSpan.FromMilliseconds(200), AbortToken);

            // then
            await act.Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            consumer.Release();
        }

        await harness.ResetAsync(cancellationToken: AbortToken);

        consumer.Ran.Should().Equal("first");
    }

    private static Task<MessagingTestHarness> _CreateHarnessAsync()
    {
        return MessagingTestHarness.CreateAsync(services =>
        {
            services.AddSingleton<FirstHeldConsumer>();
            services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemoryStorage();
                setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            });
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message(HeldEvent.Topic, MessageLanes.Bus);
                messaging.AddModule<FirstHeldModule>();
            });
        });
    }
}

public sealed record HeldEvent(string Id)
{
    public static readonly SignalTopic<HeldEvent> Topic = new("held-messageName");
}

/// <summary>Holds the first delivery open until the test releases it, and records every delivery it runs.</summary>
public sealed class FirstHeldConsumer : IConsume<HeldEvent>
{
    private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<string> _ran = new();

    public Task FirstStarted => _firstStarted.Task;

    public IReadOnlyCollection<string> Ran => _ran;

    public void Release()
    {
        _gate.TrySetResult();
    }

    public async ValueTask ConsumeAsync(ConsumeContext<HeldEvent> context, CancellationToken cancellationToken)
    {
        _ran.Enqueue(context.Message.Id);

        if (_firstStarted.TrySetResult())
        {
            await _gate.Task.WaitAsync(cancellationToken);
        }
    }
}

public sealed class FirstHeldModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(HeldEvent.Topic);

        catalog.AddBusConsumer<FirstHeldConsumer, HeldEvent>(
            "tests.messaging-testing.held",
            everyInstance: false,
            TestDispatch.FromServices<FirstHeldConsumer, HeldEvent>()
        );
    }
}
