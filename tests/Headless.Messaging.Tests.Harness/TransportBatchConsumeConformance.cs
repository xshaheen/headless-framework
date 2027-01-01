// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tests.RequestReply;

namespace Tests;

/// <summary>
/// A batch consumer against a provider's real transport: one host publishes and consumes through the real pipeline,
/// with in-memory storage, so only the transport varies between providers.
/// </summary>
public static class TransportBatchConsumeConformance
{
    private const int _MaxSize = 5;

    /// <summary>
    /// The window of the consumer that proves the size trigger: long enough that no window closes one of its batches
    /// while a loaded broker hands the messages over, and below the initial dispatch grace startup demands.
    /// </summary>
    private static readonly TimeSpan _SizeWindow = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The window of the consumer that proves the time trigger. On a real clock the scenario waits it out, so it stays
    /// short, but it must still cover the broker handing over every message of the batch after the first.
    /// </summary>
    private static readonly TimeSpan _TimeWindow = TimeSpan.FromSeconds(3);

    private static readonly DateTimeOffset _FakeClockStart = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Proves, on the real clock, that a batch consumer receives its maximum size per batch, receives fewer once its
    /// maximum wait passes, and handles every published message exactly once across its batches.
    /// </summary>
    public static Task AssertAsync(TransportProviderConformanceDriver driver, CancellationToken cancellationToken) =>
        _AssertAsync(
            // The same transport a consuming host uses; every driver configures it, whatever its request/reply support.
            driver.ConfigureRequestReplyTransport,
            driver.ConfigureRequestReplyServices,
            _Destinations(),
            clock: null,
            cancellationToken
        );

    /// <summary>
    /// Runs the same proof with the host on a fake clock the scenario advances past the maximum wait, so an in-process
    /// transport proves the time trigger without waiting real time.
    /// </summary>
    public static Task AssertOnFakeClockAsync(
        TransportProviderConformanceDriver driver,
        CancellationToken cancellationToken
    ) =>
        _AssertAsync(
            driver.ConfigureRequestReplyTransport,
            driver.ConfigureRequestReplyServices,
            _Destinations(),
            new FakeTimeProvider(_FakeClockStart),
            cancellationToken
        );

    /// <summary>
    /// Runs the real-clock proof on Queue-lane destinations the caller provides, for a broker that cannot create one at
    /// run time. Each destination must be empty and used by no other test.
    /// </summary>
    /// <param name="configureTransport">Wires the transport the consuming host uses.</param>
    /// <param name="configureServices">Adds the services that transport needs.</param>
    /// <param name="sizeDestination">The queue whose consumer closes its batches on size.</param>
    /// <param name="timeDestination">The queue whose consumer closes its batch on its maximum wait.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public static Task AssertAsync(
        Action<MessagingSetupBuilder> configureTransport,
        Action<IServiceCollection> configureServices,
        string sizeDestination,
        string timeDestination,
        CancellationToken cancellationToken
    ) =>
        _AssertAsync(
            configureTransport,
            configureServices,
            (sizeDestination, timeDestination),
            clock: null,
            cancellationToken
        );

    private static (string Size, string Time) _Destinations()
    {
        var run = Guid.NewGuid().ToString("N");

        return ($"conformance.batch-size.{run}", $"conformance.batch-time.{run}");
    }

    private static async Task _AssertAsync(
        Action<MessagingSetupBuilder> configureTransport,
        Action<IServiceCollection> configureServices,
        (string Size, string Time) destinations,
        FakeTimeProvider? clock,
        CancellationToken cancellationToken
    )
    {
        var probe = new BatchConsumeProbe();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(probe);
        if (clock is not null)
        {
            services.AddSingleton<TimeProvider>(clock);
        }

        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(SignalTopic.FromRuntimeName<SizedBatchOrder>(destinations.Size), MessageLanes.Queue);
            messaging.Message(SignalTopic.FromRuntimeName<TimedBatchOrder>(destinations.Time), MessageLanes.Queue);
            messaging.AddModule<BatchConsumeConformanceModule>();
        });
        services.AddHeadlessMessaging(setup =>
        {
            configureTransport(setup);
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Tune(BatchConsumeConformanceModule.SizeIdentity, consumer => consumer.Batch(_MaxSize, _SizeWindow));
            setup.Tune(BatchConsumeConformanceModule.TimeIdentity, consumer => consumer.Batch(_MaxSize, _TimeWindow));
        });
        configureServices(services);

        await using var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(cancellationToken);
        var queue = provider.GetRequiredService<IQueue>();
        var monitoring = provider.GetRequiredService<IDataStorage>().GetMonitoringApi();

        // given: twice the maximum size published to the size consumer
        var sized = Enumerable.Range(0, 2 * _MaxSize).Select(static index => $"sized-{index}").ToArray();
        foreach (var id in sized)
        {
            await queue.EnqueueAsync(
                SignalTopic.FromRuntimeName<SizedBatchOrder>(destinations.Size),
                new SizedBatchOrder(id),
                new QueueOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken
            );
        }

        // when: the batches close on size, long before the size consumer's window could close one
        await RequestReplyConformanceWait.UntilAsync(
            () => probe.SizedBatches.Count >= 2,
            $"two batches of {_MaxSize} reached the size consumer",
            cancellationToken
        );

        // then: two full batches that hold every message once
        probe.SizedBatches.Should().HaveCount(2);
        probe.SizedBatches.Should().AllSatisfy(static batch => batch.Should().HaveCount(_MaxSize));
        probe.SizedBatches.SelectMany(static batch => batch).Should().BeEquivalentTo(sized);

        // given: one message short of the maximum size published to the time consumer
        var timed = Enumerable.Range(0, _MaxSize - 1).Select(static index => $"timed-{index}").ToArray();
        foreach (var id in timed)
        {
            await queue.EnqueueAsync(
                SignalTopic.FromRuntimeName<TimedBatchOrder>(destinations.Time),
                new TimedBatchOrder(id),
                new QueueOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken
            );
        }

        // when: every message is admitted, the batch still waits for its window
        await _UntilStoredAsync(monitoring, destinations.Time, statusName: null, timed.Length, cancellationToken);
        probe.TimedBatches.Should().BeEmpty("a batch below its maximum size waits for its maximum wait to pass");

        // The fast tier moves its fake clock past the window. A real broker host is on the real clock, so the scenario
        // waits the window out there: the broker's timing is what a real-clock run proves, and the window is seconds.
        if (clock is not null)
        {
            // A message is stored before it joins its batch. Moving the clock between the two would close the batch
            // without the last message and leave that one in a batch whose window never ends.
            var dispatcher = (Dispatcher)provider.GetRequiredService<IDispatcher>();
            await RequestReplyConformanceWait.UntilAsync(
                () =>
                    dispatcher.BatchBuffered(MessageLane.Queue, BatchConsumeConformanceModule.TimeIdentity)
                    == timed.Length,
                $"all {timed.Length} messages joined the time consumer's batch",
                cancellationToken
            );
            clock.Advance(_TimeWindow);
        }

        // then: the window closes one batch holding every message
        await RequestReplyConformanceWait.UntilAsync(
            () => !probe.TimedBatches.IsEmpty,
            $"the time consumer's batch closed once its {_TimeWindow} maximum wait passed",
            cancellationToken
        );
        probe.TimedBatches.Should().ContainSingle().Which.Should().BeEquivalentTo(timed);

        // and: every message settled once and ran once, across both consumers
        await _UntilStoredAsync(monitoring, destinations.Size, StatusName.Succeeded, sized.Length, cancellationToken);
        await _UntilStoredAsync(monitoring, destinations.Time, StatusName.Succeeded, timed.Length, cancellationToken);
        probe.SizedBatches.Should().HaveCount(2, "no message of the size consumer ran a second time");
        probe.TimedBatches.Should().ContainSingle("no message of the time consumer ran a second time");
        probe.Handled.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(sized.Concat(timed));
    }

    private static Task _UntilStoredAsync(
        IMonitoringApi monitoring,
        string destination,
        StatusName? statusName,
        int count,
        CancellationToken cancellationToken
    )
    {
        return RequestReplyConformanceWait.UntilAsync(
            async token =>
            {
                var page = await monitoring.GetMessagesAsync(
                    new MessageQuery
                    {
                        MessageType = MessageType.Subscribe,
                        Name = destination,
                        Lane = MessageLane.Queue,
                        StatusName = statusName,
                        PageSize = count * 2,
                    },
                    token
                );

                return page.Items.Count == count;
            },
            $"{count} messages of {destination} are stored{(statusName is null ? "" : $" as {statusName}")}",
            cancellationToken
        );
    }
}

