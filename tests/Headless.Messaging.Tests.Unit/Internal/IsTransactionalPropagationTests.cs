// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Internal;

/// <summary>
/// Tests for F9 — <see cref="PublishContext.IsTransactional"/>: surfaces the transactional
/// boundary as a typed contract so post-success middleware can detect when a publish is enlisted on the
/// caller's active unit of work whose relational commit drives outbox dispatch post-commit.
/// </summary>
public sealed class IsTransactionalPropagationTests : TestBase
{
    private sealed record TestMessage(string Value)
    {
        public static readonly SignalTopic<TestMessage> Topic = new("test.messageName");
    }

    [Fact]
    public async Task should_set_is_transactional_false_for_direct_publisher()
    {
        // given
        var observed = new TransactionalCapture();
        var services = new ServiceCollection();
        services.AddSingleton(observed);
        new MessagingBuilder(services).AddPublishMiddlewareFor<IsTransactionalCapturingMiddleware, TestMessage>(
            MessageLane.Bus
        );
        var pipeline = _BuildPublishPipeline(services);

        await using var transport = new RecordingTransport();
        var options = new MessagingOptions();
        var registry = _CreateRegistry();
        var optionsAccessor = Options.Create(options);
        var serializer = new JsonUtf8Serializer(optionsAccessor);
        var publishRequestFactory = new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            optionsAccessor,
            registry,
            new NullCurrentTenant()
        );
        var publisher = new Bus(serializer, transport, publishRequestFactory, pipeline, TimeProvider.System);

        // when
        await publisher.PublishAsync(
            TestMessage.Topic,
            new TestMessage("hi"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken: AbortToken
        );

        // then — explicit direct delivery bypasses durable enlistment
        observed.Captured.Should().BeFalse();
    }

    [Fact]
    public async Task should_publish_directly_by_default_from_a_direct_construction_bus()
    {
        // given — the direct-construction Bus carries a transport-only capability model and no storage, so its
        // default must be Direct rather than the durable host default.
        var services = new ServiceCollection();
        var pipeline = _BuildPublishPipeline(services);
        await using var transport = new RecordingTransport();
        var optionsAccessor = Options.Create(new MessagingOptions());
        var publishRequestFactory = new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            optionsAccessor,
            _CreateRegistry(),
            new NullCurrentTenant()
        );
        var publisher = new Bus(
            new JsonUtf8Serializer(optionsAccessor),
            transport,
            publishRequestFactory,
            pipeline,
            TimeProvider.System
        );

        // when
        var receipt = await publisher.PublishAsync(
            TestMessage.Topic,
            new TestMessage("hi"),
            cancellationToken: AbortToken
        );

        // then
        receipt.StorageId.Should().BeNull();
        var sent = transport.Sent.Should().ContainSingle().Subject;
        sent.Headers[Headers.RequestedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
        sent.Headers[Headers.ResolvedDeliveryMode].Should().Be(nameof(DeliveryMode.Direct));
    }

    [Fact]
    public async Task should_set_is_transactional_true_when_unit_of_work_has_relational_transaction()
    {
        // given — the active unit of work exposes a relational transaction: the publish is buffered into the
        // outbox and waits for the unit to complete. Post-success middleware should see IsTransactional = true
        // so it can defer durable side-effects until after commit.
        var observed = new TransactionalCapture();
        var services = new ServiceCollection();
        services.AddSingleton(observed);
        new MessagingBuilder(services).AddPublishMiddlewareFor<IsTransactionalCapturingMiddleware, TestMessage>(
            MessageLane.Bus
        );
        var pipeline = _BuildPublishPipeline(services);

        await using var transaction = new TestDbTransaction();
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.Transaction.Returns(transaction);
        await using var unitOfWork = new FakeUnitOfWork { Resource = resource };

        var publisher = _BuildMessagePublisher(pipeline);

        // when
        await publisher.PublishAsync(
            MessageLane.Bus,
            TestMessage.Topic,
            new TestMessage("hi"),
            options: null,
            unitOfWork,
            requireCoordination: false,
            cancellationToken: AbortToken
        );

        // then — post-success middleware saw the transactional flag
        observed.Captured.Should().BeTrue();
    }

