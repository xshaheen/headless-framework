// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Primitives;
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
    // How long an unanswered read waits before it is cut off; short so no test waits in real seconds.
    private static readonly TimeSpan _CutOff = TimeSpan.FromMilliseconds(50);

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

    [Fact]
    public async Task should_name_the_rows_when_only_the_polling_read_is_cut_off()
    {
        // given: the polling read never answers, and the read after the timeout returns a scheduled publish
        var reads = 0;
        await using var harness = await _CreateHarnessAsync(
            (query, token, _) =>
                Interlocked.Increment(ref reads) == 1 ? _NeverAnswerAsync(token)
                : query is { MessageType: MessageType.Publish, Status: StatusName.Scheduled }
                    ? _PageAsync(_Row("orders.slow"))
                : _PageAsync()
        );
        harness.DiagnosticReadTimeout.Should().Be(TimeSpan.FromSeconds(5));
        harness.MinimumReadTime = _CutOff;

        // when
        var act = () => harness.ResetAsync(TimeSpan.Zero, AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain("never settled: published 'orders.slow' (Scheduled). Await");
    }

    [Fact]
    public async Task should_report_late_settlement_when_no_row_is_left_after_the_timeout()
    {
        // given: the polling read never answers, and every later read finds nothing
        var reads = 0;
        await using var harness = await _CreateHarnessAsync(
            (_, token, _) => Interlocked.Increment(ref reads) == 1 ? _NeverAnswerAsync(token) : _PageAsync()
        );
        harness.MinimumReadTime = _CutOff;

        // when
        var act = () => harness.ResetAsync(TimeSpan.Zero, AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain("never settled: storage work that settled only after the timeout. Await");
    }

    [Fact]
    public async Task should_report_a_held_row_when_the_read_after_the_timeout_is_also_cut_off()
    {
        // given: no read ever answers, as when an open transaction holds the row
        await using var harness = await _CreateHarnessAsync((_, token, _) => _NeverAnswerAsync(token));
        harness.MinimumReadTime = _CutOff;
        harness.DiagnosticReadTimeout = _CutOff;

        // when
        var act = () => harness.ResetAsync(TimeSpan.Zero, AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain("never settled: a storage row an open transaction holds. Await");
    }

    private static ValueTask<MessageListPage> _NeverAnswerAsync(CancellationToken cancellationToken)
    {
        return new(new TaskCompletionSource<MessageListPage>().Task.WaitAsync(cancellationToken));
    }

    private static ValueTask<MessageListPage> _PageAsync(params MessageView[] rows)
    {
        return ValueTask.FromResult(new MessageListPage { Items = rows });
    }

    private static MessageView _Row(string name)
    {
        return new MessageView
        {
            StorageId = Guid.NewGuid(),
            MessageId = Guid.NewGuid().ToString("N"),
            Name = name,
            StatusName = StatusName.Scheduled,
        };
    }

    private static Task<MessagingTestHarness> _CreateHarnessAsync(MessageListInterceptor? listing = null)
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

            if (listing is not null)
            {
                services.InterceptMessageListing(listing);
            }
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

    public async ValueTask<Result> ConsumeAsync(ConsumeContext<HeldEvent> context, CancellationToken cancellationToken)
    {
        _ran.Enqueue(context.Message.Id);

        if (_firstStarted.TrySetResult())
        {
            await _gate.Task.WaitAsync(cancellationToken);
        }

        return Result.Success;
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
