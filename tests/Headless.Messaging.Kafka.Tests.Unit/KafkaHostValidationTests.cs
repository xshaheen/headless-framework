// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class KafkaHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseKafka("localhost:9092");
        setup.UseInMemoryStorage();
    }
}
