// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Persistence;
using Headless.Testing.Tests;

namespace Tests.Persistence;

public sealed class DataStorageContractTests : TestBase
{
    [Fact]
    public void should_require_every_storage_to_implement_inbox_admission()
    {
        // A default body would let a store compile without duplicate suppression and run each redelivery again.
        var admit = typeof(IDataStorage).GetMethod(nameof(IDataStorage.AdmitReceivedMessageAsync));

        admit.Should().NotBeNull();
        admit!.IsAbstract.Should().BeTrue();
    }
}
