// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryDistributedSemaphoreProviderTests : DistributedSemaphoreProviderTestsBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly IGuidGenerator _guidGenerator = new SequentialGuidGenerator(SequentialGuidType.Version7);

    protected override IDistributedSemaphoreProvider GetSemaphoreProvider(DistributedLockOptions? options = null)
    {
        return new DistributedSemaphoreProvider(
            new InMemoryDistributedSemaphoreStorage(_timeProvider),
            Substitute.For<IDistributedLockReleaseSignal>(),
            options ?? new DistributedLockOptions(),
            _guidGenerator,
            _timeProvider,
            LoggerFactory.CreateLogger<DistributedSemaphoreProvider>()
        );
    }

    protected override TimeProvider TimeProvider => _timeProvider;

    /// <summary>
    /// Advances the fake clock in small steps, draining the thread pool between each so any waiter that re-probes on
    /// the provider's TimeProvider-driven backoff observes the advance before the next step.
    /// </summary>
    protected override async Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        var step = TimeSpan.FromMilliseconds(100);
        var remaining = amount;

        while (remaining > TimeSpan.Zero)
        {
            var currentStep = remaining < step ? remaining : step;
            _timeProvider.Advance(currentStep);
            remaining -= currentStep;

            for (var i = 0; i < 200; i++)
            {
                if (i % 100 is 0)
                {
                    // real-wait: timer callbacks run on the thread pool between fake-clock steps, with no signal
                    await TimeProvider.System.Delay(TimeSpan.FromMilliseconds(1), cancellationToken);
                }
                else
                {
                    await Task.Yield();
                }
            }
        }
    }
}
