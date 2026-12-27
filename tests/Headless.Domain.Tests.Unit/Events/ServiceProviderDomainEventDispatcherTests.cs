// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Domain;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

#pragma warning disable MA0015 // Specify the parameter name in ArgumentException
namespace Tests;

public sealed class ServiceProviderDomainEventDispatcherTests : TestBase
{
    [Fact]
    public async Task should_preserve_envelope_across_repeated_dispatch_by_exact_runtime_payload_type()
    {
        var handler = new TrackingHandler();
        var services = _AddHandler(new ServiceCollection(), handler);
        var bus = _CreatePublisher(services);
        object payload = new TestLocalMessage("fact");
        EventContext<object> occurrence;
        using (EventEmissionScope.Begin(new EventEmissionContext("root", "parent", "tenant")))
        {
            occurrence = EventContext.Capture(payload);
        }

        await bus.DispatchAsync(occurrence, AbortToken);
        await bus.DispatchAsync(occurrence, AbortToken);

        handler.ReceivedMessages.Should().Equal("fact", "fact");
        handler.ReceivedContexts[0].Should().BeEquivalentTo(occurrence);
        handler.ReceivedContexts[1].Should().BeEquivalentTo(occurrence);
        handler.ReceivedContexts[1].CausationId.Should().Be("parent");
        EventEmissionScope.Current.Should().BeNull();
    }

    [Fact]
    public async Task should_make_handler_occurrence_the_parent_of_nested_emissions()
    {
        var child = new ChildCapturingHandler();
        var bus = _CreatePublisher(_AddHandler(new ServiceCollection(), child));
        var parent = EventContext.Capture(new TestLocalMessage("parent"));

        await bus.DispatchAsync(parent, AbortToken);

        child.Child!.CorrelationId.Should().Be(parent.CorrelationId);
        child.Child.CausationId.Should().Be(parent.EventId);
        child.Child.EventId.Should().NotBe(parent.EventId);
        EventEmissionScope.Current.Should().BeNull();
    }

