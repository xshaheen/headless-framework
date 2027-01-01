// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using Headless;
using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.InMemory;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class InMemoryCultureFlowTests : TestBase
{
    [Fact]
    public async Task should_propagate_ambient_split_culture_through_bus_queue_every_instance_and_runtime_subscriptions()
    {
        // given
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var host = await _StartHostAsync(transport);
        var probe = host.GetRequiredService<CultureFlowProbe>();
        var bus = host.GetRequiredService<IBus>();
        var queue = host.GetRequiredService<IQueue>();
        var runtimeSubscriber = host.GetRequiredService<IRuntimeSubscriber>();

        var runtimeObserved = new TaskCompletionSource<CultureSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var runtimeHandle = await runtimeSubscriber.SubscribeAsync<LocalizedEvent>(
            LocalizedEvent.Topic,
            (ctx, _, _) =>
            {
                runtimeObserved.TrySetResult(
                    new CultureSnapshot(
                        ctx.Message.Key,
                        CultureInfo.CurrentCulture.Name,
                        CultureInfo.CurrentUICulture.Name,
                        ctx.Culture,
                        ctx.UICulture,
                        LocaleCulture: null,
                        LocaleUICulture: null
                    )
                );
                return ValueTask.FromResult(Result.Success);
            },
            new RuntimeSubscriptionOptions { HandlerId = "culture.runtime" },
            AbortToken
        );

        // when
        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            await bus.PublishAsync(
                LocalizedEvent.Topic,
                new LocalizedEvent("bus-ambient"),
                cancellationToken: AbortToken
            );
            await queue.EnqueueAsync(
                LocalizedCommand.Topic,
                new LocalizedCommand("queue-ambient"),
                cancellationToken: AbortToken
            );
        }

        var busSnapshot = await probe.WaitForBusAsync("bus-ambient", AbortToken);
        var everyInstanceSnapshot = await probe.WaitForEveryInstanceAsync("bus-ambient", AbortToken);
        var queueSnapshot = await probe.WaitForQueueAsync("queue-ambient", AbortToken);
        var runtimeSnapshot = await runtimeObserved.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        foreach (var snapshot in new[] { busSnapshot, everyInstanceSnapshot, queueSnapshot, runtimeSnapshot })
        {
            snapshot.CurrentCulture.Should().Be("fr-FR");
            snapshot.CurrentUICulture.Should().Be("ar-EG");
            snapshot.ContextCulture.Should().Be("fr-FR");
            snapshot.ContextUICulture.Should().Be("ar-EG");
        }

        busSnapshot.LocaleCulture.Should().Be("fr-FR");
        busSnapshot.LocaleUICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task should_propagate_culture_through_request_reply_for_ambient_and_explicit_request_options()
    {
        // given
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var host = await _StartHostAsync(transport);
        var client = host.GetRequiredService<IRequestClient>();

        // when
        CultureReply ambientReply;
        CultureReply overrideReply;
        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            ambientReply = (
                await client.RequestAsync<EchoCultureRequest, CultureReply>(
                    EchoCultureRequest.Topic,
                    new EchoCultureRequest("ambient"),
                    new RequestOptions { Timeout = TimeSpan.FromSeconds(10) },
                    AbortToken
                )
            ).GetValueOrThrow();

            overrideReply = (
                await client.RequestAsync<EchoCultureRequest, CultureReply>(
                    EchoCultureRequest.Topic,
                    new EchoCultureRequest("override"),
                    new RequestOptions
                    {
                        Timeout = TimeSpan.FromSeconds(10),
                        Culture = "de-DE",
                        UICulture = "es-ES",
                    },
                    AbortToken
                )
            ).GetValueOrThrow();
        }

        // then
        ambientReply.CurrentCulture.Should().Be("fr-FR");
        ambientReply.CurrentUICulture.Should().Be("ar-EG");
        ambientReply.ContextCulture.Should().Be("fr-FR");
        ambientReply.ContextUICulture.Should().Be("ar-EG");

        overrideReply.CurrentCulture.Should().Be("de-DE");
        overrideReply.CurrentUICulture.Should().Be("es-ES");
        overrideReply.ContextCulture.Should().Be("de-DE");
        overrideReply.ContextUICulture.Should().Be("es-ES");
    }

    [Fact]
    public async Task should_propagate_culture_across_callbacks_and_preserve_on_retries()
    {
        // given
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var host = await _StartHostAsync(transport);
        var probe = host.GetRequiredService<CultureFlowProbe>();
        var bus = host.GetRequiredService<IBus>();

        // when
        using (CultureHelper.Use("es-ES", "ar-EG"))
        {
            await bus.PublishAsync(
                FlakyCallbackTrigger.Topic,
                new FlakyCallbackTrigger("cb-1"),
                new PublishOptions { CallbackName = "culture.callback.reply" },
                AbortToken
            );
        }

        var callbackSnapshot = await probe.WaitForCallbackAsync("cb-1", AbortToken);

        // then — first attempt failed, immediate retry succeeded, and callback inherited the same split culture
        probe.FlakyAttempts.Should().HaveCount(2);
        probe
            .FlakyAttempts.Should()
            .AllSatisfy(attempt =>
            {
                attempt.CurrentCulture.Should().Be("es-ES");
                attempt.CurrentUICulture.Should().Be("ar-EG");
            });
        callbackSnapshot.CurrentCulture.Should().Be("es-ES");
        callbackSnapshot.CurrentUICulture.Should().Be("ar-EG");
        callbackSnapshot.ContextCulture.Should().Be("es-ES");
        callbackSnapshot.ContextUICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task should_keep_batches_unsplit_across_cultures_and_expose_per_member_culture_on_consume_context()
    {
        // given
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var host = await _StartHostAsync(transport);
        var probe = host.GetRequiredService<CultureFlowProbe>();
        var bus = host.GetRequiredService<IBus>();

        // when — publish two items with different cultures; both must land in the same batch (or with intact member cultures)
        await bus.PublishAsync(
            BatchCultureItem.Topic,
            new BatchCultureItem("item-1"),
            new PublishOptionsBuilder().WithCulture("fr-FR", "ar-EG").Build(),
            AbortToken
        );
        await bus.PublishAsync(
            BatchCultureItem.Topic,
            new BatchCultureItem("item-2"),
            new PublishOptionsBuilder().WithCulture("de-DE").Build(),
            AbortToken
        );

        var items = await probe.WaitForBatchItemsAsync(2, AbortToken);

        // then — both distinct cultures arrived in a single unsplit batch invocation
        probe.BatchSizes.Should().ContainSingle().Which.Should().Be(2);
        items.Should().ContainSingle(x => x.Key == "item-1" && x.Culture == "fr-FR" && x.UICulture == "ar-EG");
        items.Should().ContainSingle(x => x.Key == "item-2" && x.Culture == "de-DE" && x.UICulture == "de-DE");
    }

    private static async Task<ServiceProvider> _StartHostAsync(MemoryQueue transport)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ICurrentLocale, CurrentCultureCurrentLocale>();
        services.AddSingleton<CultureFlowProbe>();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(LocalizedEvent.Topic, MessageLanes.Bus);
            messaging.Message(LocalizedCommand.Topic, MessageLanes.Queue);
            messaging.Message(EchoCultureRequest.Topic, MessageLanes.Queue);
            messaging.Message(CultureReply.Topic, MessageLanes.Queue);
            messaging.Message(FlakyCallbackTrigger.Topic, MessageLanes.Bus);
            messaging.Message(FlakyCallbackReply.Topic, MessageLanes.Bus);
            messaging.Message(BatchCultureItem.Topic, MessageLanes.Bus);
            messaging.AddModule<CultureFlowModule>();
            messaging.Tune("culture.batch", c => c.Batch(2, TimeSpan.FromSeconds(5)));
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.AddRequestReply();
        });
        services.AddSingleton(transport);

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }
}

