// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class NatsHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseNats("nats://localhost:4222");
        setup.UseInMemoryStorage();
    }
}
