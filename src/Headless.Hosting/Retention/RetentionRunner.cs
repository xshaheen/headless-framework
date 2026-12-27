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
    private const string _DirectTargetFallbackName = "direct.target";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ILogger<RetentionRunner> _logger = logger ?? NullLogger<RetentionRunner>.Instance;
    private readonly Type[] _registeredTargetTypes = registrations?.Select(static r => r.TargetType).ToArray() ?? [];

    internal int RegisteredTargetCount => _registeredTargetTypes.Length;

    public async ValueTask<IReadOnlyList<RetentionTargetInfo>> ListTargetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var infos = new List<RetentionTargetInfo>(_registeredTargetTypes.Length);
        foreach (var targetType in _registeredTargetTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
            infos.Add(new RetentionTargetInfo { Name = target.Name, IsEnabled = target.IsEnabled });
        }

        await using var directScope = scopeFactory.CreateAsyncScope();
        foreach (var (_, target) in _FindDirectTargets(directScope.ServiceProvider.GetServices<IRetentionTarget>()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            infos.Add(new RetentionTargetInfo { Name = target.Name, IsEnabled = target.IsEnabled });
        }

        return infos;
    }

    internal async ValueTask<IReadOnlyList<RetentionTargetProbe>> ProbeTargetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var probes = new List<RetentionTargetProbe>(_registeredTargetTypes.Length);
        var anyRegisteredActivationFailed = false;

        foreach (var targetType in _registeredTargetTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var probe = await _ProbeTargetTypeAsync(targetType).ConfigureAwait(false);
            anyRegisteredActivationFailed |= probe.ActivationFailed;
            probes.Add(probe);
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            foreach (var (_, target) in _FindDirectTargets(scope.ServiceProvider.GetServices<IRetentionTarget>()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = target.GetType().Name;
                try
                {
                    name = target.Name;
                    probes.Add(new RetentionTargetProbe(name, target.IsEnabled, Error: null, ActivationFailed: false));
                }
#pragma warning disable CA1031 // Probe isolates misconfigured targets so CLI list/run can report them without aborting healthy targets.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    probes.Add(new RetentionTargetProbe(name, IsEnabled: false, Error: ex, ActivationFailed: false));
                }
            }
        }
