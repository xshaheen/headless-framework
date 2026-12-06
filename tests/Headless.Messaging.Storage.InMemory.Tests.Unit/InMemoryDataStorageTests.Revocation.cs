// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.InMemory;

namespace Tests;

public sealed partial class InMemoryDataStorageTests
{
    protected override (IDataStorage Storage, MessagingOptions Options) CreateSchedulingTestStorage(TimeProvider clock)
    {
        _EnsureInitialized();
        return (
            new InMemoryDataStorage(
                _messagingOptions!,
                _serializer!,
                new SequentialGuidGenerator(SequentialGuidType.SqlServer),
                clock,
                NodeMembership
            ),
            _messagingOptions!.Value
        );
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public override Task should_stamp_fresh_dispatch_lease_from_database_clock(bool published, bool reserveAttempt)
    {
        return base.should_stamp_fresh_dispatch_lease_from_database_clock(published, reserveAttempt);
    }
}
