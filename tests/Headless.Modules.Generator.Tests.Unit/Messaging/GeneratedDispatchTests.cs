// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.Loader;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Messaging;

/// <summary>What the consumers compiled by <see cref="GeneratedDispatchTests"/> did, read back by the test.</summary>
public sealed class DispatchProbe
{
    public List<string> Calls { get; } = [];
}

/// <summary>
/// Runs generated dispatchers: compiles a consumer assembly through the generator, loads it, registers its module into a
/// catalog, and invokes the dispatch the catalog received, so the test sees what the emitted code does at run time.
/// </summary>
public sealed class GeneratedDispatchTests : TestBase
{
    private const string _Source = """
        using Headless.Primitives;
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;

        namespace Billing;

        public sealed record InvoiceIssued(string Number);
        public sealed record InvoicePaid(string Number);

        [BusConsumer("billing.invoice-projection")]
        public sealed class InvoiceProjection(Tests.Messaging.DispatchProbe probe)
            : IConsume<InvoiceIssued>, IConsume<InvoicePaid>, IConsumerLifecycle, IDisposable
        {
            ValueTask<Result> IConsume<InvoiceIssued>.ConsumeAsync(ConsumeContext<InvoiceIssued> context, CancellationToken cancellationToken)
            {
                probe.Calls.Add("issued:" + context.Message.Number);
                return ValueTask.FromResult(Result.Success);
            }

            public ValueTask<Result> ConsumeAsync(ConsumeContext<InvoicePaid> context, CancellationToken cancellationToken)
            {
                probe.Calls.Add("paid:" + context.Message.Number);
                return ValueTask.FromResult(Result.Success);
            }

            public ValueTask OnStartingAsync(CancellationToken cancellationToken)
            {
                probe.Calls.Add("starting");
                return default;
            }

            public ValueTask OnStoppingAsync(CancellationToken cancellationToken)
            {
                probe.Calls.Add("stopping");
                throw new InvalidOperationException("A failing stop hook must not mask the delivery.");
            }

            public void Dispose() => probe.Calls.Add("disposed");
        }

        public sealed record PriceChanged(string Number);

        [BusConsumer("billing.price-cache", EveryInstance = true)]
        public sealed class PriceCache(Tests.Messaging.DispatchProbe probe) : IConsume<PriceChanged>, IOnSubscriptionEstablished, IDisposable
        {
            public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken)
            {
                probe.Calls.Add("price:" + context.Message.Number);
                return ValueTask.FromResult(Result.Success);
            }

            public ValueTask OnSubscriptionEstablishedAsync(SubscriptionEstablishedContext context, CancellationToken cancellationToken)
            {
                probe.Calls.Add("established:" + context.Generation);
                return default;
            }

            public void Dispose() => probe.Calls.Add("disposed");
        }

        public sealed record GetQuote(string Number);
        public sealed record Quote(string Number);

        [QueueConsumer("pricing.get-quote")]
        public sealed class GetQuoteResponder(Tests.Messaging.DispatchProbe probe) : IRespond<GetQuote, Quote>
        {
            async ValueTask<Result<Quote>> IRespond<GetQuote, Quote>.RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken)
            {
                await Task.Yield();
                probe.Calls.Add("quote:" + context.Message.Number);
                return string.Equals(context.Message.Number, "NONE", StringComparison.Ordinal) ? new NotFoundError("quote:not_found", "There is no quote.") : new Quote("Q-" + context.Message.Number);
            }
        }
        """;

    // Two public constructors and no preferred one: which runs depends on what the delivery's scope can resolve.
    private const string _OverloadedConstructorSource = """
        using Headless.Primitives;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;

        namespace Billing;

        public sealed record LedgerPosted(string Number);

        public sealed class LedgerClock;

        [BusConsumer("billing.ledger-audit")]
        public sealed class LedgerAudit : IConsume<LedgerPosted>
        {
            private readonly Tests.Messaging.DispatchProbe _probe;
            private readonly string _constructor;

            public LedgerAudit(Tests.Messaging.DispatchProbe probe)
            {
                _probe = probe;
                _constructor = "short";
            }

            public LedgerAudit(Tests.Messaging.DispatchProbe probe, LedgerClock clock)
            {
                _probe = probe;
                _constructor = "long";
            }

            public ValueTask<Result> ConsumeAsync(ConsumeContext<LedgerPosted> context, CancellationToken cancellationToken)
            {
                _probe.Calls.Add(_constructor + ":" + context.Message.Number);
                return ValueTask.FromResult(Result.Success);
            }
        }
        """;

