// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class InMemoryDistributedLockKeyPrefixTests : DistributedLockKeyPrefixTestsBase
{
    // Each host builds its own in-memory store, so the hosts of one test share these to compare the names they build.
    private readonly InMemoryDistributedLockStorage _locks = new(TimeProvider.System);
    private readonly InMemoryDistributedReadWriteLockStorage _readWriteLocks = new(TimeProvider.System);
    private readonly InMemoryDistributedSemaphoreStorage _semaphores = new(TimeProvider.System);

    protected override bool AppliesHostPrefix => true;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(_locks);
        services.AddSingleton(_readWriteLocks);
        services.AddSingleton(_semaphores);
    }

    protected override void UseProvider(HeadlessDistributedLocksSetupBuilder setup)
    {
        setup.UseInMemory();
    }
}
