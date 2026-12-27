// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon;
using Headless.Messaging;

namespace Tests;

public sealed class AwsHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseAws(RegionEndpoint.USEast1);
        setup.UseInMemoryStorage();
    }
}