    // Two public constructors, one preferred: the preferred one runs even where the longer one could resolve.
    private const string _PreferredConstructorSource = """
        using Headless.Primitives;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;
        using Microsoft.Extensions.DependencyInjection;

        namespace Billing;

        public sealed record LedgerPosted(string Number);

        public sealed class LedgerClock;

        [BusConsumer("billing.ledger-audit")]
        public sealed class LedgerAudit : IConsume<LedgerPosted>
        {
            private readonly Tests.Messaging.DispatchProbe _probe;
            private readonly string _constructor;

            [ActivatorUtilitiesConstructor]
            public LedgerAudit(Tests.Messaging.DispatchProbe probe)
            {
                _probe = probe;
                _constructor = "preferred";
            }

            public LedgerAudit(Tests.Messaging.DispatchProbe probe, LedgerClock clock)
            {
                _probe = probe;
                _constructor = "long";
            }

            public ValueTask<Result> ConsumeAsync(ConsumeContext<LedgerPosted> context, CancellationToken cancellationToken)
            {
                _probe.Calls.Add(_constructor + ":" + context.Message.Number);
                return ValueTask.FromResult(Result.Success);
            }
        }
        """;

    // Two batch contracts on one class, one implemented explicitly, with lifecycle hooks and a disposal.
    private const string _BatchSource = """
        using Headless.Primitives;
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Messaging;

        namespace Billing;

        public sealed record OrderPlaced(string Number);
        public sealed record OrderCancelled(string Number);

        [QueueConsumer("billing.order-projection")]
        public sealed class OrderProjection(Tests.Messaging.DispatchProbe probe)
            : IConsumeBatch<OrderPlaced>, IConsumeBatch<OrderCancelled>, IConsumerLifecycle, IDisposable
        {
            ValueTask<Result> IConsumeBatch<OrderPlaced>.ConsumeAsync(ConsumeBatchContext<OrderPlaced> context, CancellationToken cancellationToken)
            {
                foreach (var member in context.Messages)
                {
                    probe.Calls.Add("placed:" + member.Message.Number);
                }

                return ValueTask.FromResult(Result.Success);
            }

            public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<OrderCancelled> context, CancellationToken cancellationToken)
            {
                probe.Calls.Add("cancelled:" + context.Messages.Count);
                return ValueTask.FromResult(Result.Success);
            }

            public ValueTask OnStartingAsync(CancellationToken cancellationToken)
            {
                probe.Calls.Add("starting");
                return default;
            }

            public ValueTask OnStoppingAsync(CancellationToken cancellationToken)
            {
                probe.Calls.Add("stopping");
                return default;
            }

            public void Dispose() => probe.Calls.Add("disposed");
        }
        """;

    private const string _InvoiceProjection = "billing.invoice-projection";

    private const string _PriceCache = "billing.price-cache";

    private const string _GetQuote = "pricing.get-quote";

    [Fact]
    public async Task should_invoke_the_consume_overload_that_matches_the_typed_context()
    {
        // given
        var declarations = _RegisterGeneratedModule(out var messageTypes);
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();
        var probe = provider.GetRequiredService<DispatchProbe>();

        // when
        (
            await declarations[0].Dispatch!(provider, _Context(messageTypes["InvoicePaid"], "INV-2"), AbortToken)
        ).ThrowIfFailed();
        (
            await declarations[0].Dispatch!(provider, _Context(messageTypes["InvoiceIssued"], "INV-1"), AbortToken)
        ).ThrowIfFailed();

        // then
        probe
            .Calls.Should()
            .Equal(
                "starting",
                "paid:INV-2",
                "stopping",
                "disposed",
                "starting",
                "issued:INV-1",
                "stopping",
                "disposed"
            );
    }

    [Fact]
    public async Task should_hand_every_message_of_a_class_its_one_dispatcher_and_reject_other_messages()
    {
        // when
        var declarations = _RegisterGeneratedModule(out _);

        // then
        var projection = declarations
            .Where(x => string.Equals(x.Identity, _InvoiceProjection, StringComparison.Ordinal))
            .ToList();
        projection.Select(x => x.MessageType.Name).Should().Equal("InvoiceIssued", "InvoicePaid");
        projection.Should().OnlyContain(x => x.Lane == MessageLane.Bus);
        projection[0].Dispatch.Should().Be(projection[1].Dispatch);

        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();
        var unrelated = _Context(typeof(UnrelatedMessage), "X-1");
        var dispatch = () => declarations[0].Dispatch!(provider, unrelated, AbortToken).AsTask();
        await dispatch
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*InvoiceProjection*UnrelatedMessage*");
    }

