// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.JobsThreadPool;

/// <summary>
/// One run of the pool, from a start to the stop that ends it. Work keeps the run it was queued under, so a stop still
/// holds for that work when the pool has been started again before a worker takes it.
/// </summary>
#pragma warning disable CA1001 // Disposing the source races the shutdown drain and post-dispose readers; cancellation alone ends every waiter.
internal sealed class JobsPoolLifetime
#pragma warning restore CA1001
{
    // Cancelled by a stop or by disposal, never disposed: a test host (WebApplicationFactory) runs the application's
    // real entry point, and disposing the factory races its RunAsync continuation's own host stop-then-dispose
    // against the factory's dispose sequence. The loser can still be inside JobsSchedulerBackgroundService.StopAsync
    // — draining in-flight jobs — when the winner's provider disposal reaches the pool. A disposed source throws
    // ObjectDisposedException from Token and CancelAsync, and that faulted the host stop; a cancelled one answers every
    // late reader with "already shut down", which is the truth. No CancelAfter timer is ever armed on it, so a cancelled
    // source holds no unmanaged resource and the GC reclaims it.
    private readonly CancellationTokenSource _cancellation = new();
    private volatile bool _isDraining;

    /// <summary>Cancelled when the run ends; jobs the pool dispatches without a token of their own run on it.</summary>
    public CancellationToken Token => _cancellation.Token;

    public bool IsCancelled => _cancellation.IsCancellationRequested;

    /// <summary>
    /// Whether a graceful stop drains the run. It is never cleared: work of this run starts no job from then on and
    /// only hands its row back.
    /// </summary>
    public bool IsDraining => _isDraining;

    /// <summary>
    /// Whether workers still take queued work. A draining run goes on past its cancellation, because the items still
    /// queued only hand their rows back, and leaving them queued would strand those rows claimed until their leases
    /// lapse.
    /// </summary>
    public bool TakesWork => !IsCancelled || _isDraining;

    public void BeginDrain()
    {
        _isDraining = true;
    }

    public void Cancel()
    {
        _cancellation.Cancel();
    }

    public Task CancelAsync()
    {
        return _cancellation.CancelAsync();
    }
}
