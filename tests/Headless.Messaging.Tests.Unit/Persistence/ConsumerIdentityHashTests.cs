// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;

namespace Tests.Persistence;

public sealed class ConsumerIdentityHashTests : TestBase
{
    [Fact]
    public void should_keep_the_stored_identity_of_a_message_an_earlier_release_received()
    {
        // The SHA-256 of "2:v18:order-421:16:billing.invoices", which the released hosts stored with this delivery.
        // Another value would store its redelivery as a new row and consume the message a second time.
        var hash = RelationalDataStorage.CreateConsumerIdentityHash(
            "order-42",
            (short)MessageLane.Queue,
            "billing.invoices"
        );

        Convert.ToHexStringLower(hash).Should().Be("f0e34800ccdc63ad9728bdae52e8c9e60d3c8153c37fd74c9c151e8a7a4527a1");
    }
}
