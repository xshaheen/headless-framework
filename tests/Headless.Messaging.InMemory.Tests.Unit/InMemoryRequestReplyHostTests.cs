// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.InMemory;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// A caller host and a responder host on one shared in-memory transport stand in for two services. The shared
/// request/reply conformance suite covers the outcomes every provider must show; these cover the ones that need host
/// wiring the suite keeps fixed, a contract version the two hosts disagree on and a responder clock that drifted.
/// </summary>
public sealed class InMemoryRequestReplyHostTests : TestBase
{
    private static readonly RequestOptions _Patient = new() { Timeout = TimeSpan.FromSeconds(10) };

    [Fact]
    public async Task should_fail_the_call_with_request_rejected_when_the_responder_rejects_the_contract_version()
    {
        // given — the caller sends version 2 of a contract the responder reads only at version 1
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var responder = await _StartResponderAsync(transport);
        await using var caller = await _StartCallerAsync(transport, legacyQuoteVersion: "2");

        // when
        var act = () =>
            caller
                .GetRequiredService<IRequestClient>()
                .RequestAsync<GetLegacyQuote, Quote>(
                    GetLegacyQuote.Topic,
                    new GetLegacyQuote("sku-1"),
                    _Patient,
                    AbortToken
                );

        // then
        var fault = (await act.Should().ThrowAsync<RequestFaultedException>()).Which;
        fault.Code.Should().Be(RequestFaultCodes.RequestRejected);
        responder.GetRequiredService<ResponderProbe>().Handled.Should().BeEmpty();
    }

    [Fact]
    public async Task should_time_out_without_a_reply_when_the_request_arrives_after_its_deadline()
    {
        // given — the responder's clock runs an hour ahead, so every request it receives has already expired
        var callerClock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var responderClock = new FakeTimeProvider(callerClock.GetUtcNow() + TimeSpan.FromHours(1));
        using var expiredOnReceive = new LogEventSignal("RequestExpiredOnReceive");
        var transport = new MemoryQueue(NullLogger<MemoryQueue>.Instance);
        await using var responder = await _StartResponderAsync(transport, responderClock, expiredOnReceive);
        await using var caller = await _StartCallerAsync(transport, timeProvider: callerClock);

        // when
        var call = caller
            .GetRequiredService<IRequestClient>()
            .RequestAsync<GetQuote, Quote>(
                GetQuote.Topic,
                new GetQuote("sku-1"),
                new RequestOptions { Timeout = TimeSpan.FromSeconds(1) },
                AbortToken
            );

        await expiredOnReceive.Seen.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        callerClock.Advance(TimeSpan.FromSeconds(1));

        // then — the responder drops it unanswered and never runs the handler; only the caller's timer ends the call
        await call.Awaiting(x => x).Should().ThrowAsync<RequestTimeoutException>();
        responder.GetRequiredService<ResponderProbe>().Handled.Should().BeEmpty();
    }

    private static async Task<ServiceProvider> _StartResponderAsync(
        MemoryQueue transport,
        TimeProvider? timeProvider = null,
        ILoggerProvider? loggerProvider = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (loggerProvider is not null)
            {
                logging.AddProvider(loggerProvider);
            }
        });
        services.AddSingleton<ResponderProbe>();
        services.ConfigureMessaging(messaging =>
        {
            _NameContracts(messaging, legacyQuoteVersion: "1");
            messaging.AddModule<PricingModule>();
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });

        // Registered last, so the host resolves the shared transport and, when given, the skewed clock.
        services.AddSingleton(transport);
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }

    private static async Task<ServiceProvider> _StartCallerAsync(
        MemoryQueue transport,
        string legacyQuoteVersion = "1",
        TimeProvider? timeProvider = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging => _NameContracts(messaging, legacyQuoteVersion));
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.AddRequestReply();
        });
        services.AddSingleton(transport);
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        return provider;
    }

    private static void _NameContracts(MessagingContributionBuilder messaging, string legacyQuoteVersion)
    {
        messaging.Message(GetQuote.Topic, MessageLanes.Queue);
        messaging.Message(GetLegacyQuote.Topic, MessageLanes.Queue, legacyQuoteVersion);
        messaging.Message(Quote.Topic, MessageLanes.Queue);
    }

    private sealed class LogEventSignal(string eventName) : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Seen => _seen.Task;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (string.Equals(eventId.Name, eventName, StringComparison.Ordinal))
            {
                _seen.TrySetResult();
            }
        }

        public void Dispose() { }
    }
}

public sealed record GetQuote(string Sku)
{
    public static readonly SignalTopic<GetQuote> Topic = new("pricing.get-quote");
}

public sealed record GetLegacyQuote(string Sku)
{
    public static readonly SignalTopic<GetLegacyQuote> Topic = new("pricing.get-legacy-quote");
}

public sealed record Quote(string Sku, decimal Price)
{
    public static readonly SignalTopic<Quote> Topic = new("pricing.quote");
}

public sealed class ResponderProbe
{
    public ConcurrentQueue<string> Handled { get; } = new();
}

public sealed class QuoteDesk(ResponderProbe probe) : IRespond<GetQuote, Quote>, IRespond<GetLegacyQuote, Quote>
{
    public ValueTask<Result<Quote>> RespondAsync(ConsumeContext<GetQuote> context, CancellationToken cancellationToken)
    {
        probe.Handled.Enqueue("quote:" + context.Message.Sku);
        return ValueTask.FromResult<Result<Quote>>(new Quote(context.Message.Sku, 42m));
    }

    public ValueTask<Result<Quote>> RespondAsync(
        ConsumeContext<GetLegacyQuote> context,
        CancellationToken cancellationToken
    )
    {
        probe.Handled.Enqueue("legacy:" + context.Message.Sku);
        return ValueTask.FromResult<Result<Quote>>(new Quote(context.Message.Sku, 1m));
    }
}

/// <summary>What the source generator emits for the responders above, written out for a test assembly without it.</summary>
public sealed class PricingModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(GetQuote.Topic);
        catalog.AddTopic(GetLegacyQuote.Topic);

        catalog.AddQueueResponder<QuoteDesk, GetQuote, Quote>("pricing.quote-desk", _Respond<GetQuote>());
        catalog.AddQueueResponder<QuoteDesk, GetLegacyQuote, Quote>("pricing.quote-desk", _Respond<GetLegacyQuote>());
    }

    private static MessageConsumerDispatch _Respond<TRequest>()
        where TRequest : class =>
        static async (services, context, cancellationToken) =>
        {
            var responder = (IRespond<TRequest, Quote>)(object)ActivatorUtilities.CreateInstance<QuoteDesk>(services);
            var typed = (ConsumeContext<TRequest>)context;
            return typed.RecordReply(await responder.RespondAsync(typed, cancellationToken).ConfigureAwait(false));
        };
}
