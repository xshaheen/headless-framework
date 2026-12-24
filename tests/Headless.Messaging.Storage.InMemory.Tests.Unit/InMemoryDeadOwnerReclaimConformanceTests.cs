// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

/// <summary>
/// InMemory binding of the cross-provider <see cref="DeadOwnerReclaimConformanceTests"/>. InMemory state is
/// per-storage-instance, so a second concurrent bridge host must share the same instance to act on the same rows.
/// </summary>
public sealed class InMemoryDeadOwnerReclaimConformanceTests : DeadOwnerReclaimConformanceTests
{
    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        setup.UseInMemoryStorage();
    }

    protected override bool SharesStorageInstanceForConcurrency => true;
}
