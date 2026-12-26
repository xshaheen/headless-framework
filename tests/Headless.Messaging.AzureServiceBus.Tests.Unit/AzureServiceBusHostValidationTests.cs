// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class AzureServiceBusHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseAzureServiceBus("Endpoint=sb://localhost/;SharedAccessKeyName=key;SharedAccessKey=c2VjcmV0");
        setup.UseInMemoryStorage();
    }
}
