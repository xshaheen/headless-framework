// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Messaging;

namespace Tests;

public sealed class TypeSafePublishApiTests
{
    [Fact]
    public void should_not_expose_message_name_mappings_when_messaging_options()
    {
        typeof(MessagingOptions)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Should()
            .NotContain(property => property.Name == "MessageNameMappings");
    }

    [Fact]
    public void should_expose_only_verb_specific_publish_contracts()
    {
        typeof(IBus)
            .GetMethods()
            .Should()
            .HaveCount(2)
            .And.OnlyContain(method => method.Name == nameof(IBus.PublishAsync) && method.IsGenericMethod);
        typeof(IQueue)
            .GetMethods()
            .Should()
            .HaveCount(2)
            .And.OnlyContain(method => method.Name == nameof(IQueue.EnqueueAsync) && method.IsGenericMethod);

        typeof(IBus).Assembly.GetTypes().Should().NotContain(type => type.FullName == "Headless.Messaging.IOutboxBus");
        typeof(IQueue)
            .Assembly.GetTypes()
            .Should()
            .NotContain(type => type.FullName == "Headless.Messaging.IOutboxQueue");
    }

    [Fact]
    public void should_not_expose_mutable_publisher_state()
    {
        var publicPropertyNames = typeof(IBus)
            .GetProperties()
            .Concat(typeof(IQueue).GetProperties())
            .Select(property => property.Name)
            .ToList();

        publicPropertyNames.Should().NotContain("ServiceProvider");
        publicPropertyNames.Should().NotContain("Transaction");
    }
}
