// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.Helpers;

namespace Tests;

public sealed record ConformanceReceiveMessage(string Id, string Content);

public sealed class ConformanceReceiveConsumer : IConsume<ConformanceReceiveMessage>
{
    private static TaskCompletionSource<bool> _consumedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _invocationCount;

    public static int InvocationCount
    {
        get => Volatile.Read(ref _invocationCount);
        set => Volatile.Write(ref _invocationCount, value);
    }

    public static string? LastConsumedId { get; set; }

    public static void Reset()
    {
        _consumedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        InvocationCount = 0;
        LastConsumedId = null;
    }

    public static Task<bool> WaitForConsumeAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _consumedTcs.Task.WaitAsync(timeout, cancellationToken);

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ConformanceReceiveMessage> context,
        CancellationToken cancellationToken
    )
    {
        Interlocked.Increment(ref _invocationCount);
        LastConsumedId = context.Message.Id;
        _consumedTcs.TrySetResult(true);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class ConformanceAcceptReceiveMiddleware : IReceiveMiddleware
{
    public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
    {
        context.SetHeader("x-conformance-verified", "true");
        return next(cancellationToken);
    }
}

public sealed class ConformanceSkipReceiveMiddleware : IReceiveMiddleware
{
    public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
    {
        context.Skip("conformance-skip-requested");
        return ValueTask.CompletedTask;
    }
}

public sealed class ConformanceRejectReceiveMiddleware : IReceiveMiddleware
{
    public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
    {
        context.Reject("conformance-reject-requested", new InvalidOperationException("forced-conformance-reject"));
        return ValueTask.CompletedTask;
    }
}

public sealed class ConformanceCancelReceiveMiddleware : IReceiveMiddleware
{
    public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
    {
        return next(new CancellationToken(canceled: true));
    }
}

public static class ReceiveMiddlewareOutcomeConformance
{
    public static async Task AssertAcceptOutcomeAsync(
        Action<MessagingSetupBuilder> configureTransport,
        Action<MessagingSetupBuilder> configureStorage,
        ILoggerProvider loggerProvider,
        CancellationToken cancellationToken
    )
    {
        ConformanceReceiveConsumer.Reset();

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(loggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            configureTransport(setup);
            configureStorage(setup);
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(
                SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.accept"),
                MessageLanes.Bus
            );
            messaging.AddModule<ConformanceAcceptReceiveModule>();
        });

        messagingBuilder.AddReceiveMiddleware<ConformanceAcceptReceiveMiddleware>();

        await using var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(cancellationToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        var messageId = Guid.NewGuid().ToString("N");
        await bus.PublishAsync(
            SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.accept"),
            new ConformanceReceiveMessage(messageId, "payload"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken
        );

        var consumed = await ConformanceReceiveConsumer.WaitForConsumeAsync(TimeSpan.FromSeconds(5), cancellationToken);
        consumed.Should().BeTrue("Accept outcome must invoke the consumer handler");
        ConformanceReceiveConsumer.InvocationCount.Should().Be(1);
        ConformanceReceiveConsumer.LastConsumedId.Should().Be(messageId);

        var storage = provider.GetRequiredService<IDataStorage>();
        var stats = await Eventually.UntilAsync(
            async ct => await storage.GetMonitoringApi().GetStatisticsAsync(ct),
            static s => s.ReceivedSucceeded >= 1,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(50),
            cancellationToken: cancellationToken
        );

        stats.ReceivedSucceeded.Should().Be(1);
    }

    public static async Task AssertSkipOutcomeAsync(
        Action<MessagingSetupBuilder> configureTransport,
        Action<MessagingSetupBuilder> configureStorage,
        ILoggerProvider loggerProvider,
        CancellationToken cancellationToken
    )
    {
        ConformanceReceiveConsumer.Reset();
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(loggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            configureTransport(setup);
            configureStorage(setup);
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(
                SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.skip"),
                MessageLanes.Bus
            );
            messaging.AddModule<ConformanceSkipReceiveModule>();
        });

        messagingBuilder.AddReceiveMiddleware<ConformanceSkipReceiveMiddleware>();

        await using var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(cancellationToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        var messageId = Guid.NewGuid().ToString("N");
        await bus.PublishAsync(
            SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.skip"),
            new ConformanceReceiveMessage(messageId, "payload"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken
        );

        // The group handles one delivery at a time, so a second skipped message shows that the first is fully handled.
        await bus.PublishAsync(
            SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.skip"),
            new ConformanceReceiveMessage(Guid.NewGuid().ToString("N"), "payload"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken
        );
        await Eventually.UntilAsync(
            () => _RecordedTwice(outcomes, MessagingMetrics.ReceiveOutcomeSkipped),
            cancellationToken: cancellationToken
        );

        ConformanceReceiveConsumer.InvocationCount.Should().Be(0, "Skip outcome must not invoke consumer");

        var storage = provider.GetRequiredService<IDataStorage>();
        var stats = await storage.GetMonitoringApi().GetStatisticsAsync(cancellationToken);
        stats.ReceivedSucceeded.Should().Be(0);
        stats.ReceivedFailed.Should().Be(0);
    }

    public static async Task AssertRejectOutcomeAsync(
        Action<MessagingSetupBuilder> configureTransport,
        Action<MessagingSetupBuilder> configureStorage,
        ILoggerProvider loggerProvider,
        CancellationToken cancellationToken
    )
    {
        ConformanceReceiveConsumer.Reset();
        var onTerminalTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(loggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            configureTransport(setup);
            configureStorage(setup);
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Options.RetryPolicy.OnTerminal = (_, _) =>
            {
                onTerminalTcs.TrySetResult(true);
                return Task.CompletedTask;
            };
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(
                SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.reject"),
                MessageLanes.Bus
            );
            messaging.AddModule<ConformanceRejectReceiveModule>();
        });

        messagingBuilder.AddReceiveMiddleware<ConformanceRejectReceiveMiddleware>();

        await using var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(cancellationToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        var messageId = Guid.NewGuid().ToString("N");
        await bus.PublishAsync(
            SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.reject"),
            new ConformanceReceiveMessage(messageId, "payload"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken
        );

        var exhaustedFired = await onTerminalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        exhaustedFired.Should().BeTrue("Reject outcome must trigger OnTerminal");
        ConformanceReceiveConsumer.InvocationCount.Should().Be(0, "Reject outcome must not invoke consumer");

        // OnTerminal runs only after the receive stage stored the poison row, so the row is already there.
        var storage = provider.GetRequiredService<IDataStorage>();
        var stats = await storage.GetMonitoringApi().GetStatisticsAsync(cancellationToken);

        stats.ReceivedFailed.Should().Be(1, "Reject outcome must store a failed exception row");
    }

    public static async Task AssertCancelledOutcomeAsync(
        Action<MessagingSetupBuilder> configureTransport,
        Action<MessagingSetupBuilder> configureStorage,
        ILoggerProvider loggerProvider,
        CancellationToken cancellationToken
    )
    {
        ConformanceReceiveConsumer.Reset();
        using var outcomes = new ScopedCounterTagRecorder(
            MessagingMetrics.ReceiveOutcomesName,
            MessagingMetrics.TagReceiveOutcome
        );

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddProvider(loggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            configureTransport(setup);
            configureStorage(setup);
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(
                SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.cancel"),
                MessageLanes.Bus
            );
            messaging.AddModule<ConformanceCancelReceiveModule>();
        });

        messagingBuilder.AddReceiveMiddleware<ConformanceCancelReceiveMiddleware>();

        await using var provider = services.BuildServiceProvider();
        await provider.SetupResourcesAndBootstrapAsync(cancellationToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        var messageId = Guid.NewGuid().ToString("N");
        await bus.PublishAsync(
            SignalTopic.FromRuntimeName<ConformanceReceiveMessage>("conformance.receive.cancel"),
            new ConformanceReceiveMessage(messageId, "payload"),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken
        );

        // A cancelled receive is rejected, so the transport hands the message over again; the second cancellation shows
        // that the first delivery is fully handled.
        await Eventually.UntilAsync(
            () => _RecordedTwice(outcomes, MessagingMetrics.ReceiveOutcomeCancelled),
            cancellationToken: cancellationToken
        );

        ConformanceReceiveConsumer.InvocationCount.Should().Be(0, "Cancelled outcome must not invoke consumer");

        var storage = provider.GetRequiredService<IDataStorage>();
        var stats = await storage.GetMonitoringApi().GetStatisticsAsync(cancellationToken);
        stats.ReceivedSucceeded.Should().Be(0);
        stats.ReceivedFailed.Should().Be(0);
    }

    private static bool _RecordedTwice(ScopedCounterTagRecorder outcomes, string outcome)
    {
        return outcomes.Values.Where(value => string.Equals(value, outcome, StringComparison.Ordinal)).Skip(1).Any();
    }
}

public sealed class ConformanceAcceptReceiveModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) =>
        ConformanceReceiveModules.Register(catalog, "tests.conformance.accept");
}

public sealed class ConformanceSkipReceiveModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) =>
        ConformanceReceiveModules.Register(catalog, "tests.conformance.skip");
}

public sealed class ConformanceRejectReceiveModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) =>
        ConformanceReceiveModules.Register(catalog, "tests.conformance.reject");
}

public sealed class ConformanceCancelReceiveModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) =>
        ConformanceReceiveModules.Register(catalog, "tests.conformance.cancel");
}

// Each outcome runs in its own host under its own identity, so every outcome gets a module of its own.
internal static class ConformanceReceiveModules
{
    public static void Register(MessagingCatalogBuilder catalog, string identity) =>
        catalog.AddBusConsumer<ConformanceReceiveConsumer, ConformanceReceiveMessage>(
            identity,
            everyInstance: false,
            TestConsumerDispatch.FromServices<ConformanceReceiveConsumer, ConformanceReceiveMessage>()
        );
}
