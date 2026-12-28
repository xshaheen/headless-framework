// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using Tests.Consume;
using Tests.Simulation;

namespace Tests.Diagnostics;

/// <summary>
/// The span a batch consumer's handler call emits, through the real batch executor on the simulated broker and store:
/// one root span per call that links every member's trace, its size and why it closed, an event per failed member, and
/// metrics that never carry a message or tenant id.
/// </summary>
public sealed class BatchConsumeTelemetryTests : TestBase
{
    private const string _BatchSpan = "message.consume.batch";

    private const string _TestSourceName = "Tests.BatchConsumeTelemetry";

    private static readonly ActivitySource _TestSource = new(_TestSourceName);
    private static readonly TimeSpan _MaxWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _RetryDelay = TimeSpan.FromSeconds(5);

    private readonly BatchExecutionProbe _probe = new();

    // Process-wide listeners hear spans of tests running in parallel, so each test keeps only the spans that link its own
    // publishers' traces.
    private readonly ConcurrentBag<Activity> _stopped = [];

    public BatchConsumeTelemetryTests()
    {
        // The app's OpenTelemetry setup normally assigns the W3C propagator; no SDK provider is built here.
        Sdk.SetDefaultTextMapPropagator(
            new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()])
        );
    }

    [Fact]
    public async Task should_emit_one_root_span_per_batch_linking_every_member_with_its_count_and_completion()
    {
        // given
        using var listener = _StartActivityListener();
        await using var host = await _StartAsync(maxSize: 3);
        var ids = _Ids(3);

        // when
        var traces = await _EnqueueTracedAsync(host, ids);
        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);

        // then
        var span = _BatchSpansOf(traces).Should().ContainSingle().Subject;
        span.Kind.Should().Be(ActivityKind.Consumer);
        span.ParentSpanId.Should().Be(default(ActivitySpanId));
        span.DisplayName.Should().Be("process " + BatchExecutionOrder.Name);
        span.Links.Select(static link => link.Context.TraceId).Should().BeEquivalentTo(traces);
        span.GetTagItem("messaging.batch.message_count").Should().Be(3);
        span.GetTagItem(MessagingTags.BatchCompletion).Should().Be("size");
        span.GetTagItem("messaging.operation.name").Should().Be("process");
        span.GetTagItem("messaging.consumer.group.name").Should().Be(BatchExecutionConsumer.Identity);
        span.GetTagItem("messaging.message.id").Should().BeNull();
        span.Status.Should().Be(ActivityStatusCode.Unset);
        span.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task should_add_an_event_with_the_message_id_per_failed_member_and_keep_ids_off_every_metric()
    {
        // given
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var ids = _Ids(3);
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        using var listener = _StartActivityListener();
        var measurements = new ConcurrentBag<(string Instrument, KeyValuePair<string, object?>[] Tags)>();
        using var meterListener = _StartMeterListener(measurements);
        await using var host = await _StartAsync(maxSize: 3, configureServices: static services =>
            new MessagingBuilder(services).AddTenantPropagationServices()
        );

        // when
        IReadOnlyList<ActivityTraceId> traces;
        using (host.GetRequiredService<ICurrentTenant>().Change(tenant))
        {
            traces = await _EnqueueTracedAsync(host, ids);
        }

        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);

        // then: one exception event, on the failed member's id, and a partial failure leaves the span unerrored
        var span = _BatchSpansOf(traces).Should().ContainSingle().Subject;
        var failed = span.Events.Should().ContainSingle().Subject;
        failed.Name.Should().Be("exception");
        failed.Tags.Should().Contain(new KeyValuePair<string, object?>("messaging.message.id", ids[1]));
        failed
            .Tags.Should()
            .Contain(new KeyValuePair<string, object?>("exception.type", typeof(TimeoutException).FullName));
        span.Status.Should().Be(ActivityStatusCode.Unset);
        span.GetTagItem(TenantTelemetryOptions.DefaultAttributeName).Should().Be(tenant);

        // then: the call is measured, and no measurement taken anywhere carries a member's id or the tenant
        measurements
            .Should()
            .Contain(measurement =>
                measurement.Instrument == "messaging.process.duration"
                && measurement.Tags.Any(tag =>
                    tag.Key == "messaging.consumer.group.name"
                    && (tag.Value as string) == BatchExecutionConsumer.Identity
                )
            );
        string[] forbidden = [.. ids, tenant];
        var leaked = measurements
            .SelectMany(static measurement => measurement.Tags)
            .Where(tag => tag.Value is string value && forbidden.Contains(value, StringComparer.Ordinal))
            .ToList();
        leaked.Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_a_thrown_batch_span_and_leave_the_completion_off_a_retried_member()
    {
        // given: the first call throws; each member then retries alone and succeeds
        _probe.Behavior = static (_, number, _) =>
            number == 1 ? throw new TimeoutException("dependency timed out") : ValueTask.CompletedTask;
        using var listener = _StartActivityListener();
        await using var host = await _StartAsync(maxSize: 2);
        var ids = _Ids(2);

        // when
        var traces = await _EnqueueTracedAsync(host, ids);
        await host.WithinBoundAsync(_Executor(host).WhenFinishedAsync(1), AbortToken);
        await host.RunRetryPickupsUntilAsync(_Executor(host).WhenFinishedAsync(3), polls: 20, AbortToken);

        // then: the thrown call is one failed span over both members
        var spans = _BatchSpansOf(traces);
        spans.Should().HaveCount(3);
        var thrown = spans.Should().ContainSingle(static span => span.Status == ActivityStatusCode.Error).Subject;
        thrown.Links.Select(static link => link.Context.TraceId).Should().BeEquivalentTo(traces);
        thrown.GetTagItem("messaging.batch.message_count").Should().Be(2);
        thrown.Status.Should().Be(ActivityStatusCode.Error);
        thrown.GetTagItem("error.type").Should().Be(typeof(TimeoutException).FullName);
        thrown.GetTagItem(MessagingTags.BatchCompletion).Should().Be("size");

        // then: each retry is a batch of one that no window closed, so it names no completion
        var retries = spans.Where(span => !ReferenceEquals(span, thrown)).ToList();
        retries.Should().HaveCount(2);
        retries.Should().OnlyContain(static span => span.GetTagItem(MessagingTags.BatchCompletion) == null);
        retries.Should().OnlyContain(static span => Equals(span.GetTagItem("messaging.batch.message_count"), 1));
        retries.Should().OnlyContain(static span => span.Status == ActivityStatusCode.Unset);
        retries
            .SelectMany(static span => span.Links)
            .Select(static link => link.Context.TraceId)
            .Should()
            .BeEquivalentTo(traces);
    }

    [Fact]
    public async Task should_report_named_transport_messaging_system_on_batch_consume_span_and_metric()
    {
        // given: SimulationHost's default transport is "simulator"; named transport "partner" is "in_memory"
        const string partner = "partner";
        using var listener = _StartActivityListener();
        var measurements = new ConcurrentBag<(string Instrument, KeyValuePair<string, object?>[] Tags)>();
        using var meterListener = _StartMeterListener(measurements);

        await using var host = await SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<BatchExecutionModule>();
                setup.AddTransport(partner).UseInMemory();
                setup.Tune(BatchExecutionConsumer.Identity, consumer => consumer.Transport(partner).Batch(2, _MaxWait));
            },
            services =>
            {
                services.AddSingleton(_probe);
                services.AddSingleton<BatchSubscribeExecutor>();
                services.AddSingleton<SettledBatchSignal>();
                services.AddSingleton<IConsumeBatchExecutor>(static sp => sp.GetRequiredService<SettledBatchSignal>());
                services.ConfigureMessaging(messaging =>
                    messaging.Message(BatchExecutionOrder.Topic, MessageLanes.Queue)
                );
            },
            broker: null,
            AbortToken
        );

        var ids = _Ids(2);
        var storage = host.GetRequiredService<Headless.Messaging.Persistence.IDataStorage>();
        var serializer = host.GetRequiredService<IMessageSerializer>();
        var matcher = host.GetRequiredService<MethodMatcherCache>();
        var descriptor = matcher
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(static list => list)
            .Single(static d =>
                string.Equals(d.ResolvedConsumerIdentity, BatchExecutionConsumer.Identity, StringComparison.Ordinal)
            );
        descriptor.TransportName.Should().Be(partner);

        var traces = new List<ActivityTraceId>(ids.Length);
        var rows = new List<MediumMessage>(ids.Length);
        foreach (var id in ids)
        {
            using var publisher = _TestSource.StartActivity("publish order", ActivityKind.Producer);
            publisher.Should().NotBeNull();
            traces.Add(publisher!.TraceId);

            var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id,
                [Headers.MessageName] = BatchExecutionOrder.Name,
                [Headers.ConsumerIdentity] = BatchExecutionConsumer.Identity,
                [Headers.TraceParent] = $"00-{publisher.TraceId.ToHexString()}-{publisher.SpanId.ToHexString()}-01",
            };
            var origin = new Message(headers, new BatchExecutionOrder(id));
            var content = serializer.Serialize(origin);
            var stored = await storage.StoreReceivedMessageAsync(
                BatchExecutionOrder.Name,
                BatchExecutionConsumer.Identity,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = origin,
                    Content = content,
                    Lane = MessageLane.Queue,
                },
                AbortToken
            );
            rows.Add(stored);
        }

        // when
        await host.GetRequiredService<BatchSubscribeExecutor>()
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                AbortToken
            );

        // then
        var span = _BatchSpansOf(traces).Should().ContainSingle().Subject;
        span.GetTagItem("messaging.system").Should().Be("in_memory");

        measurements
            .Should()
            .Contain(m =>
                string.Equals(m.Instrument, MessagingMetrics.ProcessDurationName, StringComparison.Ordinal)
                && m.Tags.Any(t =>
                    string.Equals(t.Key, "messaging.consumer.group.name", StringComparison.Ordinal)
                    && string.Equals(t.Value as string, BatchExecutionConsumer.Identity, StringComparison.Ordinal)
                )
                && m.Tags.Any(t =>
                    string.Equals(t.Key, "messaging.system", StringComparison.Ordinal)
                    && string.Equals(t.Value as string, "in_memory", StringComparison.Ordinal)
                )
            );
    }

    private Task<SimulationHost> _StartAsync(int maxSize, Action<IServiceCollection>? configureServices = null)
    {
        return SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<BatchExecutionModule>();
                setup.Options.RetryProcessor.AdaptivePolling = false;
                setup.Options.RetryProcessor.BaseInterval = PipelineHosts.PollInterval;
                setup.Tune(BatchExecutionConsumer.Identity, consumer =>
                    consumer
                        .Batch(maxSize, _MaxWait)
                        .FailurePolicy(policy => policy.Delayed(1, _RetryDelay, _RetryDelay))
                );
            },
            services =>
            {
                services.AddSingleton(_probe);
                services.AddSingleton<BatchSubscribeExecutor>();
                services.AddSingleton<SettledBatchSignal>();
                services.AddSingleton<IConsumeBatchExecutor>(static sp => sp.GetRequiredService<SettledBatchSignal>());
                services.ConfigureMessaging(messaging =>
                    messaging.Message(BatchExecutionOrder.Topic, MessageLanes.Queue)
                );
                configureServices?.Invoke(services);
            },
            broker: null,
            AbortToken
        );
    }

    // Unique per test, so a parallel test's spans and measurements can never match them.
    private static string[] _Ids(int count)
    {
        var run = Guid.NewGuid().ToString("N");
        return [.. Enumerable.Range(1, count).Select(i => $"{run}-{i}")];
    }

    /// <summary>Enqueues each message under a trace of its own; returns those traces in message order.</summary>
    private static async Task<IReadOnlyList<ActivityTraceId>> _EnqueueTracedAsync(
        SimulationHost host,
        IReadOnlyList<string> ids
    )
    {
        var traces = new List<ActivityTraceId>(ids.Count);
        foreach (var id in ids)
        {
            using var publisher = _TestSource.StartActivity("publish order", ActivityKind.Producer);
            publisher.Should().NotBeNull();
            traces.Add(publisher!.TraceId);

            await using var scope = host.Services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<IQueue>()
                .EnqueueAsync(
                    BatchExecutionOrder.Topic,
                    new BatchExecutionOrder(id),
                    new QueueOptions { MessageId = id },
                    AbortToken
                );
        }

        return traces;
    }

    private List<Activity> _BatchSpansOf(IReadOnlyList<ActivityTraceId> traces) =>
        [
            .. _stopped.Where(span =>
                string.Equals(span.OperationName, _BatchSpan, StringComparison.Ordinal)
                && span.Links.Any()
                && span.Links.All(link => traces.Contains(link.Context.TraceId))
            ),
        ];

    private static SettledBatchSignal _Executor(SimulationHost host) => host.GetRequiredService<SettledBatchSignal>();

    private ActivityListener _StartActivityListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal)
                // By name: matching the instance would read the static field inside the listener registration that its
                // first read creates, and the new source would miss the listener.
                || string.Equals(source.Name, _TestSourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Add,
        };

        ActivitySource.AddActivityListener(listener);

        return listener;
    }

    private static System.Diagnostics.Metrics.MeterListener _StartMeterListener(
        ConcurrentBag<(string Instrument, KeyValuePair<string, object?>[] Tags)> captured
    )
    {
        var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = static (instrument, l) =>
            {
                if (string.Equals(instrument.Meter.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };

        listener.SetMeasurementEventCallback<long>(
            (instrument, _, tags, _) => captured.Add((instrument.Name, tags.ToArray()))
        );
        listener.SetMeasurementEventCallback<int>(
            (instrument, _, tags, _) => captured.Add((instrument.Name, tags.ToArray()))
        );
        listener.SetMeasurementEventCallback<double>(
            (instrument, _, tags, _) => captured.Add((instrument.Name, tags.ToArray()))
        );
        listener.Start();

        return listener;
    }
}
