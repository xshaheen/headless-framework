// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Internal;

public sealed class MessageStateObserversWarmUpTests : TestBase
{
    [Fact]
    public void should_still_notify_observers_after_disposal_when_warmed_up_before_shutdown()
    {
        var services = new ServiceCollection();
        var observer = Substitute.For<IMessageStateObserver>();
        services.AddSingleton(observer);
        var provider = services.BuildServiceProvider();

        var observers = new MessageStateObservers(provider);
        observers.WarmUp();
        provider.Dispose();

        var message = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString("N"),
                    [Headers.MessageName] = "tests.message-state-observers.warmup",
                },
                value: null
            ),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        observers.Notify(MessageType.Subscribe, message, StatusName.Succeeded, isTerminal: true);

        observer.Received(1).OnStateWritten(MessageType.Subscribe, message, StatusName.Succeeded, true);
    }
}
