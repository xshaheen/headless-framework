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
    ILogger<RetentionRunner>? logger = null
) : IRetentionRunner
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ILogger<RetentionRunner> _logger = logger ?? NullLogger<RetentionRunner>.Instance;

    public async ValueTask<IReadOnlyList<RetentionTargetInfo>> ListTargetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using var scope = scopeFactory.CreateAsyncScope();
        var targets = scope.ServiceProvider.GetServices<IRetentionTarget>();

        return [.. targets.Select(static t => new RetentionTargetInfo { Name = t.Name, IsEnabled = t.IsEnabled })];
    }

    public async ValueTask<RetentionRunSummary> RunAllAsync(CancellationToken cancellationToken = default)
    {
        var runStarted = _timeProvider.GetTimestamp();
        var outcomes = new List<RetentionTargetOutcome>();

        int targetCount;
        await using (var discoveryScope = scopeFactory.CreateAsyncScope())
        {
            targetCount = discoveryScope.ServiceProvider.GetServices<IRetentionTarget>().Count();
        }

        for (var i = 0; i < targetCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var outcome = await _ExecuteTargetAtIndexAsync(i, respectEnabled: true, cancellationToken)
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

        await using var scope = scopeFactory.CreateAsyncScope();
        var target = scope
            .ServiceProvider.GetServices<IRetentionTarget>()
            .FirstOrDefault(t => string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No retention target is named '{targetName}'.", nameof(targetName));

        return await _ExecuteTargetAsync(target, respectEnabled: false, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<RetentionTargetOutcome> _ExecuteTargetAtIndexAsync(
        int index,
        bool respectEnabled,
        CancellationToken cancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();
        var targetName = string.Create(CultureInfo.InvariantCulture, $"target[{index}]");

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = scope.ServiceProvider.GetServices<IRetentionTarget>().ElementAt(index);
            targetName = target.Name;

            return await _ExecuteTargetAsync(target, respectEnabled, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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

    private async ValueTask<RetentionTargetOutcome> _ExecuteTargetAsync(
        IRetentionTarget target,
        bool respectEnabled,
        CancellationToken cancellationToken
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

            var result = await target.RunAsync(cancellationToken).ConfigureAwait(false);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
