// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Internal;

public sealed class ConsumeMiddlewarePipelineMigratedTests : TestBase
{
    [Fact]
    public async Task should_return_the_inbox_unit_from_get_required_unit_of_work_on_a_transactional_attempt()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusConsumeMiddleware<UnitOfWorkObservingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);
        var unitOfWork = Substitute.For<IUnitOfWork>();

        // when
        await pipeline.ExecuteAsync(
            _BuildConsumerContext(unitOfWork: unitOfWork),
            new MigratedConsumeMessage("order-1"),
            AbortToken
        );

        // then
        recorder.UnitsOfWork.Should().ContainSingle().Which.Should().BeSameAs(unitOfWork);
    }

    [Fact]
    public async Task should_throw_from_get_required_unit_of_work_when_the_attempt_has_no_inbox_transaction()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusConsumeMiddleware<UnitOfWorkObservingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        var act = () =>
            pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*'orders'*no unit of work*Transactional*EnableTransactionalInbox*");
        recorder.Calls.Should().NotContain("dispatcher");
    }

    [Fact]
    public async Task should_invoke_dispatcher_when_no_middleware_registered()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        recorder.Calls.Should().Equal("dispatcher");
    }

    [Fact]
    public async Task should_expose_resolved_tenant_id_to_middleware()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusConsumeMiddleware<TenantObservingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            _BuildConsumerContext(tenantHeader: "acme"),
            new MigratedConsumeMessage("order-1"),
            AbortToken
        );

        // then
        recorder.Calls.Should().Contain("tenant:acme");
    }

    [Theory]
    [InlineData("acme\t1")]
    [InlineData("acme\r\n")]
    public async Task should_drop_and_log_when_inbound_tenant_header_contains_control_character(string invalidTenantId)
    {
        // given
        using var logs = new RecordingLoggerProvider();
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(logs);
        });
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusConsumeMiddleware<TenantObservingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services, logger: loggerFactory.CreateLogger<ConsumeMiddlewarePipeline>());

        // when
        await pipeline.ExecuteAsync(
            _BuildConsumerContext(tenantHeader: invalidTenantId),
            new MigratedConsumeMessage("order-1"),
            AbortToken
        );

        // then
        recorder.Calls.Should().Contain("tenant:");
        var warning = logs.Entries.Should().ContainSingle(e => e.EventId.Id == 63).Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("control character").And.Contain(nameof(MessageOptions.TenantIdMaxLength));
        warning.Rendered.Should().NotContain("acme");
    }

    [Fact]
    public async Task should_allow_middleware_to_handle_dispatcher_exception()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder, shouldThrow: true);
        new MessagingBuilder(services).AddBusConsumeMiddleware<HandlingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        recorder.Calls.Should().Equal("handler.before", "dispatcher.throw", "handler.handled");
    }

    [Fact]
    public async Task should_propagate_dispatcher_exception_when_no_middleware_handles_it()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder, shouldThrow: true);
        var pipeline = _BuildPipeline(services);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("dispatcher failed");
    }

    [Fact]
    public async Task should_restore_previous_consume_context_when_dispatcher_throws()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder, shouldThrow: true);
        var accessor = new AsyncLocalConsumeContextAccessor
        {
            Current = new ConsumeContext<MigratedConsumeMessage>
            {
                Message = new MigratedConsumeMessage("previous"),
                MessageId = "previous-message",
                CorrelationId = "previous-correlation",
                Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
                Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                MessageName = "previous",
                Lane = MessageLane.Bus,
            },
        };
        var previous = accessor.Current;
        var pipeline = _BuildPipeline(services, accessor);

        // when
        var act = async () =>
            await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("dispatcher failed");
        accessor.Current.Should().BeSameAs(previous);
    }

    [Fact]
    public async Task should_invoke_bus_middleware_before_typed_consume_middleware()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        var builder = new MessagingBuilder(services);
        builder.AddBusConsumeMiddleware<RecordingBusConsumeMiddleware>();
        builder.AddConsumeMiddlewareFor<RecordingTypedConsumeMiddleware, MigratedConsumeMessage>(MessageLane.Bus);
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        recorder.Calls.Should().Equal("bus.before", "typed.before", "dispatcher", "typed.after", "bus.after");
    }

    [Fact]
    public async Task should_dispatch_bus_consume_middleware_by_priority_then_registration_order()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        var builder = new MessagingBuilder(services);
        builder.AddBusConsumeMiddleware<PriorityZeroConsumeMiddlewareA>();
        builder.AddBusConsumeMiddleware<PriorityMinusConsumeMiddleware>().WithPriority(-100);
        builder.AddBusConsumeMiddleware<PriorityZeroConsumeMiddlewareB>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("order-1"), AbortToken);

        // then
        recorder
            .Calls.Should()
            .Equal("minus.before", "A.before", "B.before", "dispatcher", "B.after", "A.after", "minus.after");
    }

    [Fact]
    public async Task should_skip_typed_consume_middleware_for_other_message_type()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddConsumeMiddlewareFor<RecordingTypedConsumeMiddleware, MigratedConsumeMessage>(
            MessageLane.Bus
        );
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            _BuildConsumerContext(messageBinding: ConsumeMessageBinding.For<OtherMigratedConsumeMessage>()),
            new OtherMigratedConsumeMessage("other"),
            AbortToken
        );

        // then
        recorder.Calls.Should().Equal("dispatcher");
    }

    [Fact]
    public async Task should_resolve_separate_middleware_instances_per_consume_for_singleton_pipeline()
    {
        // given
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusConsumeMiddleware<InstanceTrackingConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("first"), AbortToken);
        await pipeline.ExecuteAsync(_BuildConsumerContext(), new MigratedConsumeMessage("second"), AbortToken);

        // then
        recorder.InstanceIds.Should().HaveCount(2);
        recorder.InstanceIds.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task should_not_run_bus_registered_consume_middleware_on_the_queue_lane()
    {
        // given: object-typed middleware registered for the Bus lane only, and no Queue-lane middleware at all
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        new MessagingBuilder(services).AddBusConsumeMiddleware<RecordingBusConsumeMiddleware>();
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            _BuildConsumerContext(lane: MessageLane.Queue),
            new MigratedConsumeMessage("order-1"),
            AbortToken
        );

        // then
        recorder.Calls.Should().Equal("dispatcher");
    }

    [Fact]
    public async Task should_run_directly_registered_consume_middleware_on_both_lanes_beside_a_registry()
    {
        // given: middleware added to DI without the builder stays lane-agnostic, even when a registry exists
        var recorder = new MigratedConsumeRecorder();
        var services = _CreateServices(recorder);
        services.AddScoped<IConsumeMiddleware<ConsumeContext>, RecordingBusConsumeMiddleware>();
        new MessagingBuilder(services).AddConsumeMiddlewareFor<RecordingTypedConsumeMiddleware, MigratedConsumeMessage>(
            MessageLane.Bus
        );
        var pipeline = _BuildPipeline(services);

        // when
        await pipeline.ExecuteAsync(
            _BuildConsumerContext(lane: MessageLane.Queue),
            new MigratedConsumeMessage("order-1"),
            AbortToken
        );

        // then
        recorder.Calls.Should().Equal("bus.before", "dispatcher", "bus.after");
    }

    private static ServiceCollection _CreateServices(MigratedConsumeRecorder recorder, bool shouldThrow = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton(new MigratedConsumeDispatcher(recorder, shouldThrow));
        return services;
    }

    private static IConsumeMiddlewarePipeline _BuildPipeline(
        ServiceCollection services,
        IConsumeContextAccessor? consumeContextAccessor = null,
        ILogger<ConsumeMiddlewarePipeline>? logger = null
    )
    {
        var provider = services.BuildServiceProvider();
        var runtimeRegistry = Substitute.For<IRuntimeConsumerRegistry>();
        return new ConsumeMiddlewarePipeline(
            provider,
            runtimeRegistry,
            provider.GetService<IMiddlewareDescriptorRegistry>(),
            consumeContextAccessor: consumeContextAccessor,
            logger: logger
        );
    }

    private static ConsumerContext _BuildConsumerContext(
        string? tenantHeader = null,
        MessageLane lane = MessageLane.Bus,
        IUnitOfWork? unitOfWork = null,
        ConsumeMessageBinding? messageBinding = null
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "msg-1",
            [Headers.MessageName] = "orders",
        };

        if (tenantHeader is not null)
        {
            headers[Headers.TenantId] = tenantHeader;
        }

        var descriptor = new ConsumerExecutorDescriptor
        {
            Lane = lane,
            ConsumerType = typeof(ConsumeMiddlewarePipelineMigratedTests),
            MessageType = (messageBinding ?? ConsumeMessageBinding.For<MigratedConsumeMessage>()).MessageType,
            MessageBinding = messageBinding ?? ConsumeMessageBinding.For<MigratedConsumeMessage>(),
            Dispatch = static async (services, _, cancellationToken) =>
            {
                await services.GetRequiredService<MigratedConsumeDispatcher>().DispatchAsync(cancellationToken);

                return Result.Success;
            },
            MessageName = "orders",
            SubscriptionName = "checkout",
        };

        return new ConsumerContext(
            descriptor,
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = new Message(headers, new MigratedConsumeMessage("stored")),
                Content = "{}",
                Lane = lane,
                Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            unitOfWork
        );
    }

    private sealed record MigratedConsumeMessage(string Id);

    private sealed record OtherMigratedConsumeMessage(string Id);

    private sealed class MigratedConsumeRecorder
    {
        private readonly ConcurrentQueue<string> _calls = [];
        private readonly ConcurrentQueue<Guid> _instanceIds = [];
        private readonly ConcurrentQueue<IUnitOfWork> _unitsOfWork = [];

        public IReadOnlyList<string> Calls => _calls.ToArray();
        public IReadOnlyList<Guid> InstanceIds => _instanceIds.ToArray();
        public IReadOnlyList<IUnitOfWork> UnitsOfWork => _unitsOfWork.ToArray();

        public void Record(string call)
        {
            _calls.Enqueue(call);
        }

        public void RecordUnitOfWork(IUnitOfWork unitOfWork)
        {
            _unitsOfWork.Enqueue(unitOfWork);
        }

        public void RecordInstance(Guid id)
        {
            _instanceIds.Enqueue(id);
        }
    }

    // Reads the unit the way a consumer does, so the test sees the context the handler receives.
    private sealed class UnitOfWorkObservingConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.RecordUnitOfWork(context.GetRequiredUnitOfWork());
            return next(cancellationToken);
        }
    }

    private sealed class TenantObservingConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record($"tenant:{context.TenantId}");
            return next(cancellationToken);
        }
    }

    private sealed class HandlingConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("handler.before");

            try
            {
                return await next(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                recorder.Record("handler.handled");
            }

            return Result.Success;
        }
    }

    private sealed class RecordingBusConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("bus.before");
            var outcome = await next(cancellationToken).ConfigureAwait(false);
            recorder.Record("bus.after");

            return outcome;
        }
    }

    private sealed class PriorityZeroConsumeMiddlewareA(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("A.before");
            var outcome = await next(cancellationToken).ConfigureAwait(false);
            recorder.Record("A.after");

            return outcome;
        }
    }

    private sealed class PriorityZeroConsumeMiddlewareB(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("B.before");
            var outcome = await next(cancellationToken).ConfigureAwait(false);
            recorder.Record("B.after");

            return outcome;
        }
    }

    private sealed class PriorityMinusConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("minus.before");
            var outcome = await next(cancellationToken).ConfigureAwait(false);
            recorder.Record("minus.after");

            return outcome;
        }
    }

    private sealed class RecordingTypedConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext<MigratedConsumeMessage>>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext<MigratedConsumeMessage> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("typed.before");
            var outcome = await next(cancellationToken).ConfigureAwait(false);
            recorder.Record("typed.after");

            return outcome;
        }
    }

    private sealed class InstanceTrackingConsumeMiddleware(MigratedConsumeRecorder recorder)
        : IConsumeMiddleware<ConsumeContext>
    {
        private readonly Guid _id = Guid.NewGuid();

        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.RecordInstance(_id);
            return next(cancellationToken);
        }
    }

    private sealed class MigratedConsumeDispatcher(MigratedConsumeRecorder recorder, bool shouldThrow)
    {
        public ValueTask DispatchAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (shouldThrow)
            {
                recorder.Record("dispatcher.throw");
                throw new InvalidOperationException("dispatcher failed");
            }

            recorder.Record("dispatcher");
            return ValueTask.CompletedTask;
        }
    }
}