    [Fact]
    public async Task should_set_is_transactional_false_when_no_active_unit_of_work()
    {
        // given — no active unit of work: the default durable publish is stored standalone and handed to the
        // dispatcher immediately, so there is no completion-driven rollback semantic.
        var observed = new TransactionalCapture();
        var services = new ServiceCollection();
        services.AddSingleton(observed);
        new MessagingBuilder(services).AddPublishMiddlewareFor<IsTransactionalCapturingMiddleware, TestMessage>(
            MessageLane.Bus
        );
        var pipeline = _BuildPublishPipeline(services);

        var publisher = _BuildMessagePublisher(pipeline);

        // when
        await publisher.PublishAsync(
            MessageLane.Bus,
            TestMessage.Topic,
            new TestMessage("hi"),
            options: null,
            unitOfWork: null,
            requireCoordination: false,
            cancellationToken: AbortToken
        );

        // then
        observed.Captured.Should().BeFalse();
    }

    private static MessagePublisher _BuildMessagePublisher(IPublishMiddlewarePipeline pipeline)
    {
        var options = new MessagingOptions();
        var registry = _CreateRegistry();
        var optionsAccessor = Options.Create(options);
        var publishRequestFactory = new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            optionsAccessor,
            registry,
            new NullCurrentTenant()
        );

        var storage = Substitute.For<IDataStorage>();
        storage
            .StoreMessageAsync(
                Arg.Any<string>(),
                Arg.Any<MediumMessage>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var content = ((MediumMessage)call[1]).Origin;
                return ValueTask.FromResult(
                    new MediumMessage
                    {
                        StorageId = Guid.NewGuid(),
                        Origin = content,
                        Content = "{}",
                        Lane = MessageLane.Bus,
                        Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    }
                );
            });

        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher
            .EnqueueToPublish(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        dispatcher
            .EnqueueToScheduler(
                Arg.Any<MediumMessage>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);

        var writer = new OutboxMessageWriter(
            storage,
            dispatcher,
            new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
            TimeProvider.System
        );
        var transport = new SuccessfulTransport();
        var capabilities = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport(
                "TestTransport",
                [MessageLane.Bus],
                supportsIndependentLaneTopology: true
            ),
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            ),
        ]);

        return new MessagePublisher(
            new JsonUtf8Serializer(optionsAccessor),
            _ => transport,
            publishRequestFactory,
            pipeline,
            TimeProvider.System,
            capabilities,
            static () => new TestDeliveryCoordinationResolver(),
            () => writer
        );
    }

    private static ConsumerRegistry _CreateRegistry()
    {
        var registry = new ConsumerRegistry();
        return registry;
    }

    private static PublishMiddlewarePipeline _BuildPublishPipeline(ServiceCollection services)
    {
        var provider = services.BuildServiceProvider();
        return new PublishMiddlewarePipeline(provider, provider.GetService<IMiddlewareDescriptorRegistry>());
    }

    private sealed class IsTransactionalCapturingMiddleware(TransactionalCapture capture)
        : IPublishMiddleware<PublishContext<TestMessage>>
    {
        public async ValueTask InvokeAsync(
            PublishContext<TestMessage> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            await next(cancellationToken).ConfigureAwait(false);
            capture.Captured = context.IsTransactional;
        }
    }

    private sealed class TestDeliveryCoordinationResolver : IDeliveryCoordinationResolver
    {
        public DeliveryCoordination Resolve(IUnitOfWork unitOfWork)
        {
            return unitOfWork.Resource is IRelationalUnitOfWorkResource { Transaction: { } transaction }
                ? DeliveryCoordination.Compatible(unitOfWork, transaction)
                : DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
        }
    }

    private sealed class SuccessfulTransport : ITransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(OperateResult.Success);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestDbTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit() { }

        public override void Rollback() { }
    }
}

internal sealed class TransactionalCapture
{
    public bool Captured { get; set; }
}

internal sealed class RecordingTransport : IBusTransport
{
    private readonly ConcurrentBag<TransportMessage> _sent = [];

    public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

    public IReadOnlyList<TransportMessage> Sent => [.. _sent];

    public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
    {
        _sent.Add(message);
        return Task.FromResult(OperateResult.Success);
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}
