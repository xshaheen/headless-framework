// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;

namespace Tests;

public static class TimerSignalingFakeTimeProviderExtensions
{
    /// <summary>
    /// Advances the clock by each timer's own due time as soon as it is created, until <paramref name="pending" />
    /// ends, so a failed <paramref name="pending" /> ends the wait at once instead of after a timeout.
    /// </summary>
    /// <remarks>
    /// A retry creates its delay timer only after the failed attempt has finished its work against the store, so each
    /// advance waits for the timer it means to fire.
    /// </remarks>
    public static async Task AdvanceWhenArmedAsync(
        this TimerSignalingFakeTimeProvider clock,
        Task pending,
        CancellationToken cancellationToken
    )
    {
        while (!pending.IsCompleted)
        {
            var armed = clock.WaitForTimerAsync(cancellationToken);

            if (await Task.WhenAny(armed, pending).Bounded() == pending)
            {
                return;
            }

            clock.Advance(await armed);
        }
    }
}