internal sealed record SizedBatchOrder(string Id);

internal sealed record TimedBatchOrder(string Id);

/// <summary>Every batch each consumer received, as the ids of its messages, and every id handled.</summary>
internal sealed class BatchConsumeProbe
{
    private readonly ConcurrentQueue<string> _handled = new();

    public ConcurrentQueue<string[]> SizedBatches { get; } = new();

    public ConcurrentQueue<string[]> TimedBatches { get; } = new();

    public IReadOnlyList<string> Handled => [.. _handled];

    public void Record(ConcurrentQueue<string[]> batches, string[] ids)
    {
        foreach (var id in ids)
        {
            _handled.Enqueue(id);
        }

        batches.Enqueue(ids);
    }
}

internal sealed class SizedBatchOrderConsumer(BatchConsumeProbe probe) : IConsumeBatch<SizedBatchOrder>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<SizedBatchOrder> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record(probe.SizedBatches, [.. context.Messages.Select(static message => message.Message.Id)]);

        return ValueTask.FromResult(Result.Success);
    }
}

internal sealed class TimedBatchOrderConsumer(BatchConsumeProbe probe) : IConsumeBatch<TimedBatchOrder>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<TimedBatchOrder> context,
        CancellationToken cancellationToken
    )
    {
        probe.Record(probe.TimedBatches, [.. context.Messages.Select(static message => message.Message.Id)]);

        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>
/// What the source generator emits for the consumers above, written out because the harness assembly does not run the
/// generator.
/// </summary>
internal sealed class BatchConsumeConformanceModule : IMessagingModule
{
    public const string SizeIdentity = "conformance.batch-consume.by-size";

    public const string TimeIdentity = "conformance.batch-consume.by-time";

    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddQueueBatchConsumer<SizedBatchOrderConsumer, SizedBatchOrder>(
            SizeIdentity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<SizedBatchOrderConsumer>(services)
                    .ConsumeAsync((ConsumeBatchContext<SizedBatchOrder>)context, cancellationToken)
        );
        catalog.AddQueueBatchConsumer<TimedBatchOrderConsumer, TimedBatchOrder>(
            TimeIdentity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<TimedBatchOrderConsumer>(services)
                    .ConsumeAsync((ConsumeBatchContext<TimedBatchOrder>)context, cancellationToken)
        );
    }
}