    [Fact]
    public async Task should_build_the_consumer_from_its_container_registration_and_leave_it_to_the_container()
    {
        // given - an application registration, or a decorator around it, must not be bypassed
        var declarations = _RegisterGeneratedModule(out var messageTypes);
        var probe = new DispatchProbe();
        var consumerType = declarations[0].ConsumerType;
        var services = new ServiceCollection().AddSingleton(probe);
        services.AddSingleton(consumerType, sp =>
        {
            probe.Calls.Add("resolved");
            return ActivatorUtilities.CreateInstance(sp, consumerType);
        });
        await using var provider = services.BuildServiceProvider();

        // when
        (
            await declarations[0].Dispatch!(provider, _Context(messageTypes["InvoicePaid"], "INV-2"), AbortToken)
        ).ThrowIfFailed();
        (
            await declarations[0].Dispatch!(provider, _Context(messageTypes["InvoicePaid"], "INV-3"), AbortToken)
        ).ThrowIfFailed();

        // then - one container instance served both deliveries, and the dispatcher never disposed it
        probe
            .Calls.Should()
            .Equal("resolved", "starting", "paid:INV-2", "stopping", "starting", "paid:INV-3", "stopping");
    }

    [Fact]
    public void should_hand_messaging_the_subscription_hook_of_an_every_instance_class_that_implements_it()
    {
        // when
        var declarations = _RegisterGeneratedModule(out _);

        // then
        declarations
            .Single(x => string.Equals(x.Identity, _PriceCache, StringComparison.Ordinal))
            .OnSubscriptionEstablished.Should()
            .NotBeNull();
        declarations
            .Where(x => string.Equals(x.Identity, _InvoiceProjection, StringComparison.Ordinal))
            .Should()
            .OnlyContain(x => x.OnSubscriptionEstablished == null);
    }

    [Fact]
    public async Task should_run_the_subscription_hook_on_an_instance_it_constructs_and_dispose_it()
    {
        // given
        var hook = _RegisterGeneratedModule(out _)
            .Single(x => string.Equals(x.Identity, _PriceCache, StringComparison.Ordinal))
            .OnSubscriptionEstablished!;
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();

        // when
        await hook(
            provider,
            new SubscriptionEstablishedContext(_PriceCache, ["prices"], IsReconnect: true, 2),
            AbortToken
        );

        // then
        provider.GetRequiredService<DispatchProbe>().Calls.Should().Equal("established:2", "disposed");
    }

    [Fact]
    public async Task should_run_the_subscription_hook_and_the_deliveries_on_the_same_container_registration()
    {
        // given
        var declarations = _RegisterGeneratedModule(out var messageTypes);
        var priceCache = declarations.Single(x => string.Equals(x.Identity, _PriceCache, StringComparison.Ordinal));
        var probe = new DispatchProbe();
        var services = new ServiceCollection().AddSingleton(probe);
        services.AddSingleton(priceCache.ConsumerType, sp =>
        {
            probe.Calls.Add("resolved");
            return ActivatorUtilities.CreateInstance(sp, priceCache.ConsumerType);
        });
        await using var provider = services.BuildServiceProvider();

        // when
        await priceCache.OnSubscriptionEstablished!(
            provider,
            new SubscriptionEstablishedContext(_PriceCache, ["prices"], IsReconnect: false, 1),
            AbortToken
        );
        (
            await priceCache.Dispatch!(provider, _Context(messageTypes["PriceChanged"], "SKU-1"), AbortToken)
        ).ThrowIfFailed();

        // then
        probe.Calls.Should().Equal("resolved", "established:1", "price:SKU-1");
    }

    [Fact]
    public void should_declare_a_responder_on_the_queue_lane_with_its_response_type()
    {
        // when
        var declarations = _RegisterGeneratedModule(out var messageTypes);

        // then
        var responder = declarations.Single(x => string.Equals(x.Identity, _GetQuote, StringComparison.Ordinal));
        responder.Lane.Should().Be(MessageLane.Queue);
        responder.MessageType.Should().Be(messageTypes["GetQuote"]);
        responder.ResponseType.Should().Be(messageTypes["Quote"]);
        declarations
            .Where(x => !string.Equals(x.Identity, _GetQuote, StringComparison.Ordinal))
            .Should()
            .OnlyContain(x => x.ResponseType == null);
    }

