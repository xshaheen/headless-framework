// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class MessagingExceptionTests : TestBase
{
    [Fact]
    public void should_be_the_base_of_every_public_exception_the_messaging_packages_raise()
    {
        var exceptions = new[]
        {
            typeof(MessagingException).Assembly,
            typeof(RequestReplyException).Assembly,
            typeof(BrokerConnectionException).Assembly,
        }
            .Distinct()
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => type.IsSubclassOf(typeof(Exception)) && type != typeof(MessagingException))
            .ToList();

        exceptions.Should().Contain([typeof(MessageSendFailedException), typeof(MessageDeserializationException)]);
        exceptions.Should().AllSatisfy(type => type.Should().BeDerivedFrom<MessagingException>());
    }
}
