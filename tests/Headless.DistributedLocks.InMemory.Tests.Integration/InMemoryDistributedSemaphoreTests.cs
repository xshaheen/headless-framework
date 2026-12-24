// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryDistributedSemaphoreTests : DistributedSemaphoreStorageTestsBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly InMemoryDistributedSemaphoreStorage _storage;

    public InMemoryDistributedSemaphoreTests()
    {
        _storage = new(_timeProvider);
    }

    protected override IDistributedSemaphoreStorage SemaphoreStorage => _storage;

    protected override TimeProvider TimeProvider => _timeProvider;

    protected override Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        _timeProvider.Advance(amount);
        return Task.CompletedTask;
    }
}