    [Fact]
    public async Task should_record_the_value_respond_async_returned_as_the_reply_and_leave_the_callback_response_empty()
    {
        // given
        var declarations = _RegisterGeneratedModule(out var messageTypes);
        var responder = declarations.Single(x => string.Equals(x.Identity, _GetQuote, StringComparison.Ordinal));
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();
        var context = _Context(messageTypes["GetQuote"], "7");

        // when
        (await responder.Dispatch!(provider, context, AbortToken)).ThrowIfFailed();

        // then
        provider.GetRequiredService<DispatchProbe>().Calls.Should().Equal("quote:7");
        context.ReplyType.Should().Be(messageTypes["Quote"]);
        context.Reply.Should().BeOfType(messageTypes["Quote"]);
        messageTypes["Quote"].GetProperty("Number")!.GetValue(context.Reply).Should().Be("Q-7");
        context.Response.Should().BeNull();
        context.ResponseType.Should().BeNull();
    }

    [Fact]
    public async Task should_return_the_error_of_a_responder_without_recording_a_reply()
    {
        // given
        var declarations = _RegisterGeneratedModule(out var messageTypes);
        var responder = declarations.Single(x => string.Equals(x.Identity, _GetQuote, StringComparison.Ordinal));
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();
        var context = _Context(messageTypes["GetQuote"], "NONE");

        // when
        var outcome = await responder.Dispatch!(provider, context, AbortToken);

        // then
        outcome.TryGetError(out var error).Should().BeTrue();
        error.Should().Be(new NotFoundError("quote:not_found", "There is no quote."));
        context.Reply.Should().BeNull();
        context.ReplyType.Should().BeNull();
    }

    [Fact]
    public async Task should_record_no_reply_for_a_plain_consumer()
    {
        // given
        var declarations = _RegisterGeneratedModule(out var messageTypes);
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();
        var context = _Context(messageTypes["InvoicePaid"], "INV-2");

        // when
        (await declarations[0].Dispatch!(provider, context, AbortToken)).ThrowIfFailed();

        // then
        context.Reply.Should().BeNull();
        context.ReplyType.Should().BeNull();
    }

    [Fact]
    public async Task should_pick_the_constructor_each_scope_can_resolve_when_a_consumer_has_several()
    {
        // given
        var declarations = _RegisterGeneratedModule(_OverloadedConstructorSource, out var messageTypes);
        var dispatch = declarations.Single().Dispatch!;
        var probe = new DispatchProbe();
        await using var withoutClock = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        await using var withClock = new ServiceCollection()
            .AddSingleton(probe)
            .AddSingleton(messageTypes["LedgerClock"])
            .BuildServiceProvider();

        // when
        (await dispatch(withoutClock, _Context(messageTypes["LedgerPosted"], "L-1"), AbortToken)).ThrowIfFailed();
        (await dispatch(withClock, _Context(messageTypes["LedgerPosted"], "L-2"), AbortToken)).ThrowIfFailed();

        // then - the longest resolvable constructor, chosen per delivery, as the container would choose it
        probe.Calls.Should().Equal("short:L-1", "long:L-2");
    }

    [Fact]
    public async Task should_build_a_consumer_through_its_preferred_constructor_when_it_marks_one()
    {
        // given
        var declarations = _RegisterGeneratedModule(_PreferredConstructorSource, out var messageTypes);
        var dispatch = declarations.Single().Dispatch!;
        var probe = new DispatchProbe();
        await using var provider = new ServiceCollection()
            .AddSingleton(probe)
            .AddSingleton(messageTypes["LedgerClock"])
            .BuildServiceProvider();

        // when
        (await dispatch(provider, _Context(messageTypes["LedgerPosted"], "L-1"), AbortToken)).ThrowIfFailed();
        (await dispatch(provider, _Context(messageTypes["LedgerPosted"], "L-2"), AbortToken)).ThrowIfFailed();

        // then
        probe.Calls.Should().Equal("preferred:L-1", "preferred:L-2");
    }

    [Fact]
    public void should_declare_every_batch_message_of_a_class_with_its_one_batch_dispatch_and_no_single_dispatch()
    {
        // when
        var declarations = _RegisterGeneratedModule(_BatchSource, out _);

        // then
        declarations.Select(x => x.MessageType.Name).Should().Equal("OrderCancelled", "OrderPlaced");
        declarations.Should().OnlyContain(x => x.Lane == MessageLane.Queue && x.Dispatch == null);
        declarations[0].BatchDispatch.Should().NotBeNull().And.Be(declarations[1].BatchDispatch);
    }