public sealed record LocalizedEvent(string Key)
{
    public static readonly SignalTopic<LocalizedEvent> Topic = new("culture.localized.event");
}

public sealed record LocalizedCommand(string Key)
{
    public static readonly SignalTopic<LocalizedCommand> Topic = new("culture.localized.command");
}

public sealed record EchoCultureRequest(string Key)
{
    public static readonly SignalTopic<EchoCultureRequest> Topic = new("culture.echo.request");
}

public sealed record CultureReply(
    string CurrentCulture,
    string CurrentUICulture,
    string? ContextCulture,
    string? ContextUICulture
)
{
    public static readonly SignalTopic<CultureReply> Topic = new("culture.echo.reply");
}

public sealed record FlakyCallbackTrigger(string Key)
{
    public static readonly SignalTopic<FlakyCallbackTrigger> Topic = new("culture.callback.trigger");
}

public sealed record FlakyCallbackReply(string Key)
{
    public static readonly SignalTopic<FlakyCallbackReply> Topic = new("culture.callback.reply");
}

public sealed record BatchCultureItem(string Key)
{
    public static readonly SignalTopic<BatchCultureItem> Topic = new("culture.batch.item");
}

public sealed record CultureSnapshot(
    string Key,
    string CurrentCulture,
    string CurrentUICulture,
    string? ContextCulture,
    string? ContextUICulture,
    string? LocaleCulture,
    string? LocaleUICulture
);

