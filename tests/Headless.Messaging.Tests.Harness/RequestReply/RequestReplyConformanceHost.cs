// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.RequestReply;

/// <summary>
/// One messaging host of a request/reply scenario, standing for one process: a caller that sends requests, or a
/// responder that answers them. Storage is in-memory on both, so only the driver's transport varies between providers.
/// </summary>
internal sealed class RequestReplyConformanceHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private RequestReplyConformanceHost(ServiceProvider services)
    {
        _services = services;
        Probe = services.GetRequiredService<RequestReplyConformanceProbe>();
    }

    public IServiceProvider Services => _services;

    public RequestReplyConformanceProbe Probe { get; }

    public static Task<RequestReplyConformanceHost> StartCallerAsync(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts,
        CancellationToken cancellationToken
    ) => StartCallerAsync(driver, contracts, clock: null, cancellationToken);

    /// <summary>Starts a caller host whose app clock is <paramref name="clock"/>, or the system clock when null.</summary>
    public static Task<RequestReplyConformanceHost> StartCallerAsync(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts,
        TimeProvider? clock,
        CancellationToken cancellationToken
    ) => _StartAsync(_Build(driver, contracts, isCaller: true, clock), cancellationToken);

    public static Task<RequestReplyConformanceHost> StartResponderAsync(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts,
        CancellationToken cancellationToken
    ) => StartResponderAsync(driver, contracts, clock: null, cancellationToken);

    /// <summary>Starts a responder host whose app clock is <paramref name="clock"/>, or the system clock when null.</summary>
    public static Task<RequestReplyConformanceHost> StartResponderAsync(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts,
        TimeProvider? clock,
        CancellationToken cancellationToken
    ) => _StartAsync(_Build(driver, contracts, isCaller: false, clock), cancellationToken);

    public static ServiceProvider BuildCaller(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts
    ) => _Build(driver, contracts, isCaller: true, clock: null);

    public static ServiceProvider BuildResponder(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts
    ) => _Build(driver, contracts, isCaller: false, clock: null);

    /// <summary>Sends a request the responder is expected to answer, and throws when it returned an error.</summary>
    public async Task<ConformanceQuote> RequestAsync<TRequest>(
        SignalTopic<TRequest> topic,
        TRequest request,
        RequestOptions options,
        CancellationToken cancellationToken
    )
        where TRequest : class
    {
        var result = await Services
            .GetRequiredService<IRequestClient>()
            .RequestAsync<TRequest, ConformanceQuote>(topic, request, options, cancellationToken);
        return result.GetValueOrThrow();
    }

    /// <summary>Sends a request like <see cref="RequestAsync"/>, and returns the whole reply.</summary>
    public async Task<Reply<ConformanceQuote>> GetReplyAsync<TRequest>(
        SignalTopic<TRequest> topic,
        TRequest request,
        RequestOptions options,
        CancellationToken cancellationToken
    )
        where TRequest : class
    {
        var result = await Services
            .GetRequiredService<IRequestClient>()
            .GetReplyAsync<TRequest, ConformanceQuote>(topic, request, options, cancellationToken);
        return result.GetValueOrThrow();
    }

    public ValueTask DisposeAsync()
    {
        return _services.DisposeAsync();
    }

    private static async Task<RequestReplyConformanceHost> _StartAsync(
        ServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await services.SetupResourcesAndBootstrapAsync(cancellationToken);
            return new RequestReplyConformanceHost(services);
        }
        catch
        {
            await services.DisposeAsync();
            throw;
        }
    }

    private static ServiceProvider _Build(
        TransportProviderConformanceDriver driver,
        RequestReplyConformanceContracts contracts,
        bool isCaller,
        TimeProvider? clock
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RequestReplyConformanceProbe>();

        // Registered before messaging, whose own registration only fills a missing clock.
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.ConfigureMessaging(messaging =>
        {
            contracts.Name(messaging);

            if (!isCaller)
            {
                messaging.AddModule<RequestReplyConformanceModule>();
            }
        });
        services.AddHeadlessMessaging(setup =>
        {
            driver.ConfigureRequestReplyTransport(setup);
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;

            if (isCaller)
            {
                setup.AddRequestReply();
            }
        });
        driver.ConfigureRequestReplyServices(services);

        if (!isCaller)
        {
            _RecordReplySends(services);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Wraps the provider's reply transport so the scenario sees every address the responder sent a reply to. The
    /// provider's own registration moves under a private key, so the container still owns and disposes it.
    /// </summary>
    private static void _RecordReplySends(IServiceCollection services)
    {
        var registered = services.LastOrDefault(descriptor =>
            descriptor.ServiceType == typeof(IReplyTransport) && !descriptor.IsKeyedService
        );

        if (registered is null)
        {
            return;
        }

        const string innerKey = "request-reply-conformance:provider";
        services.Remove(registered);
        services.Add(
            registered switch
            {
                { ImplementationInstance: { } instance } => new ServiceDescriptor(
                    typeof(IReplyTransport),
                    innerKey,
                    instance
                ),
                { ImplementationFactory: { } factory } => new ServiceDescriptor(
                    typeof(IReplyTransport),
                    innerKey,
                    (provider, _) => factory(provider),
                    registered.Lifetime
                ),
                _ => new ServiceDescriptor(
                    typeof(IReplyTransport),
                    innerKey,
                    registered.ImplementationType!,
                    registered.Lifetime
                ),
            }
        );
        services.AddSingleton<IReplyTransport>(provider => new RecordingReplyTransport(
            provider.GetRequiredKeyedService<IReplyTransport>(innerKey),
            provider.GetRequiredService<RequestReplyConformanceProbe>()
        ));
    }

    private sealed class RecordingReplyTransport(IReplyTransport inner, RequestReplyConformanceProbe probe)
        : IReplyTransport
    {
        public bool IsReplyAddress(string address)
        {
            return inner.IsReplyAddress(address);
        }

        public ValueTask<IReplyListener> OpenListenerAsync(
            Func<TransportMessage, CancellationToken, ValueTask> onReply,
            CancellationToken cancellationToken = default
        )
        {
            return inner.OpenListenerAsync(onReply, cancellationToken);
        }

        public async ValueTask SendAsync(
            string address,
            TransportMessage reply,
            CancellationToken cancellationToken = default
        )
        {
            try
            {
                await inner.SendAsync(address, reply, cancellationToken);
            }
            finally
            {
                probe.RepliesSentTo.Enqueue(address);
            }
        }
    }
}

/// <summary>
/// The contract names of one scenario run. Every run gets fresh names, so runs sharing a broker never meet, and the
/// caller and responder hosts of one run agree on them.
/// </summary>
internal sealed class RequestReplyConformanceContracts
{
    public RequestReplyConformanceContracts()
    {
        var run = Guid.NewGuid().ToString("N");
        QuoteRequested = SignalTopic.FromRuntimeName<ConformanceQuoteRequest>($"conformance.rr.{run}.quote");
        FailingRequested = SignalTopic.FromRuntimeName<ConformanceFailingRequest>($"conformance.rr.{run}.failing");
        HeldRequested = SignalTopic.FromRuntimeName<ConformanceHeldRequest>($"conformance.rr.{run}.held");
        RefusedRequested = SignalTopic.FromRuntimeName<ConformanceRefusedRequest>($"conformance.rr.{run}.refused");
        PlainRequested = SignalTopic.FromRuntimeName<ConformancePlainRequest>($"conformance.rr.{run}.plain");
        Audited = SignalTopic.FromRuntimeName<ConformanceAuditMessage>($"conformance.rr.{run}.audit");
        Quoted = SignalTopic.FromRuntimeName<ConformanceQuote>($"conformance.rr.{run}.response");
        StockRequested = SignalTopic.FromRuntimeName<ConformanceStockRequest>($"conformance.rr.{run}.stock");
    }

    public SignalTopic<ConformanceQuoteRequest> QuoteRequested { get; }

    public SignalTopic<ConformanceFailingRequest> FailingRequested { get; }

    public SignalTopic<ConformanceHeldRequest> HeldRequested { get; }

    public SignalTopic<ConformanceRefusedRequest> RefusedRequested { get; }

    public SignalTopic<ConformancePlainRequest> PlainRequested { get; }

    public SignalTopic<ConformanceAuditMessage> Audited { get; }

    public SignalTopic<ConformanceQuote> Quoted { get; }

    public SignalTopic<ConformanceStockRequest> StockRequested { get; }

    /// <summary>The Queue destination a forged request names as its reply address.</summary>
    public string Audit => Audited.Name;

    public void Name(MessagingContributionBuilder messaging)
    {
        messaging.Message(QuoteRequested, MessageLanes.Queue);
        messaging.Message(FailingRequested, MessageLanes.Queue);
        messaging.Message(HeldRequested, MessageLanes.Queue);
        messaging.Message(RefusedRequested, MessageLanes.Queue);
        messaging.Message(PlainRequested, MessageLanes.Queue);
        messaging.Message(Audited, MessageLanes.Queue);
        messaging.Message(Quoted, MessageLanes.Queue);
        messaging.Message(StockRequested, MessageLanes.Queue);
    }
}

/// <summary>What a responder host observed: the requests its handlers ran, and the replies it sent.</summary>
internal sealed class RequestReplyConformanceProbe
{
    public ConcurrentQueue<string> Handled { get; } = new();

    public ConcurrentQueue<ConformanceReceivedRequest> Requests { get; } = new();

    public ConcurrentQueue<string> Audits { get; } = new();

    public ConcurrentQueue<string> RepliesSentTo { get; } = new();

    public TaskCompletionSource HeldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource HeldRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Record(string entry, ConsumeContext context)
    {
        Requests.Enqueue(new ConformanceReceivedRequest(context.Headers, context.TenantId));
        Handled.Enqueue(entry);
    }
}

/// <summary>A request as the responder received it.</summary>
internal sealed record ConformanceReceivedRequest(MessageHeader Headers, string? TenantId)
{
    public string ReplyTo =>
        Headers.TryGetValue(MessagingHeaders.ReplyTo, out var replyTo) && replyTo is not null
            ? replyTo
            : throw new InvalidOperationException("The request carried no reply address.");
}

/// <summary>Bounded waits for outcomes another host produces asynchronously.</summary>
internal static class RequestReplyConformanceWait
{
    // Generous enough for a broker under parallel test load; a scenario that holds reaches its condition in far less.
    private static readonly TimeSpan _Bound = TimeSpan.FromSeconds(20);

    public static Task UntilAsync(Func<bool> condition, string what, CancellationToken cancellationToken)
    {
        return UntilAsync(_ => ValueTask.FromResult(condition()), what, cancellationToken);
    }

    public static async Task UntilAsync(
        Func<CancellationToken, ValueTask<bool>> condition,
        string what,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await Eventually.UntilAsync(
                async ct => await condition(ct),
                timeout: _Bound,
                interval: TimeSpan.FromMilliseconds(20),
                cancellationToken: cancellationToken
            );
        }
        catch (TimeoutException e)
        {
            throw new XunitException($"Gave up after {_Bound} waiting until {what}.", e);
        }
    }

    public static async Task ForAsync(Task task, string what, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(_Bound, cancellationToken);
        }
        catch (TimeoutException e)
        {
            throw new XunitException($"Gave up after {_Bound} waiting until {what}.", e);
        }
    }
}
