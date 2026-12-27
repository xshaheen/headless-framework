// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Hosting;

/// <summary>
/// Default <see cref="IRetentionRunner"/> resolving <see cref="IRetentionTarget"/> instances inside a fresh
/// <see cref="AsyncServiceScope"/> per call so scoped targets never trigger captive-dependency errors.
/// </summary>
internal sealed class RetentionRunner(
    IServiceScopeFactory scopeFactory,
    RetentionMetrics metrics,
    TimeProvider? timeProvider = null,
    ILogger<RetentionRunner>? logger = null,
    IEnumerable<HeadlessRetentionServiceCollectionExtensions.RetentionTargetRegistration>? registrations = null
) : IRetentionRunner
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ILogger<RetentionRunner> _logger = logger ?? NullLogger<RetentionRunner>.Instance;
    private readonly Type[] _registeredTargetTypes = registrations?.Select(static r => r.TargetType).ToArray() ?? [];

    internal int RegisteredTargetCount => _registeredTargetTypes.Length;

    public async ValueTask<IReadOnlyList<RetentionTargetInfo>> ListTargetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_registeredTargetTypes.Length > 0)
        {
            var infos = new List<RetentionTargetInfo>(_registeredTargetTypes.Length);
            foreach (var targetType in _registeredTargetTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var scope = scopeFactory.CreateAsyncScope();
                var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
                infos.Add(new RetentionTargetInfo { Name = target.Name, IsEnabled = target.IsEnabled });
            }

            return infos;
        }

        await using var fallbackScope = scopeFactory.CreateAsyncScope();
        var targets = fallbackScope.ServiceProvider.GetServices<IRetentionTarget>();

        return [.. targets.Select(static t => new RetentionTargetInfo { Name = t.Name, IsEnabled = t.IsEnabled })];
    }

    internal async ValueTask<IReadOnlyList<RetentionTargetProbe>> ProbeTargetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_registeredTargetTypes.Length > 0)
        {
            var probes = new List<RetentionTargetProbe>(_registeredTargetTypes.Length);
            foreach (var targetType in _registeredTargetTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                probes.Add(await _ProbeTargetTypeAsync(targetType).ConfigureAwait(false));
            }

            return probes;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var targets = scope.ServiceProvider.GetServices<IRetentionTarget>();
        return
        [
            .. targets.Select(static t =>
            {
                try
                {
                    return new RetentionTargetProbe(t.Name, t.IsEnabled, Error: null);
                }
#pragma warning disable CA1031 // Probe isolates misconfigured targets so CLI list/run can report them without aborting healthy targets.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    return new RetentionTargetProbe(t.Name, IsEnabled: false, Error: ex);
                }
            }),
        ];
    }

    public async ValueTask<RetentionRunSummary> RunAllAsync(CancellationToken cancellationToken = default)
    {
        return await RunAllWithBudgetAsync(budgetToken: cancellationToken, callerCancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    internal async ValueTask<RetentionRunSummary> RunAllWithBudgetAsync(
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        var runStarted = _timeProvider.GetTimestamp();
        var outcomes = new List<RetentionTargetOutcome>();

        if (_registeredTargetTypes.Length > 0)
        {
            foreach (var targetType in _registeredTargetTypes)
            {
                callerCancellationToken.ThrowIfCancellationRequested();

                var outcome = await _ExecuteTargetTypeAsync(
                        targetType,
                        respectEnabled: true,
                        budgetToken,
                        callerCancellationToken
                    )
                    .ConfigureAwait(false);
                outcomes.Add(outcome);
            }

            return new RetentionRunSummary
            {
                Outcomes = outcomes,
                TotalDuration = _timeProvider.GetElapsedTime(runStarted),
            };
        }

        int targetCount;
        await using (var discoveryScope = scopeFactory.CreateAsyncScope())
        {
            targetCount = discoveryScope.ServiceProvider.GetServices<IRetentionTarget>().Count();
        }

        for (var i = 0; i < targetCount; i++)
        {
            callerCancellationToken.ThrowIfCancellationRequested();

            var outcome = await _ExecuteTargetAtIndexAsync(
                    i,
                    respectEnabled: true,
                    budgetToken,
                    callerCancellationToken
                )
                .ConfigureAwait(false);
            outcomes.Add(outcome);
        }

        return new RetentionRunSummary
        {
            Outcomes = outcomes,
            TotalDuration = _timeProvider.GetElapsedTime(runStarted),
        };
    }

    public async ValueTask<RetentionTargetOutcome> RunAsync(
        string targetName,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(targetName);
        cancellationToken.ThrowIfCancellationRequested();

        if (_registeredTargetTypes.Length > 0)
        {
            foreach (var targetType in _registeredTargetTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await using var scope = scopeFactory.CreateAsyncScope();
                IRetentionTarget target;
                string candidateName;
                try
                {
                    target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
                    candidateName = target.Name;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
#pragma warning disable CA1031, ERP022 // A broken unrelated target must not prevent invoking a healthy named target; its error surfaces via RunAllAsync or list.
                catch (Exception)
                {
                    continue;
                }
#pragma warning restore CA1031, ERP022

                if (string.Equals(candidateName, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return await _ExecuteTargetAsync(target, respectEnabled: false, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            throw new ArgumentException($"No retention target is named '{targetName}'.", nameof(targetName));
        }

        await using var fallbackScope = scopeFactory.CreateAsyncScope();
        var matched = fallbackScope
            .ServiceProvider.GetServices<IRetentionTarget>()
            .FirstOrDefault(t => string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No retention target is named '{targetName}'.", nameof(targetName));

        return await _ExecuteTargetAsync(matched, respectEnabled: false, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<RetentionTargetProbe> _ProbeTargetTypeAsync(Type targetType)
    {
        var name = targetType.Name;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
            name = target.Name;
            return new RetentionTargetProbe(name, target.IsEnabled, Error: null);
        }
#pragma warning disable CA1031 // Per-target isolation boundary for CLI probing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new RetentionTargetProbe(name, IsEnabled: false, Error: ex);
        }
    }

    private async ValueTask<RetentionTargetOutcome> _ExecuteTargetTypeAsync(
        Type targetType,
        bool respectEnabled,
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();
        var targetName = targetType.Name;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
            targetName = target.Name;

            if (respectEnabled && !target.IsEnabled)
            {
                return new RetentionTargetOutcome
                {
                    Name = targetName,
                    Status = RetentionTargetStatus.Skipped,
                    Duration = TimeSpan.Zero,
                };
            }

            if (budgetToken.IsCancellationRequested && !callerCancellationToken.IsCancellationRequested)
            {
                return new RetentionTargetOutcome
                {
                    Name = targetName,
                    Status = RetentionTargetStatus.Failed,
                    Duration = TimeSpan.Zero,
                    Error = new TimeoutException("The timeout elapsed before this retention target started."),
                };
            }

            return await _ExecuteTargetAsync(target, respectEnabled: false, budgetToken, callerCancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (budgetToken.IsCancellationRequested)
        {
            var duration = _timeProvider.GetElapsedTime(started);
            var timeoutEx = new TimeoutException("The timeout elapsed while this retention target was running.", ex);
            metrics.RecordFailed(targetName, duration);
            _logger.LogRetentionFailed(targetName, timeoutEx);

            return new RetentionTargetOutcome
            {
                Name = targetName,
                Status = RetentionTargetStatus.Failed,
                Duration = duration,
                Error = timeoutEx,
            };
        }
#pragma warning disable CA1031 // Per-target isolation boundary: one misconfigured or failing target must not block remaining targets.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var duration = _timeProvider.GetElapsedTime(started);
            metrics.RecordFailed(targetName, duration);
            _logger.LogRetentionFailed(targetName, ex);

            return new RetentionTargetOutcome
            {
                Name = targetName,
                Status = RetentionTargetStatus.Failed,
                Duration = duration,
                Error = ex,
            };
        }
    }

    private async ValueTask<RetentionTargetOutcome> _ExecuteTargetAtIndexAsync(
        int index,
        bool respectEnabled,
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();
        var targetName = string.Create(CultureInfo.InvariantCulture, $"target[{index}]");

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = scope.ServiceProvider.GetServices<IRetentionTarget>().ElementAt(index);
            targetName = target.Name;

            return await _ExecuteTargetAsync(target, respectEnabled, budgetToken, callerCancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (budgetToken.IsCancellationRequested)
        {
            var duration = _timeProvider.GetElapsedTime(started);
            var timeoutEx = new TimeoutException("The timeout elapsed while this retention target was running.", ex);
            metrics.RecordFailed(targetName, duration);
            _logger.LogRetentionFailed(targetName, timeoutEx);

            return new RetentionTargetOutcome
            {
                Name = targetName,
                Status = RetentionTargetStatus.Failed,
                Duration = duration,
                Error = timeoutEx,
            };
        }
#pragma warning disable CA1031 // Per-target isolation boundary: one misconfigured or failing target must not block remaining targets.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var duration = _timeProvider.GetElapsedTime(started);
            metrics.RecordFailed(targetName, duration);
            _logger.LogRetentionFailed(targetName, ex);

            return new RetentionTargetOutcome
            {
                Name = targetName,
                Status = RetentionTargetStatus.Failed,
                Duration = duration,
                Error = ex,
            };
        }
    }

    private ValueTask<RetentionTargetOutcome> _ExecuteTargetAsync(
        IRetentionTarget target,
        bool respectEnabled,
        CancellationToken cancellationToken
    ) => _ExecuteTargetAsync(target, respectEnabled, cancellationToken, cancellationToken);

    private async ValueTask<RetentionTargetOutcome> _ExecuteTargetAsync(
        IRetentionTarget target,
        bool respectEnabled,
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();

        try
        {
            if (respectEnabled && !target.IsEnabled)
            {
                return new RetentionTargetOutcome
                {
                    Name = target.Name,
                    Status = RetentionTargetStatus.Skipped,
                    Duration = TimeSpan.Zero,
                };
            }

            if (budgetToken.IsCancellationRequested && !callerCancellationToken.IsCancellationRequested)
            {
                return new RetentionTargetOutcome
                {
                    Name = target.Name,
                    Status = RetentionTargetStatus.Failed,
                    Duration = TimeSpan.Zero,
                    Error = new TimeoutException("The timeout elapsed before this retention target started."),
                };
            }

            var result = await target.RunAsync(budgetToken).ConfigureAwait(false);
            var duration = _timeProvider.GetElapsedTime(started);

            metrics.RecordCompleted(target.Name, result.DeletedCount, duration);

            if (result.DeletedCount > 0 || result.FailedSideEffects > 0)
            {
                _logger.LogRetentionDeleted(target.Name, result.DeletedCount, result.BatchesExecuted, result.HasMore);
            }
            else
            {
                _logger.LogRetentionEmpty(target.Name, result.BatchesExecuted);
            }

            return new RetentionTargetOutcome
            {
                Name = target.Name,
                Status = RetentionTargetStatus.Succeeded,
                DeletedCount = result.DeletedCount,
                BatchesExecuted = result.BatchesExecuted,
                HasMore = result.HasMore,
                FailedSideEffects = result.FailedSideEffects,
                Duration = duration,
            };
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (budgetToken.IsCancellationRequested)
        {
            var duration = _timeProvider.GetElapsedTime(started);
            var timeoutEx = new TimeoutException("The timeout elapsed while this retention target was running.", ex);
            metrics.RecordFailed(target.Name, duration);
            _logger.LogRetentionFailed(target.Name, timeoutEx);

            return new RetentionTargetOutcome
            {
                Name = target.Name,
                Status = RetentionTargetStatus.Failed,
                Duration = duration,
                Error = timeoutEx,
            };
        }
#pragma warning disable CA1031 // Per-target isolation boundary: one unavailable store must not prevent remaining targets from running.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var duration = _timeProvider.GetElapsedTime(started);
            metrics.RecordFailed(target.Name, duration);
            _logger.LogRetentionFailed(target.Name, ex);

            return new RetentionTargetOutcome
            {
                Name = target.Name,
                Status = RetentionTargetStatus.Failed,
                Duration = duration,
                Error = ex,
            };
        }
    }
}

internal readonly record struct RetentionTargetProbe(string Name, bool IsEnabled, Exception? Error);

internal static partial class RetentionRunnerLog
{
    [LoggerMessage(
        EventId = 100,
        EventName = "RetentionDeleted",
        Level = LogLevel.Information,
        Message = "Retention target '{TargetName}' deleted {DeletedCount} row(s) across {BatchesExecuted} batch(es) (hasMore={HasMore})."
    )]
    internal static partial void LogRetentionDeleted(
        this ILogger logger,
        string targetName,
        int deletedCount,
        int batchesExecuted,
        bool hasMore
    );

    [LoggerMessage(
        EventId = 101,
        EventName = "RetentionEmpty",
        Level = LogLevel.Debug,
        Message = "Retention target '{TargetName}' deleted 0 rows across {BatchesExecuted} batch(es)."
    )]
    internal static partial void LogRetentionEmpty(this ILogger logger, string targetName, int batchesExecuted);

    [LoggerMessage(
        EventId = 102,
        EventName = "RetentionFailed",
        Level = LogLevel.Warning,
        Message = "Retention target '{TargetName}' failed; remaining targets will continue and this target will retry on the next pass."
    )]
    internal static partial void LogRetentionFailed(this ILogger logger, string targetName, Exception exception);
}
