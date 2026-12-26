// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class RabbitMqHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseRabbitMq("localhost");
        setup.UseInMemoryStorage();
    }
}
