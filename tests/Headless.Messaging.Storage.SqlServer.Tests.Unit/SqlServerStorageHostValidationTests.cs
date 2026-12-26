// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed class SqlServerStorageHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseInMemory();
        setup.UseSqlServer("Server=localhost;Database=test");
    }
}