    [Fact]
    public async Task should_invoke_the_batch_consume_overload_that_matches_the_typed_batch_context_inside_the_lifecycle_hooks()
    {
        // given
        var dispatch = _RegisterGeneratedModule(_BatchSource, out var messageTypes)[0].BatchDispatch!;
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();

        // when
        (
            await dispatch(provider, _BatchContext(messageTypes["OrderPlaced"], "ORD-1", "ORD-2"), AbortToken)
        ).ThrowIfFailed();
        (await dispatch(provider, _BatchContext(messageTypes["OrderCancelled"], "ORD-3"), AbortToken)).ThrowIfFailed();

        // then - the hooks run once per batch, not once per message
        provider
            .GetRequiredService<DispatchProbe>()
            .Calls.Should()
            .Equal(
                "starting",
                "placed:ORD-1",
                "placed:ORD-2",
                "stopping",
                "disposed",
                "starting",
                "cancelled:1",
                "stopping",
                "disposed"
            );
    }

    [Fact]
    public async Task should_reject_a_batch_of_a_message_the_class_does_not_consume_in_batches()
    {
        // given
        var dispatch = _RegisterGeneratedModule(_BatchSource, out _)[0].BatchDispatch!;
        await using var provider = new ServiceCollection().AddSingleton<DispatchProbe>().BuildServiceProvider();

        // when
        var act = () => dispatch(provider, _BatchContext(typeof(UnrelatedMessage), "X-1"), AbortToken).AsTask();

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*OrderProjection*batches*UnrelatedMessage*");
    }

    public sealed record UnrelatedMessage(string Number);

    private static IReadOnlyList<MessagingConsumerDeclaration> _RegisterGeneratedModule(
        out Dictionary<string, Type> messageTypes
    ) => _RegisterGeneratedModule(_Source, out messageTypes);

    private static IReadOnlyList<MessagingConsumerDeclaration> _RegisterGeneratedModule(
        string source,
        out Dictionary<string, Type> messageTypes
    )
    {
        GeneratorTestHelper.Run(source, out var diagnostics, out var compilation);
        diagnostics.Should().NotContain(x => x.Severity == DiagnosticSeverity.Error);

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;

        // A collectible context keeps each compiled copy of the source out of the test process's default context.
        var assembly = new AssemblyLoadContext(name: null, isCollectible: true).LoadFromStream(stream);
        messageTypes = assembly
            .GetTypes()
            .Where(type => !type.IsNested && string.Equals(type.Namespace, "Billing", StringComparison.Ordinal))
            .ToDictionary(type => type.Name, StringComparer.Ordinal);

        var module = assembly.GetType($"{GeneratorTestHelper.AssemblyName}.AppModule", throwOnError: true)!;
        var register = module.GetInterfaceMap(typeof(IMessagingModule)).TargetMethods.Single();
        var catalog = new MessagingCatalogBuilder();
        catalog.AddModule(module, builder => register.Invoke(null, [builder]));

        return catalog.Consumers;
    }

    /// <summary>Builds the typed batch context the runtime would hand the batch dispatcher for these messages.</summary>
    private static ConsumeBatchContext _BatchContext(Type messageType, params string[] numbers)
    {
        var memberType = typeof(ConsumeContext<>).MakeGenericType(messageType);
        var members = Array.CreateInstance(memberType, numbers.Length);
        for (var index = 0; index < numbers.Length; index++)
        {
            members.SetValue(_Context(messageType, numbers[index]), index);
        }

        var contextType = typeof(ConsumeBatchContext<>).MakeGenericType(messageType);
        var context = (ConsumeBatchContext)Activator.CreateInstance(contextType)!;
        contextType
            .GetProperty(
                nameof(ConsumeBatchContext<>.Messages),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(context, members);
        return context;
    }

    /// <summary>Builds the typed context the runtime would hand the dispatcher for one message.</summary>
    private static ConsumeContext _Context(Type messageType, string number)
    {
        var contextType = typeof(ConsumeContext<>).MakeGenericType(messageType);
        var context = (ConsumeContext)Activator.CreateInstance(contextType)!;
        contextType
            .GetProperty(
                nameof(ConsumeContext<>.Message),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .SetValue(context, Activator.CreateInstance(messageType, number));
        return context;
    }
}