    private sealed class ChildCapturingHandler : IDomainEventHandler<TestLocalMessage>
    {
        public EventContext<object>? Child { get; private set; }

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            Child = EventContext.Capture<object>(new TestLocalMessage("child"));
            return ValueTask.CompletedTask;
        }
    }

    #region Test Infrastructure

    private sealed record TestLocalMessage(string Value);

    private sealed class TrackingHandler : IDomainEventHandler<TestLocalMessage>
    {
        public List<string> ReceivedMessages { get; } = [];
        public List<CancellationToken> ReceivedTokens { get; } = [];
        public List<EventContext<TestLocalMessage>> ReceivedContexts { get; } = [];

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            ReceivedMessages.Add(context.Payload.Value);
            ReceivedTokens.Add(cancellationToken);
            ReceivedContexts.Add(context);
            return ValueTask.CompletedTask;
        }
    }

    [DomainEventHandlerOrder(-10)]
    private sealed class OrderedHandlerNegative10(List<string> invocationOrder) : IDomainEventHandler<TestLocalMessage>
    {
        public List<string> InvocationOrder { get; } = invocationOrder;

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            InvocationOrder.Add("Negative10");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OrderedHandlerDefault(List<string> invocationOrder) : IDomainEventHandler<TestLocalMessage>
    {
        public List<string> InvocationOrder { get; } = invocationOrder;

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            InvocationOrder.Add("Default0");
            return ValueTask.CompletedTask;
        }
    }

    [DomainEventHandlerOrder(10)]
    private sealed class OrderedHandlerPositive10(List<string> invocationOrder) : IDomainEventHandler<TestLocalMessage>
    {
        public List<string> InvocationOrder { get; } = invocationOrder;

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            InvocationOrder.Add("Positive10");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingHandler(string exceptionMessage = "Handler failed")
        : IDomainEventHandler<TestLocalMessage>
    {
        public bool WasInvoked { get; private set; }

        public string ExceptionMessage { get; } = exceptionMessage;

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            WasInvoked = true;
            throw new InvalidOperationException(ExceptionMessage);
        }
    }

    private sealed class FailingAndCancellingHandler(
        CancellationTokenSource cts,
        string exceptionMessage = "Handler failed"
    ) : IDomainEventHandler<TestLocalMessage>
    {
        public async ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            await cts.CancelAsync().ConfigureAwait(false);
            throw new InvalidOperationException(exceptionMessage);
        }
    }

    private sealed class TargetInvocationExceptionHandler : IDomainEventHandler<TestLocalMessage>
    {
        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            throw new TargetInvocationException(new ArgumentException("Inner exception message"));
        }
    }

    private sealed class TrackingAfterFailureHandler : IDomainEventHandler<TestLocalMessage>
    {
        public bool WasInvoked { get; private set; }

        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        )
        {
            WasInvoked = true;
            return ValueTask.CompletedTask;
        }
    }

    private static ServiceProviderDomainEventDispatcher _CreatePublisher(IServiceCollection services)
    {
        services.AddHeadlessDomainEventDispatcher();

        return (ServiceProviderDomainEventDispatcher)
            services.BuildServiceProvider().GetRequiredService<IDomainEventDispatcher>();
    }

    private static IServiceCollection _AddHandler<THandler>(IServiceCollection services, THandler handler)
        where THandler : class, IDomainEventHandler<TestLocalMessage>
    {
        // The instance comes first, so it is the one registration of its class.
        return services
            .AddSingleton<IDomainEventHandler<TestLocalMessage>>(handler)
            .AddDomainEventHandler<TestLocalMessage, THandler>();
    }

    #endregion

    #region DispatchAsync Tests

    [Fact]
    public async Task should_invoke_all_handlers_async()
    {
        // given
        var handler1 = new TrackingHandler();
        var handler2 = new TrackingAfterFailureHandler();
        var services = new ServiceCollection();
        _AddHandler(services, handler1);
        _AddHandler(services, handler2);
        var publisher = _CreatePublisher(services);
        var message = new TestLocalMessage("test-value");

        // when
        await publisher.DispatchAsync(EventContext.Capture(message), AbortToken);

        // then
        handler1.ReceivedMessages.Should().ContainSingle().Which.Should().Be("test-value");
        handler2.WasInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task should_invoke_handlers_in_order_async()
    {
        // given
        var invocationOrder = new List<string>();
        var services = new ServiceCollection();
        _AddHandler(services, new OrderedHandlerPositive10(invocationOrder));
        _AddHandler(services, new OrderedHandlerNegative10(invocationOrder));
        _AddHandler(services, new OrderedHandlerDefault(invocationOrder));
        var publisher = _CreatePublisher(services);

        // when
        await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")), AbortToken);

        // then
        invocationOrder.Should().ContainInOrder("Negative10", "Default0", "Positive10");
    }

    [Fact]
    public async Task should_invoke_handlers_with_default_order_zero_async()
    {
        // given
        var invocationOrder = new List<string>();
        var services = new ServiceCollection();
        // Two handlers where one keeps the default order (0) - explicit orders still win
        _AddHandler(services, new OrderedHandlerDefault(invocationOrder));
        _AddHandler(services, new OrderedHandlerNegative10(invocationOrder));
        var publisher = _CreatePublisher(services);

        // when
        await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")), AbortToken);

        // then - Negative10 (-10) should come before Default0 (0)
        invocationOrder.Should().ContainInOrder("Negative10", "Default0");
    }

    [Fact]
    public async Task should_unwrap_target_invocation_exception_async()
    {
        // given
        var services = new ServiceCollection();
        _AddHandler(services, new TargetInvocationExceptionHandler());
        var publisher = _CreatePublisher(services);

        // when
        var act = async () =>
            await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")), AbortToken);

        // then - inner exception should be thrown, not TargetInvocationException
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("Inner exception message");
    }

    [Fact]
    public async Task should_pass_cancellation_token_to_handlers()
    {
        // given
        var handler = new TrackingHandler();
        var services = new ServiceCollection();
        _AddHandler(services, handler);
        var publisher = _CreatePublisher(services);
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        // when
        await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")), token);

        // then
        handler.ReceivedTokens.Should().ContainSingle().Which.Should().Be(token);
    }

    [Fact]
    public async Task should_throw_single_exception_when_one_handler_fails_async()
    {
        // given
        var failingHandler = new FailingHandler("Async failure");
        var services = new ServiceCollection();
        _AddHandler(services, failingHandler);
        var publisher = _CreatePublisher(services);

        // when
        var act = async () => await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")));

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Async failure");
    }

    [Fact]
    public async Task should_throw_aggregate_exception_when_multiple_handlers_fail_async()
    {
        // given
        var failingHandler1 = new FailingHandler("Async failure 1");
        var failingHandler2 = new TargetInvocationExceptionHandler();
        var services = new ServiceCollection();
        _AddHandler(services, failingHandler1);
        _AddHandler(services, failingHandler2);
        var publisher = _CreatePublisher(services);

        // when
        var act = async () => await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")));

        // then
        var exception = (await act.Should().ThrowAsync<AggregateException>()).Which;
        exception.InnerExceptions.Should().HaveCount(2);
        exception.InnerExceptions.Select(e => e.Message).Should().Contain("Async failure 1", "Inner exception message");
    }

    [Fact]
    public async Task should_continue_after_handler_failure_async()
    {
        // given
        var failingHandler = new FailingHandler();
        var trackingHandler = new TrackingAfterFailureHandler();
        var services = new ServiceCollection();
        _AddHandler(services, failingHandler);
        _AddHandler(services, trackingHandler);
        var publisher = _CreatePublisher(services);

        // when
        var act = async () => await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")));

        // then
        await act.Should().ThrowAsync<Exception>();
        failingHandler.WasInvoked.Should().BeTrue();
        trackingHandler.WasInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task should_handle_no_registered_handlers_async()
    {
        // given
        var services = new ServiceCollection();
        var publisher = _CreatePublisher(services);

        // when
        var act = async () => await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")));

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_throw_when_cancellation_requested_before_handler_invocation()
    {
        // given — a pre-cancelled token must short-circuit the handler loop before any handler runs.
        var handler = new TrackingHandler();
        var services = new ServiceCollection();
        _AddHandler(services, handler);
        var publisher = _CreatePublisher(services);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () =>
            await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")), cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.ReceivedMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task should_preserve_prior_handler_exceptions_when_cancellation_is_requested_async()
    {
        // given
        using var cts = new CancellationTokenSource();
        var failingHandler = new FailingAndCancellingHandler(cts, "Initial failure");
        var trackingHandler = new TrackingHandler();
        var services = new ServiceCollection();
        _AddHandler(services, failingHandler);
        _AddHandler(services, trackingHandler);
        var publisher = _CreatePublisher(services);

        // when
        var act = async () =>
            await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("test")), cts.Token);

        // then
        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.WithMessage("Initial failure");
        trackingHandler.ReceivedMessages.Should().BeEmpty();
    }

    #endregion

    #region Object-typed envelope runtime dispatch

    [Fact]
    public async Task should_dispatch_to_runtime_type_handlers_via_object_typed_envelope()
    {
        // An object-typed envelope must resolve concrete payload handlers rather than object handlers.
        var handler = new TrackingHandler();
        var services = new ServiceCollection();
        _AddHandler(services, handler);
        var publisher = _CreatePublisher(services);
        object message = new TestLocalMessage("runtime-typed-async");
        using var cts = new CancellationTokenSource();

        // when
        await publisher.DispatchAsync(EventContext.Capture(message), cts.Token);

        // then
        handler.ReceivedMessages.Should().ContainSingle().Which.Should().Be("runtime-typed-async");
        handler.ReceivedTokens.Should().ContainSingle().Which.Should().Be(cts.Token);
    }

    [Fact]
    public async Task should_propagate_handler_failure_through_object_typed_envelope()
    {
        // given — the generic path's exception semantics must flow through the route.
        var services = new ServiceCollection();
        _AddHandler(services, new FailingHandler("runtime dispatch failure"));
        var publisher = _CreatePublisher(services);
        object message = new TestLocalMessage("test");

        // when
        var act = async () => await publisher.DispatchAsync(EventContext.Capture(message), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("runtime dispatch failure");
    }

    #endregion

    #region Handler Order Tests

    [Fact]
    public async Task should_keep_the_order_on_every_dispatch()
    {
        // given - use same publisher instance for multiple calls
        var invocationOrder = new List<string>();
        var services = new ServiceCollection();
        _AddHandler(services, new OrderedHandlerPositive10(invocationOrder));
        _AddHandler(services, new OrderedHandlerDefault(invocationOrder));
        var publisher = _CreatePublisher(services);

        // when - publish repeatedly against the same cached order
        await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("first")), AbortToken);
        await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("second")), AbortToken);
        await publisher.DispatchAsync(EventContext.Capture(new TestLocalMessage("third")), AbortToken);

        // then - all should maintain same order (cache is shared)
        // Expected: Default0, Positive10 repeated 3 times
        invocationOrder.Should().HaveCount(6);
        invocationOrder
            .Should()
            .ContainInOrder("Default0", "Positive10", "Default0", "Positive10", "Default0", "Positive10");
    }

    #endregion

    #region Handler Presence Tests

    [Fact]
    public void should_report_handler_for_closed_registration_only_for_that_payload()
    {
        var dispatcher = _CreatePublisher(_AddHandler(new ServiceCollection(), new TrackingHandler()));

        dispatcher.HasHandler(typeof(TestLocalMessage)).Should().BeTrue();
        dispatcher.HasHandler(typeof(UnhandledMessage)).Should().BeFalse();
    }

    [Fact]
    public void should_report_handler_for_open_generic_registration()
    {
        var services = new ServiceCollection().AddDomainEventHandler(typeof(EveryEventHandler<>));
        var dispatcher = _CreatePublisher(services.AddSingleton(new List<string>()));

        dispatcher.HasHandler(typeof(UnhandledMessage)).Should().BeTrue();
    }

    [Fact]
    public void should_report_no_handler_when_the_handlers_of_a_payload_were_removed()
    {
        var services = _AddHandler(new ServiceCollection(), new TrackingHandler());
        services.RemoveAll<IDomainEventHandler<TestLocalMessage>>();

        _CreatePublisher(services).HasHandler(typeof(TestLocalMessage)).Should().BeFalse();
    }

    private sealed record UnhandledMessage;

    #endregion

    #region Registration Tests

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_a_handler_registered_by_hand_and_by_its_module_once(bool moduleFirst)
    {
        // given
        var log = new List<string>();
        var services = new ServiceCollection().AddSingleton(log);

        if (moduleFirst)
        {
            services.AddModule<LettersModule>();
            services.AddScoped<IDomainEventHandler<TestLocalMessage>, HandlerB>();
        }
        else
        {
            services.AddScoped<IDomainEventHandler<TestLocalMessage>, HandlerB>();
            services.AddModule<LettersModule>();
        }

        // when
        await _CreatePublisher(services)
            .DispatchAsync(EventContext.Capture<object>(new TestLocalMessage("once")), AbortToken);

        // then - and the hand registration does not move its handler to the front
        log.Should().Equal("A", "B");
    }

    [Fact]
    public async Task should_run_the_last_registered_instance_of_a_handler_class()
    {
        // given
        var first = new TrackingHandler();
        var last = new TrackingHandler();
        var services = new ServiceCollection()
            .AddDomainEventHandler<TestLocalMessage, TrackingHandler>()
            .AddSingleton<IDomainEventHandler<TestLocalMessage>>(first)
            .AddSingleton<IDomainEventHandler<TestLocalMessage>>(last);

        // when
        await _CreatePublisher(services).DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);

        // then
        first.ReceivedMessages.Should().BeEmpty();
        last.ReceivedMessages.Should().Equal("x");
    }

    [Fact]
    public async Task should_keep_a_factory_that_names_the_class_when_the_module_comes_after_it()
    {
        // given
        var configured = new TrackingHandler();
        var services = new ServiceCollection()
            .AddScoped<IDomainEventHandler<TestLocalMessage>, TrackingHandler>(_ => configured)
            .AddDomainEventHandler<TestLocalMessage, TrackingHandler>();

        // when
        await _CreatePublisher(services).DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);

        // then
        services
            .Count(descriptor => descriptor.ServiceType == typeof(IDomainEventHandler<TestLocalMessage>))
            .Should()
            .Be(1);
        configured.ReceivedMessages.Should().Equal("x");
    }

    [Fact]
    public async Task should_run_every_handler_that_one_decorator_class_wraps()
    {
        // given handlers that a decorator replaced, as a decoration helper does
        var log = new List<string>();
        var services = new ServiceCollection()
            .AddDomainEventHandler<TestLocalMessage, HandlerA>()
            .AddDomainEventHandler<TestLocalMessage, HandlerB>();
        services.RemoveAll<IDomainEventHandler<TestLocalMessage>>();
        services.AddScoped<IDomainEventHandler<TestLocalMessage>>(_ => new Decorator(new HandlerA(log)));
        services.AddScoped<IDomainEventHandler<TestLocalMessage>>(_ => new Decorator(new HandlerB(log)));

        // when
        await _CreatePublisher(services).DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);

        // then
        log.Should().Equal("A", "B");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_as_a_circular_dependency_when_a_decorator_is_registered_as_a_handler(bool beside)
    {
        // given
        var services = new ServiceCollection().AddSingleton(new List<string>());

        if (beside)
        {
            services.AddDomainEventHandler<TestLocalMessage, HandlerA>();
        }

        services.AddDomainEventHandler<TestLocalMessage, Decorator>();
        var dispatcher = _CreatePublisher(services);

        // when
        var act = async () => await dispatcher.DispatchAsync(EventContext.Capture(new TestLocalMessage("x")));

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*circular dependency*");
    }

    [Fact]
    public async Task should_run_a_handler_twice_when_it_is_registered_after_a_decorator_registered_as_a_handler()
    {
        // given - the decorator gets the last registration, as every single service does
        var log = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(log)
            .AddDomainEventHandler<TestLocalMessage, Decorator>()
            .AddDomainEventHandler<TestLocalMessage, HandlerA>();

        // when
        await _CreatePublisher(services).DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);

        // then
        log.Should().Equal("A", "A");
    }

    private sealed class Decorator(IDomainEventHandler<TestLocalMessage> inner) : IDomainEventHandler<TestLocalMessage>
    {
        public ValueTask HandleAsync(
            EventContext<TestLocalMessage> context,
            CancellationToken cancellationToken = default
        ) => inner.HandleAsync(context, cancellationToken);
    }

    [Fact]
    public async Task should_sort_again_when_a_factory_returns_another_class()
    {
        // given
        var log = new List<string>();
        IDomainEventHandler<TestLocalMessage> current = new HandlerA(log);
        var services = new ServiceCollection()
            .AddSingleton(log)
            .AddDomainEventHandler<TestLocalMessage, HandlerB>()
            .AddTransient(_ => current);
        var dispatcher = _CreatePublisher(services);

        // when
        await dispatcher.DispatchAsync(EventContext.Capture(new TestLocalMessage("1")), AbortToken);
        current = new HandlerC(log);
        await dispatcher.DispatchAsync(EventContext.Capture(new TestLocalMessage("2")), AbortToken);

        // then
        log.Should().Equal("A", "B", "B", "C");
    }

    [Fact]
    public async Task should_throw_and_name_the_call_when_a_known_handler_has_no_route()
    {
        // given
        var services = new ServiceCollection()
            .AddSingleton(new List<string>())
            .AddScoped<IDomainEventHandler<TestLocalMessage>, HandlerA>();
        var dispatcher = _CreatePublisher(services);
        var typed = async () => await dispatcher.DispatchAsync(EventContext.Capture(new TestLocalMessage("x")));
        var untyped = async () =>
            await dispatcher.DispatchAsync(EventContext.Capture<object>(new TestLocalMessage("x")));
        var ask = () => dispatcher.HasHandler(typeof(TestLocalMessage));

        // then
        const string message = "*TestLocalMessage*AddModule<AppModule>()*AddDomainEventHandler<TPayload, THandler>()*";
        await typed.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        await untyped.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        ask.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public async Task should_throw_and_name_the_call_when_a_handler_of_every_event_has_no_route()
    {
        var services = new ServiceCollection()
            .AddSingleton(new List<string>())
            .AddScoped(typeof(IDomainEventHandler<>), typeof(EveryEventHandler<>));
        var dispatcher = _CreatePublisher(services);

        var act = async () => await dispatcher.DispatchAsync(EventContext.Capture(new UnhandledMessage()));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*services.AddDomainEventHandler(typeof(THandler<>))*");
    }

    [Fact]
    public async Task should_run_a_handler_of_every_event_beside_the_handlers_of_one()
    {
        // given
        var log = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(log)
            .AddDomainEventHandler(typeof(EveryEventHandler<>))
            .AddDomainEventHandler(typeof(EveryEventHandler<>))
            .AddDomainEventHandler<TestLocalMessage, HandlerA>();
        var dispatcher = _CreatePublisher(services);

        // when
        await dispatcher.DispatchAsync(EventContext.Capture<object>(new TestLocalMessage("x")), AbortToken);
        await dispatcher.DispatchAsync(EventContext.Capture<object>(new UnhandledMessage()), AbortToken);
        await dispatcher.DispatchAsync(EventContext.Capture(new object()), AbortToken);

        // then
        log.Should().Equal("Every TestLocalMessage", "A", "Every UnhandledMessage", "Every Object");
    }

    [Fact]
    public async Task should_skip_an_event_that_breaks_a_constraint_of_a_handler_of_every_event()
    {
        // given
        var log = new List<string>();
        var services = new ServiceCollection().AddSingleton(log).AddDomainEventHandler(typeof(AuditedEventHandler<>));
        var dispatcher = _CreatePublisher(services);

        // when
        await dispatcher.DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);
        await dispatcher.DispatchAsync(EventContext.Capture(new AuditedMessage()), AbortToken);

        // then
        log.Should().Equal("Audited AuditedMessage");
    }

    [Fact]
    public async Task should_run_a_plain_service_in_a_host_with_a_handler_of_every_event_that_skips_its_event()
    {
        // given - the container cannot say which of the two registrations answers for the event
        var log = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(log)
            .AddDomainEventHandler(typeof(AuditedEventHandler<>))
            .AddScoped<IDomainEventHandler<TestLocalMessage>, HandlerA>();

        // when
        await _CreatePublisher(services).DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);

        // then
        log.Should().Equal("A");
    }

    [Fact]
    public async Task should_run_a_handler_of_every_event_that_a_generic_class_contains()
    {
        // given
        var log = new List<string>();
        var services = new ServiceCollection().AddSingleton(log).AddDomainEventHandler(typeof(Container<>.Handler));

        // when
        await _CreatePublisher(services).DispatchAsync(EventContext.Capture(new TestLocalMessage("x")), AbortToken);

        // then
        log.Should().Equal("Contained TestLocalMessage");
    }

    [Theory]
    [InlineData(typeof(HandlerA))]
    [InlineData(typeof(EveryEventHandler<TestLocalMessage>))]
    [InlineData(typeof(EntityHandler<>))]
    [InlineData(typeof(List<>))]
    [InlineData(typeof(IDomainEventHandler<>))]
    public void should_refuse_a_type_that_does_not_handle_every_event(Type handlerType)
    {
        var act = () => new ServiceCollection().AddDomainEventHandler(handlerType);

        act.Should().Throw<ArgumentException>().WithMessage("*AddDomainEventHandler<TPayload, THandler>()*");
    }

    [Fact]
    public async Task should_refuse_a_struct_payload()
    {
        var dispatcher = _CreatePublisher(new ServiceCollection());

        var act = async () => await dispatcher.DispatchAsync(EventContext.Capture<object>(42));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'System.Int32' is a struct*");
    }

    private interface IAudited;

    private sealed record AuditedMessage : IAudited;

    private abstract class LoggingHandler<T>(List<string> log, string entry) : IDomainEventHandler<T>
        where T : class
    {
        public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken = default)
        {
            log.Add(entry);

            return ValueTask.CompletedTask;
        }
    }

    private sealed class HandlerA(List<string> log) : LoggingHandler<TestLocalMessage>(log, "A");

    private sealed class HandlerB(List<string> log) : LoggingHandler<TestLocalMessage>(log, "B");

    private sealed class HandlerC(List<string> log) : LoggingHandler<TestLocalMessage>(log, "C");

    [DomainEventHandlerOrder(-1)]
    private sealed class EveryEventHandler<T>(List<string> log) : LoggingHandler<T>(log, "Every " + typeof(T).Name)
        where T : class;

    private sealed class AuditedEventHandler<T>(List<string> log) : LoggingHandler<T>(log, "Audited " + typeof(T).Name)
        where T : class, IAudited;

    private sealed class EntityHandler<T>(List<string> log) : LoggingHandler<EntityCreatedEventData<T>>(log, "Entity");

    private static class Container<T>
        where T : class
    {
        public sealed class Handler(List<string> log) : LoggingHandler<T>(log, "Contained " + typeof(T).Name);
    }

    // Stands in for the module the build generates.
    private sealed class LettersModule : IModule
    {
        public static void Register(IServiceCollection services) =>
            services
                .AddDomainEventHandler<TestLocalMessage, HandlerB>()
                .AddDomainEventHandler<TestLocalMessage, HandlerA>();
    }

    #endregion
}