#pragma warning disable CA1031 // Direct IRetentionTarget enumeration must not abort probing when an unrelated target constructor throws.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!anyRegisteredActivationFailed)
            {
                probes.Add(
                    new RetentionTargetProbe(
                        _DirectTargetFallbackName,
                        IsEnabled: false,
                        Error: ex,
                        ActivationFailed: true
                    )
                );
            }
        }

        return probes;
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
        var anyRegisteredActivationFailed = false;

        foreach (var targetType in _registeredTargetTypes)
        {
            callerCancellationToken.ThrowIfCancellationRequested();

            var (outcome, activationFailed) = await _ExecuteTargetTypeAsync(
                    targetType,
                    respectEnabled: true,
                    budgetToken,
                    callerCancellationToken
                )
                .ConfigureAwait(false);
            anyRegisteredActivationFailed |= activationFailed;
            outcomes.Add(outcome);
        }

        List<int>? directIndices = null;
        var directDiscoveryStarted = _timeProvider.GetTimestamp();
        try
        {
            await using var discoveryScope = scopeFactory.CreateAsyncScope();
            directIndices =
            [
                .. _FindDirectTargets(discoveryScope.ServiceProvider.GetServices<IRetentionTarget>())
                    .Select(static x => x.Index),
            ];
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Direct IRetentionTarget discovery isolates activation faults when no registered target already failed activation.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!anyRegisteredActivationFailed)
            {
                outcomes.Add(
                    RecordFailure(_DirectTargetFallbackName, ex, _timeProvider.GetElapsedTime(directDiscoveryStarted))
                );
            }
        }

        if (directIndices is not null)
        {
            foreach (var index in directIndices)
            {
                callerCancellationToken.ThrowIfCancellationRequested();

                var outcome = await _ExecuteTargetAtIndexAsync(
                        index,
                        respectEnabled: true,
                        budgetToken,
                        callerCancellationToken
                    )
                    .ConfigureAwait(false);
                outcomes.Add(outcome);
            }
        }

        return new RetentionRunSummary
        {
            Outcomes = outcomes,
            TotalDuration = _timeProvider.GetElapsedTime(runStarted),
        };
    }

    public ValueTask<RetentionTargetOutcome> RunAsync(
        string targetName,
        CancellationToken cancellationToken = default
    ) => RunWithBudgetAsync(targetName, budgetToken: cancellationToken, callerCancellationToken: cancellationToken);

    internal async ValueTask<RetentionTargetOutcome> RunWithBudgetAsync(
        string targetName,
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(targetName);
        callerCancellationToken.ThrowIfCancellationRequested();

        var anyRegisteredActivationFailed = false;

        foreach (var targetType in _registeredTargetTypes)
        {
            callerCancellationToken.ThrowIfCancellationRequested();

            await using var scope = scopeFactory.CreateAsyncScope();
            IRetentionTarget target;
            string candidateName;
            try
            {
                target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
                candidateName = target.Name;
            }
            catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031, ERP022 // A broken unrelated target must not prevent invoking a healthy named target; its error surfaces via RunAllAsync or list.
            catch (Exception)
            {
                anyRegisteredActivationFailed = true;
                continue;
            }
#pragma warning restore CA1031, ERP022

            if (string.Equals(candidateName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return await _ExecuteTargetAsync(target, respectEnabled: false, budgetToken, callerCancellationToken)
                    .ConfigureAwait(false);
            }
        }

        try
        {
            await using var directScope = scopeFactory.CreateAsyncScope();
            foreach (
                var (_, candidate) in _FindDirectTargets(directScope.ServiceProvider.GetServices<IRetentionTarget>())
            )
            {
                if (string.Equals(candidate.Name, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return await _ExecuteTargetAsync(
                            candidate,
                            respectEnabled: false,
                            budgetToken,
                            callerCancellationToken
                        )
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Only suppress when GetServices<IRetentionTarget>() failed on an already-known throwing registered target.
        catch (Exception) when (anyRegisteredActivationFailed)
#pragma warning restore CA1031
        {
            // Fall through to ArgumentException below; the named target was not among healthy registered targets.
        }

        throw new ArgumentException($"No retention target is named '{targetName}'.", nameof(targetName));
    }

    internal RetentionTargetOutcome RecordFailure(string targetName, Exception error, TimeSpan duration)
    {
        metrics.RecordFailed(targetName, duration);
        _logger.LogRetentionFailed(targetName, error);

        return new RetentionTargetOutcome
        {
            Name = targetName,
            Status = RetentionTargetStatus.Failed,
            Duration = duration,
            Error = error,
        };
    }

    private List<(int Index, IRetentionTarget Target)> _FindDirectTargets(IEnumerable<IRetentionTarget> resolved)
    {
        Dictionary<Type, int>? registeredCounts = null;
        if (_registeredTargetTypes.Length > 0)
        {
            registeredCounts = [with(_registeredTargetTypes.Length)];
            foreach (var type in _registeredTargetTypes)
            {
                registeredCounts[type] = registeredCounts.TryGetValue(type, out var count) ? count + 1 : 1;
            }
        }

        var direct = new List<(int Index, IRetentionTarget Target)>();
        var index = 0;

        foreach (var target in resolved)
        {
            var type = target.GetType();
            if (registeredCounts is not null && registeredCounts.TryGetValue(type, out var remaining) && remaining > 0)
            {
                registeredCounts[type] = remaining - 1;
            }
            else
            {
                direct.Add((index, target));
            }

            index++;
        }

        return direct;
    }

    private async ValueTask<RetentionTargetProbe> _ProbeTargetTypeAsync(Type targetType)
    {
        var name = targetType.Name;
        var activated = false;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
            name = target.Name;
            activated = true;
            return new RetentionTargetProbe(name, target.IsEnabled, Error: null, ActivationFailed: false);
        }
#pragma warning disable CA1031 // Per-target isolation boundary for CLI probing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new RetentionTargetProbe(name, IsEnabled: false, Error: ex, ActivationFailed: !activated);
        }
    }

    private async ValueTask<(RetentionTargetOutcome Outcome, bool ActivationFailed)> _ExecuteTargetTypeAsync(
        Type targetType,
        bool respectEnabled,
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();
        var targetName = targetType.Name;
        var activated = false;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
            targetName = target.Name;
            activated = true;

            if (respectEnabled && !target.IsEnabled)
            {
                return (
                    new RetentionTargetOutcome
                    {
                        Name = targetName,
                        Status = RetentionTargetStatus.Skipped,
                        Duration = TimeSpan.Zero,
                    },
                    ActivationFailed: false
                );
            }

            if (budgetToken.IsCancellationRequested && !callerCancellationToken.IsCancellationRequested)
            {
                return (
                    RecordFailure(
                        targetName,
                        new TimeoutException("The timeout elapsed before this retention target started."),
                        TimeSpan.Zero
                    ),
                    ActivationFailed: false
                );
            }

            var outcome = await _ExecuteTargetAsync(target, respectEnabled: false, budgetToken, callerCancellationToken)
                .ConfigureAwait(false);
            return (outcome, ActivationFailed: false);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (budgetToken.IsCancellationRequested)
        {
            var timeoutEx = new TimeoutException("The timeout elapsed while this retention target was running.", ex);
            return (RecordFailure(targetName, timeoutEx, _timeProvider.GetElapsedTime(started)), !activated);
        }
#pragma warning disable CA1031 // Per-target isolation boundary: one misconfigured or failing target must not block remaining targets.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (RecordFailure(targetName, ex, _timeProvider.GetElapsedTime(started)), !activated);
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
            var timeoutEx = new TimeoutException("The timeout elapsed while this retention target was running.", ex);
            return RecordFailure(targetName, timeoutEx, _timeProvider.GetElapsedTime(started));
        }
#pragma warning disable CA1031 // Per-target isolation boundary: one misconfigured or failing target must not block remaining targets.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return RecordFailure(targetName, ex, _timeProvider.GetElapsedTime(started));
        }
    }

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
                return RecordFailure(
                    target.Name,
                    new TimeoutException("The timeout elapsed before this retention target started."),
                    TimeSpan.Zero
                );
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
            var timeoutEx = new TimeoutException("The timeout elapsed while this retention target was running.", ex);
            return RecordFailure(target.Name, timeoutEx, _timeProvider.GetElapsedTime(started));
        }
#pragma warning disable CA1031 // Per-target isolation boundary: one unavailable store must not prevent remaining targets from running.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return RecordFailure(target.Name, ex, _timeProvider.GetElapsedTime(started));
        }
    }
}

internal readonly record struct RetentionTargetProbe(
    string Name,
    bool IsEnabled,
    Exception? Error,
    bool ActivationFailed
);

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
