// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Headless.Checks;
using Headless.Jobs.Internal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.BackgroundServices;

/// <summary>
/// Hosted worker that runs the post-commit side effects of coordinated job writes off the commit path. The commit
/// callback only <see cref="TrySignal" />s; this loop acquires immediately due jobs, arms the scheduler wake, and
/// notifies the dashboard, so a hung dispatcher or notification hub can never hold a caller's commit, DI scope, or
/// database connection.
/// </summary>
/// <remarks>
/// <para>
/// Registered whenever Jobs is registered, including with <c>DisableBackgroundServices()</c>: on such hosts the
/// dispatcher and scheduler are no-ops and the notification send reaches a dashboard only when one is mounted, so
/// the worker is harmless and keeps the callback shape uniform. Post-commit acceleration therefore requires a running
/// host; before the host starts (or after it stops) a signal is queued or dropped, and the scheduler's poll sweep
/// picks the committed row up on its next pass.
/// </para>
/// <para>
/// The channel is bounded and never blocks a producer: a full channel drops the incoming signal with a warning and a
/// counter (<c>headless.jobs.post_commit_signals.dropped</c>). Each signal is bounded by <see cref="SignalDeadline" />
/// so one hung send cannot starve later signals; a fault or timeout is logged and the loop continues. On stop the
/// worker rejects new signals and drains the ones already queued within the host's shutdown budget; a signal still
/// queued when the worker exits (budget exhausted, or stopped before it ever ran) is reported the same way as a
/// rejected one, so an accepted signal is never lost silently.
/// </para>
/// <para>
/// Signals of one kind that wait next to each other first share one store pass, so concurrent commits do not queue
/// behind one claim each. The pass only spares them work: every signal still runs on its own afterwards, with its own
/// bound, log entry, and drop count, and redoes whatever the pass did not finish. A lone signal takes no pass, and the
/// worker never waits for a second one.
/// </para>
/// </remarks>
internal sealed partial class JobsPostCommitSignalService(
    JobsActivationBarrier activationBarrier,
    TimeProvider timeProvider,
    ILogger<JobsPostCommitSignalService> logger,
    JobsMetrics? metrics = null
) : BackgroundService
{
    private readonly JobsMetrics _metrics = metrics ?? JobsMetrics.Default;

    /// <summary>
    /// Bounded queue depth. Sized like the messaging dispatcher's publish channel: deep enough to absorb a burst of
    /// commits while a dashboard send is slow, shallow enough that a wedged worker cannot pin unbounded memory.
    /// </summary>
    internal const int Capacity = 1024;

    /// <summary>
    /// Default per-signal bound. Matches the scheduler's fallback poll interval: a signal that has not finished by the
    /// time the sweep would have found the row anyway has nothing left to accelerate.
    /// </summary>
    internal static readonly TimeSpan DefaultSignalDeadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most rows one shared store pass covers: one native claim batch of the relational stores, far below SQL
    /// Server's 2,100 parameters per statement. A signal that brings more runs on its own.
    /// </summary>
    internal const int MaxSharedRows = 100;

    /// <summary>
    /// Default bound of one shared store pass, which normally takes milliseconds. Shorter than
    /// <see cref="DefaultSignalDeadline" /> because a pass that hangs on one row delays its other signals too.
    /// </summary>
    internal static readonly TimeSpan DefaultSharedPassDeadline = TimeSpan.FromSeconds(5);

    private readonly Channel<JobsPostCommitSignal> _channel = Channel.CreateBounded<JobsPostCommitSignal>(
        new BoundedChannelOptions(Capacity)
        {
            AllowSynchronousContinuations = false,
            SingleReader = true,
            // Commit callbacks from any request thread write concurrently.
            SingleWriter = false,
            // Wait mode makes TryWrite report false when full instead of overwriting queued work.
            FullMode = BoundedChannelFullMode.Wait,
        }
    );

    // Cancelled only when the host's shutdown budget is exhausted or the service is disposed without a stop — NOT by
    // the stopping token, which base.StopAsync cancels immediately and would abort the drain of signals that are
    // already queued. The read loop and the side effects observe only this source.
#pragma warning disable CA2213 // Disposing _drainCts races with late-fault tasks touching drainToken; cancellation alone is sufficient.
    private readonly CancellationTokenSource _drainCts = new();
#pragma warning restore CA2213
    private readonly JobsActivationBarrier _activationBarrier = Argument.IsNotNull(activationBarrier);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly ILogger<JobsPostCommitSignalService> _logger = Argument.IsNotNull(logger);
    private int _stopping;
    private int _disposed;

    /// <summary>
    /// Per-signal bound, <see cref="DefaultSignalDeadline" /> unless a test shortens it. It waits real time on the
    /// system clock: a hung send is an I/O stall, and a registered clock that never advances must not turn it into a
    /// worker that never takes another signal.
    /// </summary>
    internal TimeSpan SignalDeadline { get; init; } = DefaultSignalDeadline;

    /// <summary>
    /// Bound of one shared store pass, <see cref="DefaultSharedPassDeadline" /> unless a test changes it. It waits real
    /// time for the same reason as <see cref="SignalDeadline" />.
    /// </summary>
    internal TimeSpan SharedPassDeadline { get; init; } = DefaultSharedPassDeadline;

    /// <summary>Signals queued and not yet picked up by the worker.</summary>
    internal int PendingCount => _channel.Reader.Count;

    /// <summary>
    /// Queues a signal without waiting. Returns <see langword="false" /> when the signal was dropped because the
    /// channel is full or the worker is stopping; the committed row is then recovered by the poll sweep.
    /// </summary>
    public bool TrySignal(JobsPostCommitSignal signal)
    {
        Argument.IsNotNull(signal);

        if (_channel.Writer.TryWrite(signal))
        {
            return true;
        }

        var reason = Volatile.Read(ref _stopping) != 0 ? "stopping" : "full";
        _metrics.PostCommitSignalDropped(reason);
        Log.PostCommitSignalDropped(_logger, signal.JobScope, reason, _channel.Reader.Count);

        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _RunAsync(stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            // Every exit of the single reader (budget exhaustion, dispose, activation failure, stop before
            // activation) leaves whatever is still queued to the poll sweep; close the writer first so later
            // TrySignal calls report drops instead of buffering into an unread channel.
            Volatile.Write(ref _stopping, 1);
            _channel.Writer.TryComplete();
            _ReportAbandonedSignals();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _stopping, 1);
        _channel.Writer.TryComplete();

        try
        {
            // base.StopAsync returns once the loop has drained or the host's shutdown budget has expired.
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
            {
                // Budget exhausted: abandon the remaining signals and cancel the in-flight side effect cooperatively.
                // The poll sweep owns whatever is left.
                await _drainCts.CancelAsync().ConfigureAwait(false);
            }
        }

        // base.StartAsync runs ExecuteAsync through Task.Run bound to the stopping token, so a stop that lands before
        // the pool picked the worker up cancels it without the loop ever running. The loop cannot report in that
        // case; it is only safe to read here because a completed (or never started) worker is no longer reading.
        if (ExecuteTask is null or { IsCompleted: true })
        {
            _ReportAbandonedSignals();
        }
    }

    private async Task _RunAsync(CancellationToken stoppingToken)
    {
        // Activation gate: side effects select and claim job rows, so they wait for the same fingerprint drain the
        // scheduler waits for. Signals queued meanwhile stay in the channel.
        Exception? activationFailure;

        try
        {
            activationFailure = await _activationBarrier.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped before activation. StopAsync has usually completed the writer already; a dispose without a stop
            // cancels the same token without ever touching it. Close the writer on every reader exit so TrySignal
            // reports drops instead of accepting signals this exited loop will never read.
            Volatile.Write(ref _stopping, 1);
            _channel.Writer.TryComplete();

            return;
        }

        if (activationFailure is not null)
        {
            // The failure already aborted host startup through the initializer; stay closed rather than acquire rows
            // under an unverified schedule interpretation.
            Log.StoppedOnActivationFailure(_logger, activationFailure);

            // Activation failure aborts host startup before StopAsync can run, so without this the writer stays open
            // and TrySignal keeps accepting signals this exited loop will never read. The drop warning/counter is the
            // only contract difference; the poll sweep recovers the rows either way.
            Volatile.Write(ref _stopping, 1);
            _channel.Writer.TryComplete();

            return;
        }

        var reader = _channel.Reader;
        var drainToken = _drainCts.Token;

        try
        {
            // A graceful stop ends this loop through writer completion, not through a token: StopAsync completes
            // the writer and WaitToReadAsync returns false only once the queue is empty, so every signal accepted
            // before the stop is drained. The wait must NOT observe stoppingToken — base.StopAsync cancels it
            // immediately, and WaitToReadAsync checks its token before it looks at queued items, so a signal
            // accepted between the inner loop running dry and this wait would be skipped without a drop warning.
            // The drain token ends the loop only on shutdown-budget exhaustion or a dispose without a stop.
            while (await reader.WaitToReadAsync(drainToken).ConfigureAwait(false))
            {
                while (!drainToken.IsCancellationRequested && reader.TryRead(out var signal))
                {
                    var signals = _TakeNeighbors(signal);

                    if (signals.Count > 1)
                    {
                        await _RunSharedPassAsync(signals, drainToken).ConfigureAwait(false);
                    }

                    foreach (var next in signals)
                    {
                        // Shutdown can end the pass or an earlier signal; the rest left the queue but never ran.
                        if (drainToken.IsCancellationRequested)
                        {
                            _ReportAbandonedSignal(next);
                            continue;
                        }

                        await _ProcessAsync(next, drainToken).ConfigureAwait(false);
                    }
                }

                if (drainToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
        {
            // Budget exhausted or disposed while idle; the poll sweep owns whatever is left.
        }
    }

    private void _ReportAbandonedSignals()
    {
        var reader = _channel.Reader;

        while (reader.TryRead(out var signal))
        {
            _ReportAbandonedSignal(signal);
        }
    }

    private void _ReportAbandonedSignal(JobsPostCommitSignal signal)
    {
        _metrics.PostCommitSignalDropped("stopping");
        Log.PostCommitSignalDropped(_logger, signal.JobScope, "stopping", _channel.Reader.Count);
    }

    // The signal and those already waiting right behind it that can share its store pass. It takes only what is queued
    // now, and stops at the first signal of another kind so that no signal overtakes one queued before it.
    private List<JobsPostCommitSignal> _TakeNeighbors(JobsPostCommitSignal first)
    {
        List<JobsPostCommitSignal> signals = [first];
        var rows = first.SharedRows;

        if (rows == 0)
        {
            return signals;
        }

        var reader = _channel.Reader;

        while (
            reader.TryPeek(out var next)
            && next.GetType() == first.GetType()
            && next.SharedRows is > 0 and var nextRows
            && rows + nextRows <= MaxSharedRows
            && reader.TryRead(out next)
        )
        {
            signals.Add(next);
            rows += nextRows;
        }

        return signals;
    }

    private async Task _RunSharedPassAsync(List<JobsPostCommitSignal> signals, CancellationToken drainToken)
    {
        // Unlike a lone signal's work, a pass that outlives its bound is cancelled: its signals are about to repeat it.
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(drainToken);
        pass.CancelAfter(SharedPassDeadline);
        // Concurrent, because a pass this method stopped waiting for can still report a job.
        var started = new ConcurrentQueue<Guid>();
        Task? work = null;

        try
        {
            work = signals[0].RunSharedPassAsync(signals, _timeProvider.GetUtcNow(), started.Enqueue, pass.Token);
            await work.WaitAsync(pass.Token).ConfigureAwait(false);
            _KeepStarted(signals, started);
        }
        catch (OperationCanceledException e) when (pass.IsCancellationRequested)
        {
            // Only the wait ended. The pass can have faulted since, so it is observed even when it has completed: the
            // continuation then logs at once, and does nothing for a pass that succeeded or was cancelled.
            if (work is not null)
            {
                LateFaultObserver.ObserveLateFault(work, _logger, signals[0].JobScope, Log.PostCommitSignalFailed);
            }

            _KeepStartedByUnfinishedPass(signals, started);

            if (!drainToken.IsCancellationRequested)
            {
                Log.SharedPassFailed(_logger, signals.Count, e);
            }
        }
        catch (Exception e)
        {
            _KeepStartedByUnfinishedPass(signals, started);
            Log.SharedPassFailed(_logger, signals.Count, e);
        }
    }

    // A pass reports its first job only once its other store work is done, so a pass that reported none leaves its
    // signals everything to do. A job it reports after this snapshot is claimed again by its own signal, and the new
    // claim generation fences off the pass's attempt.
    private static void _KeepStartedByUnfinishedPass(List<JobsPostCommitSignal> signals, ConcurrentQueue<Guid> started)
    {
        if (!started.IsEmpty)
        {
            _KeepStarted(signals, started);
        }
    }

    private static void _KeepStarted(List<JobsPostCommitSignal> signals, ConcurrentQueue<Guid> started)
    {
        var jobs = started.ToHashSet();

        foreach (var signal in signals)
        {
            signal.StartedTogether = jobs;
        }
    }

    public override void Dispose()
    {
        // The host disposes this instance twice (once as the singleton, once as the hosted service).
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Close the writer so TrySignal reports "stopping" drops even when Dispose runs without StopAsync.
        Volatile.Write(ref _stopping, 1);
        _channel.Writer.TryComplete();

        // A side effect abandoned at its deadline still holds the drain token; cancelling here stops it with the host.
        // Omit Dispose() to prevent ObjectDisposedException on late-fault tasks or unregistration callbacks.
        _drainCts.Cancel();
        base.Dispose();
    }

    private async Task _ProcessAsync(JobsPostCommitSignal signal, CancellationToken drainToken)
    {
        Task? work = null;

        try
        {
            // The deadline is a wait bound, not a cancellation: a slow send keeps running in the background while
            // the loop moves on to the next signal, and shutdown-budget exhaustion is the only cancellation the side
            // effects observe. That keeps one token per worker instead of one source per signal.
            work = signal.RunAsync(_timeProvider.GetUtcNow(), drainToken);
            await work.WaitAsync(SignalDeadline, TimeProvider.System, drainToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
        {
            Log.PostCommitSignalAbandonedOnShutdown(_logger, signal.JobScope);

            // Mirror the deadline branch: the wait was abandoned, not the side effect. A fault surfacing after
            // shutdown-budget cancellation must still be observed rather than die unobserved with the host. The side
            // effect can fault between the cancelled wait and this line, so observe it even when it has already
            // completed: the continuation then logs at once, and does nothing for a side effect that succeeded.
            if (work is not null)
            {
                LateFaultObserver.ObserveLateFault(work, _logger, signal.JobScope, Log.PostCommitSignalFailed);
            }
        }
        catch (TimeoutException ex)
            when (work is not null && (!work.IsFaulted || work.Exception?.InnerExceptions.Contains(ex) != true))
        {
            // A side effect's own TimeoutException faults `work` with that exception instance and is reported as a
            // failure below; WaitAsync's own timeout lands here even if `work` completed or faulted concurrently.
            Log.PostCommitSignalTimedOut(_logger, signal.JobScope, SignalDeadline);
            LateFaultObserver.ObserveLateFault(work, _logger, signal.JobScope, Log.PostCommitSignalFailed);
        }
        catch (Exception e)
        {
            Log.PostCommitSignalFailed(_logger, signal.JobScope, e);
        }
    }

    // Surfaces a fault from an abandoned side effect instead of leaving it unobserved.
    private static partial class Log
    {
        [LoggerMessage(
            3260,
            LogLevel.Warning,
            "Post-commit signal for {JobScope} was dropped ({Reason}; {Pending} pending). The job row is committed; "
                + "the scheduler's polling sweep picks it up on its next pass."
        )]
        internal static partial void PostCommitSignalDropped(
            ILogger logger,
            string jobScope,
            string reason,
            int pending
        );

        [LoggerMessage(
            3261,
            LogLevel.Warning,
            "Post-commit side effects failed for {JobScope}. The job row is committed; the scheduler's polling sweep "
                + "is the recovery path."
        )]
        internal static partial void PostCommitSignalFailed(ILogger logger, string jobScope, Exception exception);

        [LoggerMessage(
            3262,
            LogLevel.Warning,
            "Post-commit side effects for {JobScope} did not finish within {Deadline} and were abandoned. The job row "
                + "is committed; the scheduler's polling sweep is the recovery path."
        )]
        internal static partial void PostCommitSignalTimedOut(ILogger logger, string jobScope, TimeSpan deadline);

        [LoggerMessage(
            3263,
            LogLevel.Debug,
            "Post-commit side effects for {JobScope} were abandoned because the host shutdown budget was exhausted."
        )]
        internal static partial void PostCommitSignalAbandonedOnShutdown(ILogger logger, string jobScope);

        [LoggerMessage(
            3264,
            LogLevel.Warning,
            "The Jobs post-commit worker stays closed because activation failed; coordinated enqueues are recovered "
                + "by the scheduler's polling sweep once the host is healthy."
        )]
        internal static partial void StoppedOnActivationFailure(ILogger logger, Exception exception);

        [LoggerMessage(
            3265,
            LogLevel.Warning,
            "One store pass for {SignalCount} post-commit signals failed or ran out of time. Each signal now runs on "
                + "its own, so one that fails again does not hold back the others."
        )]
        internal static partial void SharedPassFailed(ILogger logger, int signalCount, Exception exception);
    }
}
