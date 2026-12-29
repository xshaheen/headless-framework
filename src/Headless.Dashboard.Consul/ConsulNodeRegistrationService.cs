// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Headless.Dashboard.Consul;

internal sealed class ConsulNodeRegistrationService : IHostedService, IAsyncDisposable, IDisposable
{
    internal static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DeregisterTimeout = TimeSpan.FromSeconds(5);

    private readonly INodeDiscoveryProvider _discoveryProvider;
    private readonly ILogger<ConsulNodeRegistrationService> _logger;
    private readonly TimeProvider _timeProvider;
#pragma warning disable CA2213 // False positive: disposed via Interlocked.Exchange in StopAsync and Dispose.
    private CancellationTokenSource? _loopCts;
#pragma warning restore CA2213
    private Task? _loopTask;
    private readonly TaskCompletionSource _maintenanceArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopped;
    private int _disposed;

    internal Task MaintenanceArmed => _maintenanceArmed.Task;

    [ActivatorUtilitiesConstructor]
    public ConsulNodeRegistrationService(
        INodeDiscoveryProvider discoveryProvider,
        ILogger<ConsulNodeRegistrationService>? logger = null
    )
        : this(discoveryProvider, logger, TimeProvider.System) { }

    internal ConsulNodeRegistrationService(
        INodeDiscoveryProvider discoveryProvider,
        ILogger<ConsulNodeRegistrationService>? logger,
        TimeProvider timeProvider
    )
    {
        _discoveryProvider = discoveryProvider;
        _logger = logger ?? NullLogger<ConsulNodeRegistrationService>.Instance;
        _timeProvider = timeProvider;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var registered = false;

        try
        {
            await _discoveryProvider.RegisterNodeAsync(cancellationToken).ConfigureAwait(false);
            registered = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A transient Consul outage at startup must not stop the host; the maintenance loop retries with backoff.
            _logger.LogInitialRegistrationFailed(ex);
        }

        _loopCts = new CancellationTokenSource();
        _loopTask = _MaintainRegistrationAsync(registered, _loopCts.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _loopCts, value: null) is { } loopCts)
        {
            try
            {
                await loopCts.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                loopCts.Dispose();
            }
        }

        if (_loopTask is { } loopTask)
        {
            try
            {
                await loopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Host shutdown cut the wait short; continue to best-effort deregistration.
            }
        }

        if (_discoveryProvider is ConsulNodeDiscoveryProvider consul)
        {
            // Run deregistration under its own real-time budget because earlier services may already have spent the
            // host's shutdown token.
            using var deregisterCts = new CancellationTokenSource(DeregisterTimeout, _timeProvider);

            try
            {
                await consul.DeregisterNodeAsync(deregisterCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deregisterCts.IsCancellationRequested)
            {
                _logger.LogDeregisterTimedOut();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _loopCts, value: null) is { } loopCts)
        {
            loopCts.Cancel();
            loopCts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        Dispose();
    }

    private async Task _MaintainRegistrationAsync(bool registered, CancellationToken stoppingToken)
    {
        var backoff = new ReconnectBackoff(_timeProvider);

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!registered)
            {
                if (!await backoff.WaitAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                try
                {
                    await _discoveryProvider.RegisterNodeAsync(stoppingToken).ConfigureAwait(false);
                    registered = true;
                    backoff.Reset();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogRegistrationRetryFailed(ex, backoff.Delay);
                }

                continue;
            }

            try
            {
                var delay = Task.Delay(MaintenanceInterval, _timeProvider, stoppingToken);
                _maintenanceArmed.TrySetResult();
                await delay.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (_discoveryProvider is not ConsulNodeDiscoveryProvider consul)
            {
                continue;
            }

            try
            {
                if (!await consul.IsNodeRegisteredAsync(stoppingToken).ConfigureAwait(false))
                {
                    _logger.LogNodeMissingFromConsul();
                    await consul.RegisterNodeAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogRegistrationMaintenanceFailed(ex);
                registered = false;
            }
        }
    }
}

internal static partial class ConsulNodeRegistrationServiceLog
{
    [LoggerMessage(
        EventId = 9,
        EventName = "ConsulInitialRegistrationFailed",
        Level = LogLevel.Warning,
        Message = "Initial Consul node registration failed; will retry in the background"
    )]
    internal static partial void LogInitialRegistrationFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 10,
        EventName = "ConsulRegistrationRetryFailed",
        Level = LogLevel.Warning,
        Message = "Consul node registration retry failed; next retry after {Delay}"
    )]
    internal static partial void LogRegistrationRetryFailed(this ILogger logger, Exception exception, TimeSpan delay);

    [LoggerMessage(
        EventId = 11,
        EventName = "ConsulNodeMissingReRegistering",
        Level = LogLevel.Information,
        Message = "Consul agent no longer lists this node; re-registering"
    )]
    internal static partial void LogNodeMissingFromConsul(this ILogger logger);

    [LoggerMessage(
        EventId = 12,
        EventName = "ConsulRegistrationMaintenanceFailed",
        Level = LogLevel.Warning,
        Message = "Consul node registration check failed; will re-register after backoff"
    )]
    internal static partial void LogRegistrationMaintenanceFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 13,
        EventName = "ConsulDeregisterTimedOut",
        Level = LogLevel.Warning,
        Message = "Consul node deregistration timed out during shutdown"
    )]
    internal static partial void LogDeregisterTimedOut(this ILogger logger);
}
