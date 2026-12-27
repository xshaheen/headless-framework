// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Dashboard;

/// <summary>
/// Reads one module's changes from its store every change-poll interval and hands them to the
/// <see cref="DashboardEventPublisher"/>, so a change made through any node reaches this node's streams.
/// </summary>
/// <remarks>
/// A failed read marks the module's views <c>Stale</c> once and skips doubling numbers of intervals, up to
/// <see cref="MaxSkippedIntervals"/>, before the next try with the same cursor; the first read that succeeds clears
/// <c>Stale</c>. A read that answers without some of the module's sources is a success that names them. The reader's
/// timer starts when the reader is created, so its intervals count from the stream that started it.
/// </remarks>
internal sealed class ChangeReader : IDisposable
{
    /// <summary>The most intervals a failing reader waits between tries.</summary>
    internal const int MaxSkippedIntervals = 15;

    /// <summary>The most reads one interval makes while the source reports more changes waiting.</summary>
    internal const int MaxReadsPerTick = 10;

    private readonly string _moduleId;
    private readonly IDashboardChangeSource _source;
    private readonly DashboardEventPublisher _publisher;
    private readonly ILogger _logger;
    private readonly PeriodicTimer _timer;
    private readonly long _generation;
#pragma warning disable CA2213 // False positive: Dispose hands it to a continuation that disposes it once the loop ends.
    private readonly CancellationTokenSource _stopping = new();
#pragma warning restore CA2213
    private readonly Task _loop;
    private int _disposed;

    /// <summary>Starts reading the changes of <paramref name="moduleId"/>.</summary>
    public ChangeReader(
        string moduleId,
        IDashboardChangeSource source,
        DashboardEventPublisher publisher,
        TimeSpan interval,
        TimeProvider timeProvider,
        ILogger logger
    )
    {
        _moduleId = moduleId;
        _source = source;
        _publisher = publisher;
        _logger = logger;
        _timer = new PeriodicTimer(interval, timeProvider);
        _generation = _publisher.BeginReader(_moduleId);
        _loop = Task.Run(() => _RunAsync(_stopping.Token));
    }

    /// <summary>
    /// Stops the reader without waiting for a read in flight; the source sees its token cancelled.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stopping.Cancel();
        _timer.Dispose();
        _publisher.ForgetStale(_moduleId, _generation);

        // The loop ends on its own once cancelled; the token source outlives it until the loop finishes, and any fault
        // is observed here so a shutting-down reader never surfaces as an unobserved task exception.
        _ = _loop.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                ((CancellationTokenSource)state!).Dispose();
            },
            _stopping,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private async Task _RunAsync(CancellationToken cancellationToken)
    {
        string? cursor = null;
        var failures = 0;
        var skip = 0;
        var first = true;
        var succeeded = false;

        try
        {
            while (true)
            {
                // The start cursor is read at once, so the first read covers changes since the stream opened.
                if (!first && !await _timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                first = false;

                if (skip > 0)
                {
                    skip--;
                    continue;
                }

                try
                {
                    if (cursor is null)
                    {
                        cursor = await _source.GetStartCursorAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        // One page per interval falls further behind on every interval once writes outpace a
                        // page, so a full page is followed by the next one at once; the cap keeps a write storm from
                        // turning the reader into a busy loop.
                        for (var read = 1; ; read++)
                        {
                            var batch = await _source.ReadChangesAsync(cursor, cancellationToken).ConfigureAwait(false);

                            foreach (var change in batch.Changes)
                            {
                                _publisher.Accept(change);
                            }

                            // Each published page moves the cursor, so a later read of the interval that fails
                            // retries only what it missed.
                            cursor = batch.Cursor;

                            // A read that reached only some sources is still a success: the module stays live, and
                            // its views name the sources it missed.
                            _publisher.ReportUnavailable(_moduleId, batch.UnavailableSources ?? [], _generation);

                            if (!batch.HasMore || read >= MaxReadsPerTick)
                            {
                                break;
                            }
                        }
                    }

                    if (failures > 0 || (!succeeded && _publisher.IsStale(_moduleId)))
                    {
                        _publisher.ReportStale(_moduleId, stale: false, _generation);
                    }

                    failures = 0;
                    succeeded = true;
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    // This loop is the read's only caller: a failing store must not end the stream, so the failure is
                    // logged, the views are told the module is stale, and the same read is retried later.
                    failures++;
                    skip = (int)Math.Min(MaxSkippedIntervals, (1L << Math.Min(failures, 30)) - 1);
                    _logger.ChangeReadFailed(e, _moduleId, skip + 1);

                    if (failures == 1)
                    {
                        _publisher.ReportStale(_moduleId, stale: true, _generation);
                    }
                }
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped: the node's last stream closed or the host is stopping, even if a store read faulted while
            // shutting down.
        }
    }
}

internal static partial class ChangeReaderLog
{
    [LoggerMessage(
        EventId = 2210,
        EventName = "DashboardChangeReadFailed",
        Level = LogLevel.Warning,
        Message = "Dashboard module {ModuleId} failed to read its changes; its live views show stale, and the read is "
            + "retried after {Intervals} change-poll intervals"
    )]
    internal static partial void ChangeReadFailed(
        this ILogger logger,
        Exception exception,
        string moduleId,
        int intervals
    );
}
