// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Testing;
using Headless.Messaging.Testing.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class RecordingInfrastructureTests : TestBase
{
    private static readonly ReadOnlyMemory<byte> _NonEmptyBody = new byte[] { 1 };

    private readonly List<IAsyncDisposable> _disposables = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var disposable in _disposables)
        {
            await disposable.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // RecordingBusTransport
    // ═══════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData("id-42", "my-messageName", "corr-99")]
    [InlineData("msg-1", "test-messageName", null)]
    public async Task recording_bus_transport_forwards_and_records_published_metadata(
        string id,
        string name,
        string? correlationId
    )
    {
        var (store, inner, transport) = _CreateTransport();

        await transport.SendAsync(_TransportMessage(id, name, correlationId), AbortToken);

        await inner.ReceivedWithAnyArgs(1).SendAsync(default, AbortToken);
        store.Consumed.Should().BeEmpty();
        store.Faulted.Should().BeEmpty();
        var recorded = store.Published.Should().ContainSingle().Subject;
        recorded.MessageId.Should().Be(id);
        recorded.MessageName.Should().Be(name);
        recorded.CorrelationId.Should().Be(correlationId);
    }

    [Fact]
    public async Task recording_bus_transport_does_not_record_on_failure()
    {
        var (store, _, transport) = _CreateTransport(OperateResult.Failed(new Exception("broker error")));

        await transport.SendAsync(_TransportMessage(), AbortToken);

        store.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task recording_bus_transport_deserializes_body_when_type_header_present()
    {
        var payload = new SimplePayload { Value = "hello" };
        var headers = _BaseHeaders(typeName: typeof(SimplePayload).AssemblyQualifiedName);
        var body = new ReadOnlyMemory<byte>(JsonSerializer.SerializeToUtf8Bytes(payload));
        var (store, _, transport) = _CreateTransport(serializer: _Serializer(new Message(headers, payload)));

        await transport.SendAsync(new TransportMessage(headers, body), AbortToken);

        var recorded = store.Published.Should().ContainSingle().Subject;
        recorded.MessageType.Should().Be<SimplePayload>();
        recorded.Message.Should().BeOfType<SimplePayload>().Which.Value.Should().Be("hello");
    }

    [Theory]
    [InlineData("Nonexistent.Type, NonexistentAssembly", false)]
    [InlineData(null, true)]
    public async Task recording_bus_transport_falls_back_to_transport_message_on_unresolvable_or_throwing_deserialization(
        string? typeName,
        bool throwOnDeserialize
    )
    {
        var serializer = throwOnDeserialize
            ? _Serializer(failure: new InvalidOperationException("serializer exploded"))
            : null;
        var (store, _, transport) = _CreateTransport(serializer: serializer);

        await transport.SendAsync(
            _TransportMessage(typeName: typeName ?? typeof(SimplePayload).AssemblyQualifiedName!, body: _NonEmptyBody),
            AbortToken
        );

        var recorded = store.Published.Should().ContainSingle().Subject;
        recorded.MessageType.Should().Be<TransportMessage>();
        recorded.Message.Should().BeOfType<TransportMessage>();
    }

    [Fact]
    public async Task recording_bus_transport_sets_timestamp_to_utc_now()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var (store, _, transport) = _CreateTransport(store: new MessageObservationStore(clock));

        await transport.SendAsync(_TransportMessage(), AbortToken);

        store.Published.Single().Timestamp.Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public async Task recording_bus_transport_stamps_the_current_reset_generation()
    {
        var store = new MessageObservationStore();
        store.Clear();
        var (_, _, transport) = _CreateTransport(store: store);
        var message = _TransportMessage();

        await transport.SendAsync(message, AbortToken);

        message
            .Headers.Should()
            .Contain(RecordingHeaders.ResetGeneration, store.Generation.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task recording_bus_transport_drops_published_observation_when_store_cleared_during_send()
    {
        var store = new MessageObservationStore();
        var inner = Substitute.For<IBusTransport>();
        inner
            .SendAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                store.Clear();
                return Task.FromResult(OperateResult.Success);
            });
        var transport = new RecordingBusTransport(inner, store, Substitute.For<IMessageSerializer>());
        _disposables.Add(transport);

        await transport.SendAsync(_TransportMessage(), AbortToken);

        store.Published.Should().BeEmpty();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // RecordingConsumeMiddlewarePipeline
    // ═══════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData("ctx-id-7", "ctx-messageName", "corr-abc")]
    [InlineData("msg-1", "test-messageName", null)]
    public async Task recording_consume_middleware_pipeline_forwards_and_records_consumed_metadata(
        string id,
        string name,
        string? correlationId
    )
    {
        var (store, inner, pipeline) = _CreatePipeline();
        var context = _MakeConsumerContext(_MakeMediumMessage(id, name, correlationId));

        await pipeline.ExecuteAsync(context, new SimplePayload { Value = "ok" }, AbortToken);

        inner.CallCount.Should().Be(1);
        store.Faulted.Should().BeEmpty();
        store.Published.Should().BeEmpty();
        var recorded = store.Consumed.Should().ContainSingle().Subject;
        recorded.MessageId.Should().Be(id);
        recorded.MessageName.Should().Be(name);
        recorded.CorrelationId.Should().Be(correlationId);
        recorded.MessageType.Should().Be<SimplePayload>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task recording_consume_middleware_pipeline_records_a_rehearsal_only_when_it_faults(bool faults)
    {
        // given: the unit of the pass that is rolled back before the consumer runs again
        await using var unit = (UnitOfWorkHandle)new UnitOfWorkFactory().Enlist(Substitute.For<IUnitOfWorkResource>());
        unit.IsRehearsal = true;
        var (store, inner, pipeline) = _CreatePipeline(faults ? new InvalidOperationException("boom") : null);
        var context = _MakeConsumerContext(_MakeMediumMessage(), typeof(SimplePayload), unit);

        // when
        var act = () => pipeline.ExecuteAsync(context, new SimplePayload { Value = "ok" }, AbortToken);

        // then: a wait for Consumed must not end before the pass that commits
        if (faults)
        {
            await act.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            await act();
        }

        inner.CallCount.Should().Be(1);
        store.Consumed.Should().BeEmpty();
        store.Faulted.Should().HaveCount(faults ? 1 : 0);
        await unit.RollbackAsync();
    }

    [Theory]
    [InlineData(typeof(SimplePayload), typeof(SimplePayload))]
    [InlineData(null, typeof(DerivedPayload))]
    public async Task recording_consume_middleware_pipeline_prefers_declared_message_type_over_runtime_type(
        Type? declaredType,
        Type expectedType
    )
    {
        var (store, _, pipeline) = _CreatePipeline();
        var context = _MakeConsumerContext(_MakeMediumMessage(), declaredType);

        await pipeline.ExecuteAsync(context, new DerivedPayload(), AbortToken);

        store.Consumed.Should().ContainSingle().Which.MessageType.Should().Be(expectedType);
    }

    [Fact]
    public async Task recording_consume_middleware_pipeline_runs_a_message_from_a_cleared_round_without_waiting_or_recording()
    {
        // given: the message was sent under generation 0, then a reset moved the store to generation 1
        var store = new MessageObservationStore();
        var medium = _MakeMediumMessage();
        medium.Origin.Headers[RecordingHeaders.ResetGeneration] = "0";
        store.Clear();
        var (_, inner, pipeline) = _CreatePipeline(
            store: store,
            awaitPublishedRecord: true,
            publishedRecordTimeout: TimeSpan.FromSeconds(30)
        );

        // when: no Published record ever arrives for it
        await pipeline
            .ExecuteAsync(_MakeConsumerContext(medium), new SimplePayload { Value = "late" }, AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then: the consumer ran, nothing was recorded, and the pipeline did not sit out the wait budget
        inner.CallCount.Should().Be(1);
        store.Consumed.Should().BeEmpty();
        store.Faulted.Should().BeEmpty();
    }

    [Fact]
    public async Task recording_consume_middleware_pipeline_runs_the_consumer_when_the_published_record_wait_elapses()
    {
        // given: a current-round message whose Published record never arrives, so WaitForPublishedRecordAsync must
        // spend its full budget on the injected clock — no wall-clock time is involved.
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var store = new MessageObservationStore(timeProvider);
        var waitBudget = TimeSpan.FromMilliseconds(200);
        var (_, inner, pipeline) = _CreatePipeline(
            result: new ConsumerExecutedResult(null, null, "never-published", null, null),
            store: store,
            awaitPublishedRecord: true,
            publishedRecordTimeout: waitBudget
        );
        var context = _MakeConsumerContext(_MakeMediumMessage(id: "never-published"));

        // when
        var execution = pipeline.ExecuteAsync(context, new SimplePayload { Value = "orphan" }, AbortToken);

        // The budget's timer exists only once the wait has started, and nothing but this clock can end that wait,
        // so a consumer that has not run here proves the budget genuinely gates it.
        await timeProvider.WhenTimersCreated(1).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        inner.CallCount.Should().Be(0);

        timeProvider.Advance(waitBudget);
        await execution;

        // then: the elapsed wait was swallowed, the consumer ran, and the round was still live so it was recorded.
        inner.CallCount.Should().Be(1);
        store.Consumed.Should().ContainSingle();
        store.Faulted.Should().BeEmpty();
    }

    [Fact]
    public async Task recording_consume_middleware_pipeline_does_not_record_a_message_when_a_reset_lands_during_consumption()
    {
        var store = new MessageObservationStore();
        var medium = _MakeMediumMessage();
        medium.Origin.Headers[RecordingHeaders.ResetGeneration] = store.Generation.ToString(
            CultureInfo.InvariantCulture
        );
        var (_, inner, pipeline) = _CreatePipeline(onExecute: store.Clear, store: store);

        await pipeline.ExecuteAsync(_MakeConsumerContext(medium), new SimplePayload { Value = "ok" }, AbortToken);

        inner.CallCount.Should().Be(1);
        store.Consumed.Should().BeEmpty();
    }

    [Fact]
    public async Task recording_consume_middleware_pipeline_records_faulted_with_exception_and_rethrows_on_failure()
    {
        var ex = new InvalidOperationException("handler blew up");
        var (store, _, pipeline) = _CreatePipeline(failure: ex);
        var context = _MakeConsumerContext(_MakeMediumMessage());

        var act = async () => _ = await pipeline.ExecuteAsync(context, new SimplePayload(), AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler blew up");
        store.Faulted.Should().ContainSingle().Which.Exception.Should().BeSameAs(ex);
        store.Consumed.Should().BeEmpty();
    }

    [Fact]
    public async Task recording_scoped_pipeline_preserves_scope_callback_result_and_envelope()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new SimplePayload());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var scopeInstance = scope.ServiceProvider.GetRequiredService<SimplePayload>();
        var medium = _MakeMediumMessage(id: "scope-message", name: "scope.message", correlationId: "root-id");
        medium.Lane = MessageLane.Queue;
        medium.Origin.Headers[Headers.CausationId] = "parent-id";
        var payload = new SimplePayload { Value = "scoped" };
        var expected = new ConsumerExecutedResult(
            payload,
            resultMessageType: null,
            "scope-message",
            "response.message",
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["custom-response"] = "value" },
            "next.response"
        );
        var (store, inner, pipeline) = _CreatePipeline(result: expected);

        var result = await pipeline.ExecuteInScopeAsync(
            _MakeConsumerContext(medium),
            payload,
            scope.ServiceProvider,
            AbortToken
        );

        result.Should().BeSameAs(expected);
        inner.ScopedCallCount.Should().Be(1);
        inner.CallCount.Should().Be(0);
        inner.Provider.Should().BeSameAs(scope.ServiceProvider);
        inner.CancellationToken.Should().Be(AbortToken);
        scope.ServiceProvider.GetRequiredService<SimplePayload>().Should().BeSameAs(scopeInstance);
        var recorded = store.Consumed.Should().ContainSingle().Which;
        recorded.Message.Should().BeSameAs(payload);
        recorded.MessageType.Should().Be<SimplePayload>();
        recorded.MessageId.Should().Be("scope-message");
        recorded.MessageName.Should().Be("scope.message");
        recorded.CorrelationId.Should().Be("root-id");
        recorded.Headers[Headers.CausationId].Should().Be("parent-id");
        recorded.Lane.Should().Be(MessageLane.Queue);
        store.Faulted.Should().BeEmpty();
        store.Published.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task recording_scoped_pipeline_rethrows_and_records_fault_unless_cancelled(bool isCancellation)
    {
        await using var root = new ServiceCollection().BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        using var cts = new CancellationTokenSource();
        if (isCancellation)
        {
            await cts.CancelAsync();
        }

        var token = isCancellation ? cts.Token : AbortToken;
        Exception exception = isCancellation
            ? new OperationCanceledException(token)
            : new InvalidOperationException("scoped handler failed");
        var (store, inner, pipeline) = _CreatePipeline(failure: exception);
        var context = _MakeConsumerContext(_MakeMediumMessage());

        var act = async () =>
            _ = await pipeline.ExecuteInScopeAsync(context, new SimplePayload(), scope.ServiceProvider, token);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(exception);
        if (isCancellation)
        {
            store.Faulted.Should().BeEmpty();
        }
        else
        {
            store.Faulted.Should().ContainSingle().Which.Exception.Should().BeSameAs(exception);
        }

        store.Consumed.Should().BeEmpty();
        inner.Provider.Should().BeSameAs(scope.ServiceProvider);
        inner.CallCount.Should().Be(0);
        scope.ServiceProvider.GetRequiredService<IServiceProvider>().Should().BeSameAs(scope.ServiceProvider);
    }

    [Fact]
    public async Task recording_pipelines_record_unlinked_operation_canceled_exception_as_faulted()
    {
        // given: an unlinked timeout cancellation while the dispatch token is not cancelled
        var timeoutException = new TaskCanceledException("Outbound HTTP request timed out.");
        var (singleStore, _, singlePipeline) = _CreatePipeline(failure: timeoutException);
        var context = _MakeConsumerContext(_MakeMediumMessage());

        // when: single-message pipeline executes
        var singleAct = async () => _ = await singlePipeline.ExecuteAsync(context, new SimplePayload(), AbortToken);

        // then: the unlinked cancellation is recorded as Faulted
        (await singleAct.Should().ThrowAsync<TaskCanceledException>()).Which.Should().BeSameAs(timeoutException);
        singleStore.Faulted.Should().ContainSingle().Which.Exception.Should().BeSameAs(timeoutException);

        // given: batch pipeline throwing an unlinked cancellation
        var batchStore = new MessageObservationStore();
        var innerBatch = Substitute.For<IConsumeBatchMiddlewarePipeline>();
        innerBatch
            .ExecuteAsync(Arg.Any<ConsumeBatchExecution>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<Result>(timeoutException));
        var batchPipeline = new RecordingConsumeBatchMiddlewarePipeline(innerBatch, batchStore);
        var row = _MakeMediumMessage("batch-1", "batch.msg");
        var descriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Queue,
            ConsumerType = typeof(RecordingInfrastructureTests),
            MessageName = "batch.msg",
            SubscriptionName = "batch-consumer",
            MessageType = typeof(SimplePayload),
        };
        var itemContext = new ConsumeContext<SimplePayload>
        {
            Message = new SimplePayload { Value = "b1" },
            MessageId = "batch-1",
            MessageName = "batch.msg",
            CorrelationId = null,
            Timestamp = DateTimeOffset.UnixEpoch,
            Lane = MessageLane.Queue,
            Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
        };
        var batch = new ConsumeBatchContext<SimplePayload> { Messages = [itemContext] };
        await using var sp = new ServiceCollection().BuildServiceProvider();
        var execution = new ConsumeBatchExecution(descriptor, batch, [row], sp);

        // when: batch pipeline executes
        var batchAct = async () => await batchPipeline.ExecuteAsync(execution, AbortToken);

        // then: batch failure is recorded as Faulted
        (await batchAct.Should().ThrowAsync<TaskCanceledException>()).Which.Should().BeSameAs(timeoutException);
        batchStore.Faulted.Should().ContainSingle().Which.Exception.Should().BeSameAs(timeoutException);
    }

    [Fact]
    public void observed_payload_resolver_prefers_exact_lane_and_type_across_metadata_and_consumer_registries()
    {
        // given: metadata registers QueueOrderContract on Queue while consumers register BusOrderContract on Bus
        // under the same message name
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(SignalTopic.FromRuntimeName<QueueOrderContract>("shared.orders"), MessageLanes.Queue);
        });

        using var sp = services.BuildServiceProvider();
        var metadata = sp.GetRequiredService<IMessageMetadataRegistry>();
        var consumers = Substitute.For<IConsumerRegistry>();
        consumers
            .GetAll()
            .Returns([
                new ConsumerMetadata(
                    typeof(BusOrderContract),
                    typeof(DualLaneBusOrderConsumer),
                    "shared.orders",
                    Concurrency: 1,
                    MessageLane.Bus,
                    "tests.messaging-testing.dual-lane-bus",
                    "1"
                ),
            ]);

        var busHeadersWithType = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageName] = "shared.orders",
            [Headers.Type] = nameof(BusOrderContract),
        };
        var busHeadersWithoutType = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageName] = "shared.orders",
            [Headers.ConsumerIdentity] = "tests.messaging-testing.dual-lane-bus",
        };
        var crossLaneTypeHeaders = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageName] = "shared.orders",
            [Headers.Type] = nameof(QueueOrderContract),
        };

        // when / then: exact (name, lane, type) in consumers beats wrong-lane metadata fallback
        ObservedPayloadResolver
            .ResolveType(busHeadersWithType, MessageLane.Bus, metadata, consumers, direction: MessageType.Subscribe)
            .Should()
            .Be<BusOrderContract>();

        // when / then: exact (name, lane) in consumers beats wrong-lane metadata fallback when type header is absent
        ObservedPayloadResolver
            .ResolveType(busHeadersWithoutType, MessageLane.Bus, metadata, consumers, direction: MessageType.Subscribe)
            .Should()
            .Be<BusOrderContract>();

        // when / then: exact type match on another lane beats a mismatched type on the same lane
        ObservedPayloadResolver
            .ResolveType(crossLaneTypeHeaders, MessageLane.Bus, metadata, consumers, direction: MessageType.Publish)
            .Should()
            .Be<QueueOrderContract>();
    }

    internal sealed record QueueOrderContract(string OrderId);

    internal sealed record BusOrderContract(string OrderId);

    internal sealed class DualLaneBusOrderConsumer : IConsume<BusOrderContract>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<BusOrderContract> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    // ─── helpers ─────────────────────────────────────────────────────────────

    private (MessageObservationStore Store, IBusTransport Inner, RecordingBusTransport Transport) _CreateTransport(
        OperateResult? result = null,
        IMessageSerializer? serializer = null,
        MessageObservationStore? store = null
    )
    {
        var s = store ?? new MessageObservationStore();
        var inner = Substitute.For<IBusTransport>();
        inner.SendAsync(default, AbortToken).ReturnsForAnyArgs(result ?? OperateResult.Success);
        var transport = new RecordingBusTransport(inner, s, serializer ?? Substitute.For<IMessageSerializer>());
        _disposables.Add(transport);
        return (s, inner, transport);
    }

    private static IMessageSerializer _Serializer(Message? result = null, Exception? failure = null)
    {
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .DeserializeAsync(default, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
                failure is not null ? ValueTask.FromException<Message>(failure) : ValueTask.FromResult(result!)
            );
        return serializer;
    }

    private static TransportMessage _TransportMessage(
        string id = "msg-1",
        string name = "test-messageName",
        string? correlationId = null,
        string? typeName = null,
        ReadOnlyMemory<byte> body = default
    ) => new(_BaseHeaders(id, name, correlationId, typeName), body);

    private static (
        MessageObservationStore Store,
        FakePipeline Inner,
        RecordingConsumeMiddlewarePipeline Pipeline
    ) _CreatePipeline(
        Exception? failure = null,
        Action? onExecute = null,
        ConsumerExecutedResult? result = null,
        MessageObservationStore? store = null,
        bool awaitPublishedRecord = false,
        TimeSpan? publishedRecordTimeout = null
    )
    {
        var s = store ?? new MessageObservationStore();
        var inner = failure is not null
            ? new FakePipeline(failure)
            : new FakePipeline(result ?? new ConsumerExecutedResult(null, null, "msg-1", null, null), onExecute);
        var pipeline = new RecordingConsumeMiddlewarePipeline(inner, s, awaitPublishedRecord, publishedRecordTimeout);
        return (s, inner, pipeline);
    }

    private static IDictionary<string, string?> _BaseHeaders(
        string id = "msg-1",
        string name = "test-messageName",
        string? correlationId = null,
        string? typeName = null
    )
    {
        var h = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = id,
            [Headers.MessageName] = name,
        };

        if (correlationId is not null)
        {
            h[Headers.CorrelationId] = correlationId;
        }

        if (typeName is not null)
        {
            h[Headers.Type] = typeName;
        }

        return h;
    }

    private static MediumMessage _MakeMediumMessage(
        string id = "msg-1",
        string name = "test-messageName",
        string? correlationId = null
    ) =>
        new()
        {
            StorageId = Guid.NewGuid(),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Origin = new Message(_BaseHeaders(id, name, correlationId), value: null),
        };

    private static ConsumerContext _MakeConsumerContext(MediumMessage medium) =>
        _MakeConsumerContext(medium, typeof(SimplePayload));

    private static ConsumerContext _MakeConsumerContext(
        MediumMessage medium,
        Type? messageType,
        IUnitOfWork? unitOfWork = null
    ) =>
        new(
            new ConsumerExecutorDescriptor
            {
                Lane = MessageLane.Bus,
                ConsumerType = typeof(RecordingInfrastructureTests),
                MessageName = medium.Origin.Headers[Headers.MessageName]!,
                SubscriptionName = "test-group",
                MessageType = messageType,
            },
            medium,
            unitOfWork: unitOfWork
        );

    // ─── fakes & fixtures ────────────────────────────────────────────────────

    private sealed class FakePipeline : IConsumeMiddlewarePipeline
    {
        private readonly ConsumerExecutedResult? _result;
        private readonly Exception? _exception;
        private readonly Action? _onExecute;

        public FakePipeline(ConsumerExecutedResult result, Action? onExecute = null)
        {
            _result = result;
            _onExecute = onExecute;
        }

        public FakePipeline(Exception exception) => _exception = exception;

        public int CallCount { get; private set; }

        public int ScopedCallCount { get; private set; }

        public IServiceProvider? Provider { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        public Task<ConsumerExecutedResult> ExecuteAsync(
            ConsumerContext context,
            object messageInstance,
            CancellationToken cancellationToken = default
        )
        {
            CallCount++;
            _onExecute?.Invoke();
            return _Execute();
        }

        public Task<ConsumerExecutedResult> ExecuteInScopeAsync(
            ConsumerContext context,
            object messageInstance,
            IServiceProvider provider,
            CancellationToken cancellationToken = default
        )
        {
            ScopedCallCount++;
            Provider = provider;
            CancellationToken = cancellationToken;
            return _Execute();
        }

        private Task<ConsumerExecutedResult> _Execute() =>
            _exception is not null ? throw _exception : Task.FromResult(_result!);
    }

    private class SimplePayload
    {
        public string? Value { get; set; }
    }

    private sealed class DerivedPayload : SimplePayload;
}
