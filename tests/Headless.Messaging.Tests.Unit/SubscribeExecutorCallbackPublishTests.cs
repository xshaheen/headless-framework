// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed record CallbackOrderShipped(string OrderId)
{
    public static readonly SignalTopic<CallbackOrderShipped> Topic = new("callbacks.other");
}

/// <summary>
/// Where a consumer's callback response is written. The transactional tier owes the response the handler's own
/// transaction — it must vanish with a rollback — while the non-transactional tier owes it an autonomous write
/// that outlives the dispatch scope. Asserted against real in-memory storage rows, because a substituted
/// publisher cannot express which of the two a publish took.
/// </summary>
public sealed class SubscribeExecutorCallbackPublishTests : TestBase
{
    private const string _CallbackName = "callbacks.order-shipped";

    #region Test infrastructure

    private sealed class NonRelationalResource : IUnitOfWorkResource
    {
        public bool IsOwned => true;

        public bool IsTransactionCompleted { get; private set; }

        public bool IsCommitted { get; private set; }

        public bool IsRolledBack { get; private set; }

        public ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            IsCommitted = true;
            IsTransactionCompleted = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask RollbackAsync(CancellationToken cancellationToken)
        {
            IsRolledBack = true;
            IsTransactionCompleted = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Stands in for the EF inbox runners: it opens a unit of work around the handler and hands it over, so
    /// whatever the handler publishes through that unit joins the attempt's transaction. Rolling back models a
    /// commit that never landed (a stale fence, a failed commit) after the handler already published.
    /// </summary>
    private sealed class FakeInboxTransactionRunner(IUnitOfWorkFactory unitOfWorkFactory) : IInboxTransactionRunner
    {
        public bool RollbackAfterHandler { get; set; }

        public bool HandlerCompleted { get; private set; }

        public bool Committed { get; private set; }

        public NonRelationalResource? Resource { get; private set; }

        public async Task ExecuteAsync(
            MediumMessage message,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        )
        {
            var resource = new NonRelationalResource();
            Resource = resource;
            await using var unitOfWork = unitOfWorkFactory.Enlist(resource);

            await handler(unitOfWork, cancellationToken).ConfigureAwait(false);
            HandlerCompleted = true;

            if (RollbackAfterHandler)
            {
                await unitOfWork.RollbackAsync().ConfigureAwait(false);

                throw new InvalidOperationException("The attempt's transaction did not commit.");
            }

            await unitOfWork.CompleteAsync(cancellationToken).ConfigureAwait(false);
            Committed = true;
        }

        public Task RehearseAsync(
            Guid storageId,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run without a host environment, so nothing is rehearsed.");

        public Task ExecuteBatchAsync(
            IReadOnlyList<MediumMessage> messages,
            Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run single-message consumers only.");
    }

    /// <summary>
    /// Counts the scopes a consumer asks the provider for, so the non-transactional callback path can be shown
    /// to create none — it publishes through the singleton bus and needs no scope of its own.
    /// </summary>
    private sealed class ScopeCountingServiceProvider(IServiceProvider inner) : IServiceProvider
    {
        public int ScopesCreated { get; private set; }

        public object? GetService(Type serviceType)
        {
            return serviceType == typeof(IServiceScopeFactory)
                ? new CountingScopeFactory(inner.GetRequiredService<IServiceScopeFactory>(), this)
                : inner.GetService(serviceType);
        }

        private sealed class CountingScopeFactory(IServiceScopeFactory inner, ScopeCountingServiceProvider owner)
            : IServiceScopeFactory
        {
            public IServiceScope CreateScope()
            {
                owner.ScopesCreated++;
                return inner.CreateScope();
            }
        }
    }

    private static ServiceProvider _BuildMessagingHost(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static SubscribeExecutor _CreateExecutor(
        IServiceProvider provider,
        ISubscribeInvoker invoker,
        MessagingOptions options
    )
    {
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeaseReceiveAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        storage
            .LeaseReceiveAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));
        storage
            .ReserveReceiveAttemptAsync(Arg.Any<MediumMessage>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));

        return new SubscribeExecutor(
            provider,
            storage,
            invoker,
            TimeProvider.System,
            provider.GetRequiredService<ILogger<SubscribeExecutor>>(),
            Options.Create(options)
        );
    }

    private static ISubscribeInvoker _InvokerReturningCallback(bool inScope, Error? error = null)
    {
        var invoker = Substitute.For<ISubscribeInvoker>();
        var result = new ConsumerExecutedResult(
            new CallbackOrderShipped("order-1"),
            MessageTypeHandle.For<CallbackOrderShipped>(),
            Guid.NewGuid().ToString(),
            _CallbackName,
            null
        )
        {
            Error = error,
        };

        if (inScope)
        {
            invoker
                .InvokeInScopeAsync(
                    Arg.Any<ConsumerContext>(),
                    Arg.Any<IServiceProvider>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.FromResult(result));
        }
        else
        {
            invoker
                .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(result));
        }

        return invoker;
    }

