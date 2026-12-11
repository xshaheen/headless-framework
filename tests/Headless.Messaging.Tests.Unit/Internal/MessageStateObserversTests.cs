// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Internal;

public sealed class MessageStateObserversTests : TestBase
{
    [Fact]
    public void should_not_throw_when_first_notified_after_service_provider_disposes()
    {
        var services = new ServiceCollection();
        var observer = Substitute.For<IMessageStateObserver>();
        services.AddSingleton(observer);
        var provider = services.BuildServiceProvider();

        var observers = new MessageStateObservers(provider);
        provider.Dispose();

        var message = _NewMessage();
        var act = () => observers.Notify(MessageType.Publish, message, StatusName.Succeeded, isTerminal: true);

        act.Should().NotThrow();
        observer.DidNotReceiveWithAnyArgs().OnStateWritten(default, default!, default, default);
    }

    [Fact]
    public void should_resolve_registered_observers_once_and_forward_every_notification()
    {
        var services = new ServiceCollection();
        var first = Substitute.For<IMessageStateObserver>();
        var second = Substitute.For<IMessageStateObserver>();
        services.AddSingleton(first);
        services.AddSingleton(second);
        using var provider = services.BuildServiceProvider();

        var observers = new MessageStateObservers(provider);
        var firstMessage = _NewMessage();
        var secondMessage = _NewMessage();

        observers.Notify(MessageType.Publish, firstMessage, StatusName.Scheduled, isTerminal: false);
        observers.Notify(MessageType.Publish, secondMessage, StatusName.Succeeded, isTerminal: true);

        first.Received(1).OnStateWritten(MessageType.Publish, firstMessage, StatusName.Scheduled, false);
        first.Received(1).OnStateWritten(MessageType.Publish, secondMessage, StatusName.Succeeded, true);
        second.Received(1).OnStateWritten(MessageType.Publish, firstMessage, StatusName.Scheduled, false);
        second.Received(1).OnStateWritten(MessageType.Publish, secondMessage, StatusName.Succeeded, true);
    }

    private static MediumMessage _NewMessage() =>
        new()
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString("N"),
                    [Headers.MessageName] = "tests.message-state-observers",
                },
                value: null
            ),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
}