public sealed record BatchMemberCulture(string Key, string? Culture, string? UICulture);

public sealed class CultureFlowProbe
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CultureSnapshot>> _bus = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CultureSnapshot>> _everyInstance = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CultureSnapshot>> _queue = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CultureSnapshot>> _callback = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentQueue<BatchMemberCulture> _batchItems = new();
    private readonly Lock _batchLock = new();
    private TaskCompletionSource? _batchWaiter;
    private int _batchTargetCount;
    private int _flakyFailures;

    public ConcurrentQueue<CultureSnapshot> FlakyAttempts { get; } = new();

    public ConcurrentQueue<int> BatchSizes { get; } = new();

    public bool ShouldFailFlakyOnce() => Interlocked.Increment(ref _flakyFailures) == 1;

    public void RecordBus(CultureSnapshot snapshot) =>
        _bus.GetOrAdd(snapshot.Key, _ => _NewTcs()).TrySetResult(snapshot);

    public void RecordEveryInstance(CultureSnapshot snapshot) =>
        _everyInstance.GetOrAdd(snapshot.Key, _ => _NewTcs()).TrySetResult(snapshot);

    public void RecordQueue(CultureSnapshot snapshot) =>
        _queue.GetOrAdd(snapshot.Key, _ => _NewTcs()).TrySetResult(snapshot);

    public void RecordCallback(CultureSnapshot snapshot) =>
        _callback.GetOrAdd(snapshot.Key, _ => _NewTcs()).TrySetResult(snapshot);

    public void RecordBatchItem(BatchMemberCulture item)
    {
        _batchItems.Enqueue(item);
        lock (_batchLock)
        {
            if (_batchWaiter is not null && _batchItems.Count >= _batchTargetCount)
            {
                _batchWaiter.TrySetResult();
            }
        }
    }

    public Task<CultureSnapshot> WaitForBusAsync(string key, CancellationToken ct) =>
        _bus.GetOrAdd(key, _ => _NewTcs()).Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

    public Task<CultureSnapshot> WaitForEveryInstanceAsync(string key, CancellationToken ct) =>
        _everyInstance.GetOrAdd(key, _ => _NewTcs()).Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

    public Task<CultureSnapshot> WaitForQueueAsync(string key, CancellationToken ct) =>
        _queue.GetOrAdd(key, _ => _NewTcs()).Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

    public Task<CultureSnapshot> WaitForCallbackAsync(string key, CancellationToken ct) =>
        _callback.GetOrAdd(key, _ => _NewTcs()).Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

    public async Task<IReadOnlyList<BatchMemberCulture>> WaitForBatchItemsAsync(int count, CancellationToken ct)
    {
        TaskCompletionSource waiter;
        lock (_batchLock)
        {
            if (_batchItems.Count >= count)
            {
                return [.. _batchItems];
            }

            _batchTargetCount = count;
            _batchWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = _batchWaiter;
        }

        await waiter.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        return [.. _batchItems];
    }

    private static TaskCompletionSource<CultureSnapshot> _NewTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class LocalizedBusConsumer(CultureFlowProbe probe, ICurrentLocale currentLocale)
    : IConsume<LocalizedEvent>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<LocalizedEvent> context, CancellationToken cancellationToken)
    {
        probe.RecordBus(
            new CultureSnapshot(
                context.Message.Key,
                CultureInfo.CurrentCulture.Name,
                CultureInfo.CurrentUICulture.Name,
                context.Culture,
                context.UICulture,
                currentLocale.LocaleCulture.Name,
                currentLocale.UICulture.Name
            )
        );
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class LocalizedEveryInstanceConsumer(CultureFlowProbe probe) : IConsume<LocalizedEvent>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<LocalizedEvent> context, CancellationToken cancellationToken)
    {
        probe.RecordEveryInstance(
            new CultureSnapshot(
                context.Message.Key,
                CultureInfo.CurrentCulture.Name,
                CultureInfo.CurrentUICulture.Name,
                context.Culture,
                context.UICulture,
                LocaleCulture: null,
                LocaleUICulture: null
            )
        );
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class LocalizedQueueConsumer(CultureFlowProbe probe) : IConsume<LocalizedCommand>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<LocalizedCommand> context, CancellationToken cancellationToken)
    {
        probe.RecordQueue(
            new CultureSnapshot(
                context.Message.Key,
                CultureInfo.CurrentCulture.Name,
                CultureInfo.CurrentUICulture.Name,
                context.Culture,
                context.UICulture,
                LocaleCulture: null,
                LocaleUICulture: null
            )
        );
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class EchoCultureResponder : IRespond<EchoCultureRequest, CultureReply>
{
    public ValueTask<Result<CultureReply>> RespondAsync(
        ConsumeContext<EchoCultureRequest> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult<Result<CultureReply>>(
            new CultureReply(
                CultureInfo.CurrentCulture.Name,
                CultureInfo.CurrentUICulture.Name,
                context.Culture,
                context.UICulture
            )
        );
    }
}

public sealed class FlakyCallbackConsumer(CultureFlowProbe probe) : IConsume<FlakyCallbackTrigger>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<FlakyCallbackTrigger> context,
        CancellationToken cancellationToken
    )
    {
        probe.FlakyAttempts.Enqueue(
            new CultureSnapshot(
                context.Message.Key,
                CultureInfo.CurrentCulture.Name,
                CultureInfo.CurrentUICulture.Name,
                context.Culture,
                context.UICulture,
                LocaleCulture: null,
                LocaleUICulture: null
            )
        );

        if (probe.ShouldFailFlakyOnce())
        {
            throw new InvalidOperationException("transient failure");
        }

        context.SetResponse(new FlakyCallbackReply(context.Message.Key));
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class FlakyCallbackReplyConsumer(CultureFlowProbe probe) : IConsume<FlakyCallbackReply>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<FlakyCallbackReply> context,
        CancellationToken cancellationToken
    )
    {
        probe.RecordCallback(
            new CultureSnapshot(
                context.Message.Key,
                CultureInfo.CurrentCulture.Name,
                CultureInfo.CurrentUICulture.Name,
                context.Culture,
                context.UICulture,
                LocaleCulture: null,
                LocaleUICulture: null
            )
        );
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class BatchCultureConsumer(CultureFlowProbe probe) : IConsumeBatch<BatchCultureItem>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchCultureItem> context,
        CancellationToken cancellationToken
    )
    {
        probe.BatchSizes.Enqueue(context.Messages.Count);
        foreach (var member in context.Messages)
        {
            probe.RecordBatchItem(new BatchMemberCulture(member.Message.Key, member.Culture, member.UICulture));
        }

        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class CultureFlowModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(LocalizedEvent.Topic);
        catalog.AddTopic(LocalizedCommand.Topic);
        catalog.AddTopic(EchoCultureRequest.Topic);
        catalog.AddTopic(FlakyCallbackTrigger.Topic);
        catalog.AddTopic(FlakyCallbackReply.Topic);
        catalog.AddTopic(BatchCultureItem.Topic);

        catalog.AddBusConsumer<LocalizedBusConsumer, LocalizedEvent>(
            "culture.bus",
            everyInstance: false,
            _Dispatch<LocalizedBusConsumer, LocalizedEvent>()
        );
        catalog.AddBusConsumer<LocalizedEveryInstanceConsumer, LocalizedEvent>(
            "culture.every-instance",
            everyInstance: true,
            _Dispatch<LocalizedEveryInstanceConsumer, LocalizedEvent>()
        );
        catalog.AddQueueConsumer<LocalizedQueueConsumer, LocalizedCommand>(
            "culture.queue",
            _Dispatch<LocalizedQueueConsumer, LocalizedCommand>()
        );
        catalog.AddQueueResponder<EchoCultureResponder, EchoCultureRequest, CultureReply>(
            "culture.responder",
            static async (services, context, cancellationToken) =>
            {
                var reply = await ActivatorUtilities
                    .CreateInstance<EchoCultureResponder>(services)
                    .RespondAsync((ConsumeContext<EchoCultureRequest>)context, cancellationToken)
                    .ConfigureAwait(false);
                return context.RecordReply(reply);
            }
        );
        catalog.AddBusConsumer<FlakyCallbackConsumer, FlakyCallbackTrigger>(
            "culture.callback.trigger",
            everyInstance: false,
            _Dispatch<FlakyCallbackConsumer, FlakyCallbackTrigger>()
        );
        catalog.AddBusConsumer<FlakyCallbackReplyConsumer, FlakyCallbackReply>(
            "culture.callback.reply",
            everyInstance: false,
            _Dispatch<FlakyCallbackReplyConsumer, FlakyCallbackReply>()
        );
        catalog.AddBusBatchConsumer<BatchCultureConsumer, BatchCultureItem>(
            "culture.batch",
            everyInstance: false,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<BatchCultureConsumer>(services)
                    .ConsumeAsync((ConsumeBatchContext<BatchCultureItem>)context, cancellationToken)
        );
    }

    private static MessageConsumerDispatch _Dispatch<TConsumer, TMessage>()
        where TConsumer : class, IConsume<TMessage>
        where TMessage : class =>
        static (services, context, cancellationToken) =>
            ActivatorUtilities
                .CreateInstance<TConsumer>(services)
                .ConsumeAsync((ConsumeContext<TMessage>)context, cancellationToken);
}