    private static async Task<IReadOnlyList<MessageView>> _PublishedRowsAsync(IServiceProvider host)
    {
        var page = await host.GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    CurrentPage = 0,
                    PageSize = 20,
                },
                AbortToken
            );

        return page.Items;
    }

    private static MediumMessage _CreateMediumMessage(string? correlationId = null)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = "test.messageName",
            [Headers.ConsumerIdentity] = "tests.subscribe-callback",
        };

        if (correlationId is not null)
        {
            headers[Headers.CorrelationId] = correlationId;
        }

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, "{}"),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
    }

    private static MediumMessage _CreateTransactionalMessage(string? correlationId = null)
    {
        var message = _CreateMediumMessage(correlationId);
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            "test.messageName",
            "1",
            "tests.subscribe-callback",
            Generation: 0
        );

        return message;
    }

    private static ConsumerExecutorDescriptor _CreateDescriptor()
    {
        return new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(CallbackOrderShippedConsumer),
            MessageType = typeof(CallbackOrderShipped),
            MessageBinding = ConsumeMessageBinding.For<CallbackOrderShipped>(),
            MessageName = "test.messageName",
            SubscriptionName = "test-group",
            ConsumerIdentity = "tests.subscribe-callback",
            MessageContractVersion = "1",
        };
    }

    #endregion

    [Fact]
    public async Task transactional_tier_callback_response_should_be_discarded_when_the_attempt_rolls_back()
    {
        // given — the attempt's transaction opens around the handler and never commits
        FakeInboxTransactionRunner? runner = null;
        await using var host = _BuildMessagingHost(services =>
            services.AddScoped<IInboxTransactionRunner>(sp =>
                runner = new FakeInboxTransactionRunner(sp.GetRequiredService<IUnitOfWorkFactory>())
                {
                    RollbackAfterHandler = true,
                }
            )
        );
        var executor = _CreateExecutor(
            host,
            _InvokerReturningCallback(inScope: true),
            new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.Transactional }
        );

        // when
        var result = await executor.ExecuteAsync(_CreateTransactionalMessage(), host, _CreateDescriptor(), AbortToken);

        // then — the response was published inside the handler, and the rollback took it with the attempt
        result.Succeeded.Should().BeFalse();
        runner.Should().NotBeNull();
        runner!.HandlerCompleted.Should().BeTrue("the callback publish must have completed before the rollback");
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Fact]
    public async Task transactional_tier_callback_response_should_be_durable_when_the_attempt_commits()
    {
        // given — the same path, committed: the control that keeps the rollback case honest
        await using var host = _BuildMessagingHost(services =>
            services.AddScoped<IInboxTransactionRunner>(sp => new FakeInboxTransactionRunner(
                sp.GetRequiredService<IUnitOfWorkFactory>()
            ))
        );
        var executor = _CreateExecutor(
            host,
            _InvokerReturningCallback(inScope: true),
            new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.Transactional }
        );

        // when
        var result = await executor.ExecuteAsync(_CreateTransactionalMessage(), host, _CreateDescriptor(), AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        var rows = await _PublishedRowsAsync(host);
        rows.Select(row => row.Name).Should().Equal(_CallbackName);
        rows[0].IsEnlisted.Should().BeTrue();
    }

    [Fact]
    public async Task callback_response_should_not_be_published_when_the_handler_returned_an_error()
    {
        // given — a handler that set its response before it returned the error
        await using var host = _BuildMessagingHost();
        var executor = _CreateExecutor(
            host,
            _InvokerReturningCallback(inScope: false, Error.Conflict("order:closed", "The order is closed.")),
            new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.ProcessLocal }
        );

        // when
        var result = await executor.ExecuteAsync(_CreateMediumMessage(), host, _CreateDescriptor(), AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Fact]
    public async Task non_transactional_tier_callback_response_should_be_written_autonomously_without_a_scope()
    {
        // given — no unit of work is bound on this tier, so the response is an autonomous durable write
        await using var host = _BuildMessagingHost();
        var countingProvider = new ScopeCountingServiceProvider(host);
        var executor = _CreateExecutor(
            countingProvider,
            _InvokerReturningCallback(inScope: false),
            new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.ProcessLocal }
        );

        // when — no inbox key and a non-transactional tier: the executor invokes the consumer without a scope
        var result = await executor.ExecuteAsync(_CreateMediumMessage(), host, _CreateDescriptor(), AbortToken);

        // then — the row stands on its own, and the publish needed no DI scope of its own
        result.Succeeded.Should().BeTrue();
        var rows = await _PublishedRowsAsync(host);
        rows.Select(row => row.Name).Should().Equal(_CallbackName);
        rows[0].IsEnlisted.Should().BeFalse();
        countingProvider.ScopesCreated.Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task callback_response_should_fail_without_writing_a_row_when_type_or_name_is_restricted_to_queue(
        bool restrictByType,
        bool useInlineSingleLane
    )
    {
        // given — callbacks publish on Bus; restrict either the callback result type or a contract owning _CallbackName
        await using var host = _BuildMessagingHost(services =>
            services.ConfigureMessaging(messaging =>
            {
                if (restrictByType)
                {
                    if (useInlineSingleLane)
                    {
                        messaging.Message(CallbackOrderShipped.Topic, MessageLanes.Queue);
                    }
                    else
                    {
                        messaging.Message(CallbackOrderShipped.Topic, MessageLanes.Both);
                        messaging.RestrictTo<CallbackOrderShipped>(MessageLane.Queue);
                    }
                }
                else if (useInlineSingleLane)
                {
                    messaging.Message(QueueOnlyCallbackTarget.Topic, MessageLanes.Queue);
                }
                else
                {
                    messaging.Message(QueueOnlyCallbackTarget.Topic, MessageLanes.Both);
                    messaging.RestrictTo<QueueOnlyCallbackTarget>(MessageLane.Queue);
                }
            })
        );
        var executor = _CreateExecutor(
            host,
            _InvokerReturningCallback(inScope: false),
            new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.ProcessLocal }
        );

        // when
        var result = await executor.ExecuteAsync(_CreateMediumMessage(), host, _CreateDescriptor(), AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, CausalScope.IdMaxLength, "", true)]
    [InlineData(true, CausalScope.IdMaxLength + 1, "", false)]
    [InlineData(true, 5, "\r\n42", false)]
    [InlineData(false, CausalScope.IdMaxLength, "", true)]
    [InlineData(false, CausalScope.IdMaxLength + 1, "", false)]
    [InlineData(false, 5, "\r\n42", false)]
    public async Task should_keep_the_incoming_correlation_id_on_the_callback_only_when_a_message_can_carry_it(
        bool transactional,
        int prefixLength,
        string suffix,
        bool shouldKeepIncomingCorrelationId
    )
    {
        // given — an incoming correlation id at the indexable limit, one past it, or with a control character
        var incomingCorrelationId = new string('c', prefixLength) + suffix;
        FakeInboxTransactionRunner? runner = null;
        await using var host = _BuildMessagingHost(services =>
        {
            if (transactional)
            {
                services.AddScoped<IInboxTransactionRunner>(sp =>
                    runner = new FakeInboxTransactionRunner(sp.GetRequiredService<IUnitOfWorkFactory>())
                );
            }
        });
        var executor = _CreateExecutor(
            host,
            _InvokerReturningCallback(inScope: transactional),
            new MessagingOptions
            {
                MinimumInboxGuarantee = transactional ? InboxGuarantee.Transactional : InboxGuarantee.ProcessLocal,
            }
        );
        var incoming = transactional
            ? _CreateTransactionalMessage(incomingCorrelationId)
            : _CreateMediumMessage(incomingCorrelationId);

        // when
        var result = await executor.ExecuteAsync(incoming, host, _CreateDescriptor(), AbortToken);

        // then — the handler commits and the callback response is published with the expected correlation id
        result.Succeeded.Should().BeTrue();
        if (transactional)
        {
            runner.Should().NotBeNull();
            runner!.Committed.Should().BeTrue("the handler's transaction must stay committed");
            runner.Resource.Should().NotBeNull();
            runner.Resource!.IsCommitted.Should().BeTrue();
            runner.Resource.IsRolledBack.Should().BeFalse();
        }

        var rows = await _PublishedRowsAsync(host);
        rows.Select(row => row.Name).Should().Equal(_CallbackName);
        rows[0].IsEnlisted.Should().Be(transactional);

        var published = host.GetRequiredService<IMessageSerializer>().Deserialize(rows[0].Content!);
        published.Should().NotBeNull();
        var expectedCorrelationId = shouldKeepIncomingCorrelationId ? incomingCorrelationId : incoming.Origin.Id;
        published!.Headers[Headers.CorrelationId].Should().Be(expectedCorrelationId);
        published.Headers[Headers.CausationId].Should().Be(incoming.Origin.Id);
    }

    private sealed record QueueOnlyCallbackTarget(string Id)
    {
        public static readonly SignalTopic<QueueOnlyCallbackTarget> Topic = new("callbacks.order-shipped");
    }
}

public sealed class CallbackOrderShippedConsumer : IConsume<CallbackOrderShipped>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<CallbackOrderShipped> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}
