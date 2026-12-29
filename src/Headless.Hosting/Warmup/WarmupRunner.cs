// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Headless.Hosting;

/// <summary>
/// Runs every registered <see cref="IWarmup" /> concurrently in the background once the host has started, retrying each
/// failure until it succeeds or the host stops, and reports whether the warm-ups that gate readiness have finished.
/// </summary>
/// <remarks>
/// It never throws out of the background run: a faulted background task would read as a crashed host, and a warm-up
/// failure only delays readiness. As an <see cref="IInitializer" /> it lets a test server wait until the host is warm.
/// </remarks>
internal sealed partial class WarmupRunner(
    IServiceScopeFactory scopes,
    IEnumerable<WarmupFactory> factories,
    ILogger<WarmupRunner> logger
) : IHostedLifecycleService, IInitializer, IDisposable
{
    private readonly ConcurrentDictionary<int, PendingWarmup> _pending = new();
    private volatile TaskCompletionSource _gated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _stopping;
    private Task? _run;
    private int _started;
    private int _remainingGating;
    private int _readyRecorded;

    public bool IsInitialized => _gated.Task.IsCompletedSuccessfully;

    public Task WaitForInitializationAsync(CancellationToken cancellationToken = default) =>
        _gated.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Names each gating warm-up that has not finished and its last error, or returns <see langword="null" /> when the
    /// host is warm.
    /// </summary>
    public string? DescribePending()
    {
        if (IsInitialized)
        {
            return null;
        }

        if (Volatile.Read(ref _started) == 0)
        {
            return "Warm-up has not started.";
        }

        var snapshot = _pending.ToArray();

        if (snapshot.Length == 0)
        {
            return IsInitialized ? null : "Warming up...";
        }

        var steps = snapshot
            .OrderBy(static p => p.Value.Name, StringComparer.Ordinal)
            .ThenBy(static p => p.Key)
            .Select(static p => p.Value.Error is null ? p.Value.Name : $"{p.Value.Name} (last error: {p.Value.Error})");

        return "Warming up: " + string.Join("; ", steps);
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        // A restarted host warms up again, so it must not report the earlier start's completion.
        if (_gated.Task.IsCompleted)
        {
            _gated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _pending.Clear();
        Volatile.Write(ref _started, 0);
        Volatile.Write(ref _remainingGating, 0);
        Volatile.Write(ref _readyRecorded, 0);

        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        _stopping = new CancellationTokenSource();

        // Planned in a short scope here, not in the background run, so the readiness check names every pending
        // warm-up from the first probe after the start returns, while each warm-up still executes in its own scope.
        IReadOnlyList<PlannedWarmup> planned;

        await using (var planningScope = scopes.CreateAsyncScope())
        {
            if (!_TryPlan(planningScope.ServiceProvider, out planned))
            {
                Volatile.Write(ref _started, 1);

                return;
            }
        }

        var gating = planned.Where(static w => w.GatesReadiness).ToList();

        foreach (var warmup in gating)
        {
            _pending[warmup.Index] = new PendingWarmup(warmup.Name, Error: null);
        }

        Volatile.Write(ref _remainingGating, gating.Count);
        Volatile.Write(ref _started, 1);

        if (gating.Count == 0)
        {
            _SetReady();
        }

        var token = _stopping.Token;
        _run = Task.Run(() => _RunAllAsync(planned, token), CancellationToken.None);
    }

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        if (_stopping is not null)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_run is not null)
        {
            await _run.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        _stopping?.Dispose();
        _stopping = null;
        _run = null;

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stopping?.Dispose();
        _stopping = null;
    }

    private bool _TryPlan(IServiceProvider services, out IReadOnlyList<PlannedWarmup> planned)
    {
#pragma warning disable CA1031 // False positive: a warm-up that cannot be constructed only keeps the host unready; the host must not crash.
        try
        {
            var registeredFactories = factories as IReadOnlyList<WarmupFactory> ?? [.. factories];
            var warmups = services.GetServices<IWarmup>().ToList();
            var useFactories = registeredFactories.Count == warmups.Count;

            planned =
            [
                .. warmups.Select(
                    (w, index) =>
                        new PlannedWarmup(
                            index,
                            w.Name,
                            w.GatesReadiness,
                            useFactories ? registeredFactories[index] : null
                        )
                ),
            ];

            return true;
        }
        catch (Exception exception)
        {
            _pending[-1] = new PendingWarmup("(construction)", exception.Message);
            LogWarmupFailed(logger, exception, "(construction)", 1);
            planned = [];

            return false;
        }
#pragma warning restore CA1031
    }

    private Task _RunAllAsync(IReadOnlyList<PlannedWarmup> planned, CancellationToken cancellationToken)
    {
        return Task.WhenAll(planned.Select(w => _RunOneAsync(w, cancellationToken)));
    }

    private async Task _RunOneAsync(PlannedWarmup planned, CancellationToken cancellationToken)
    {
        // Real time on purpose: the back-off paces retries against external systems, not an app schedule.
        var backoff = new ReconnectBackoff();
        var started = Stopwatch.GetTimestamp();

        for (var attempt = 1; ; attempt++)
        {
            var attemptStarted = Stopwatch.GetTimestamp();

            try
            {
                await _RunAttemptAsync(planned, cancellationToken).ConfigureAwait(false);
                HostingTelemetry.WarmupAttemptCompleted(
                    planned.Name,
                    attempt,
                    Stopwatch.GetElapsedTime(attemptStarted),
                    fault: null
                );
                var elapsed = Stopwatch.GetElapsedTime(started);
                _Complete(planned);
                LogWarmupCompleted(logger, planned.Name, attempt, elapsed.TotalMilliseconds);

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // False positive: a failed warm-up is retried and reported by the readiness check; the host must not crash.
            catch (Exception exception)
            {
                HostingTelemetry.WarmupAttemptCompleted(
                    planned.Name,
                    attempt,
                    Stopwatch.GetElapsedTime(attemptStarted),
                    exception
                );

                if (planned.GatesReadiness)
                {
                    _pending[planned.Index] = new PendingWarmup(planned.Name, exception.Message);
                }

                LogWarmupFailed(logger, exception, planned.Name, attempt);
            }
#pragma warning restore CA1031

            if (!await backoff.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private async Task _RunAttemptAsync(PlannedWarmup planned, CancellationToken cancellationToken)
    {
        // Each attempt runs in its own scope, disposed before any back-off wait, so a failed attempt never holds
        // scoped resources (such as a DbContext) across back-off or poisons the next retry.
        await using var scope = scopes.CreateAsyncScope();

        // Construct only this warm-up inside its own scope; fall back to positional lookup only when an
        // IWarmup was registered directly without AddWarmup.
        var warmup = planned.Factory is not null
            ? planned.Factory.Create(scope.ServiceProvider)
            : scope.ServiceProvider.GetServices<IWarmup>().ElementAt(planned.Index);

        await warmup.WarmUpAsync(cancellationToken).ConfigureAwait(false);
    }

    private void _Complete(PlannedWarmup planned)
    {
        if (!planned.GatesReadiness)
        {
            return;
        }

        if (Interlocked.Decrement(ref _remainingGating) == 0)
        {
            // Flip readiness before clearing the last pending entry so DescribePending() never sees an empty
            // dictionary while IsInitialized is still false.
            _SetReady();
        }

        _pending.TryRemove(planned.Index, out _);
    }

    private readonly record struct PlannedWarmup(int Index, string Name, bool GatesReadiness, WarmupFactory? Factory);

    private readonly record struct PendingWarmup(string Name, string? Error);

    private void _SetReady()
    {
        // Recorded before the gate opens, so whoever waits for readiness sees the measurement; the flag keeps two
        // warm-ups that finish together from recording it twice.
        if (Interlocked.Exchange(ref _readyRecorded, 1) == 0)
        {
            HostingTelemetry.HostReady();
        }

        _gated.TrySetResult();
    }

    [LoggerMessage(
        EventId = 1,
        EventName = "WarmupCompleted",
        Level = LogLevel.Information,
        Message = "Warm-up {Warmup} completed on attempt {Attempt} after {ElapsedMs:F0} ms"
    )]
    private static partial void LogWarmupCompleted(ILogger logger, string warmup, int attempt, double elapsedMs);

    [LoggerMessage(
        EventId = 2,
        EventName = "WarmupFailed",
        Level = LogLevel.Warning,
        Message = "Warm-up {Warmup} failed on attempt {Attempt} and is retried"
    )]
    private static partial void LogWarmupFailed(ILogger logger, Exception exception, string warmup, int attempt);
}
