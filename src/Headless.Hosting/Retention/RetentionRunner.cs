// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Hosting;

/// <summary>
/// Default <see cref="IRetentionRunner"/> resolving <see cref="IRetentionTarget"/> instances inside a fresh
/// <see cref="AsyncServiceScope"/> per call so scoped targets never trigger captive-dependency errors.
/// </summary>
internal sealed class RetentionRunner : IRetentionRunner, IAsyncDisposable, IDisposable
{
    private const string _DirectTargetFallbackName = "direct.target";

    private readonly IServiceProvider _rootServices;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RetentionMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RetentionRunner> _logger;
    private readonly Type[] _registeredTargetTypes;
    private readonly ServiceDescriptor[]? _directDescriptors;
    private readonly Lock _singletonLock = new();
    private readonly Dictionary<ServiceDescriptor, IRetentionTarget> _singletonDirectTargets = [];
    private readonly List<IRetentionTarget> _ownedSingletons = [];

    public RetentionRunner(
        IServiceProvider rootServices,
        IServiceScopeFactory scopeFactory,
        RetentionMetrics metrics,
        TimeProvider? timeProvider = null,
        ILogger<RetentionRunner>? logger = null,
        IEnumerable<HeadlessRetentionServiceCollectionExtensions.RetentionTargetRegistration>? registrations = null,
        HeadlessRetentionServiceCollectionExtensions.RetentionTargetDescriptors? targetDescriptors = null
    )
    {
        _rootServices = rootServices;
        _scopeFactory = scopeFactory;
        _metrics = metrics;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<RetentionRunner>.Instance;

        var registrationList = registrations?.ToArray() ?? [];
        _registeredTargetTypes = [.. registrationList.Select(static r => r.TargetType)];
        if (targetDescriptors is not null)
        {
            var registeredSet = registrationList
                .Select(static r => r.Descriptor)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            _directDescriptors = targetDescriptors.GetDirectTargetDescriptors(registeredSet);
        }
    }

    internal int RegisteredTargetCount => _registeredTargetTypes.Length;

    public async ValueTask DisposeAsync()
    {
        List<IRetentionTarget> owned;
        lock (_singletonLock)
        {
            owned = [.. _ownedSingletons];
            _ownedSingletons.Clear();
            _singletonDirectTargets.Clear();
        }

        List<Exception>? exceptions = null;
        foreach (var target in owned)
        {
            try
            {
                await _DisposeTargetAsync(target, ownsDisposal: true).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Dispose must attempt every owned singleton even if an earlier one throws.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                exceptions ??= [];
                exceptions.Add(ex);
            }
        }

        if (exceptions is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }
        else if (exceptions is { Count: > 1 })
        {
            throw new AggregateException(exceptions);
        }
    }

    public void Dispose()
    {
        List<IRetentionTarget> owned;
        lock (_singletonLock)
        {
            owned = [.. _ownedSingletons];
            _ownedSingletons.Clear();
            _singletonDirectTargets.Clear();
        }

        List<Exception>? exceptions = null;
        foreach (var target in owned)
        {
            if (target is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
#pragma warning disable CA1031 // Dispose must attempt every owned singleton even if an earlier one throws.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    exceptions ??= [];
                    exceptions.Add(ex);
                }
            }
        }

        if (exceptions is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }
        else if (exceptions is { Count: > 1 })
        {
            throw new AggregateException(exceptions);
        }
    }

    public async ValueTask<IReadOnlyList<RetentionTargetInfo>> ListTargetsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var infos = new List<RetentionTargetInfo>(_registeredTargetTypes.Length);
        foreach (var targetType in _registeredTargetTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = _scopeFactory.CreateAsyncScope();
            var target = (IRetentionTarget)scope.ServiceProvider.GetRequiredService(targetType);
            infos.Add(new RetentionTargetInfo { Name = target.Name, IsEnabled = target.IsEnabled });
        }

        if (_directDescriptors is not null)
        {
            foreach (var descriptor in _directDescriptors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var scope = _scopeFactory.CreateAsyncScope();
                var (target, ownsDisposal) = _ResolveDirectDescriptor(descriptor, scope.ServiceProvider);
                try
                {
                    infos.Add(new RetentionTargetInfo { Name = target.Name, IsEnabled = target.IsEnabled });
                }
                finally
                {
                    await _DisposeTargetAsync(target, ownsDisposal).ConfigureAwait(false);
                }
            }
        }
        else
        {
            await using var directScope = _scopeFactory.CreateAsyncScope();
            foreach (var (_, target) in _FindDirectTargets(directScope.ServiceProvider.GetServices<IRetentionTarget>()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                infos.Add(new RetentionTargetInfo { Name = target.Name, IsEnabled = target.IsEnabled });
            }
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

        if (_directDescriptors is not null)
        {
            for (var i = 0; i < _directDescriptors.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                probes.Add(await _ProbeDirectDescriptorAsync(_directDescriptors[i], i).ConfigureAwait(false));
            }

            return probes;
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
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

        if (_directDescriptors is not null)
        {
            for (var i = 0; i < _directDescriptors.Length; i++)
            {
                callerCancellationToken.ThrowIfCancellationRequested();

                var outcome = await _ExecuteDirectDescriptorAsync(
                        _directDescriptors[i],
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

        List<int>? directIndices = null;
        var directDiscoveryStarted = _timeProvider.GetTimestamp();
        try
        {
            await using var discoveryScope = _scopeFactory.CreateAsyncScope();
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

            await using var scope = _scopeFactory.CreateAsyncScope();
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
#pragma warning disable CA1031, ERP022 // A broken unrelated target must not block invoking a healthy named target.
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

        if (_directDescriptors is not null)
        {
            foreach (var descriptor in _directDescriptors)
            {
                callerCancellationToken.ThrowIfCancellationRequested();

                await using var scope = _scopeFactory.CreateAsyncScope();
                IRetentionTarget? candidate = null;
                var ownsDisposal = false;
                string candidateName;
                try
                {
                    (candidate, ownsDisposal) = _ResolveDirectDescriptor(descriptor, scope.ServiceProvider);
                    candidateName = candidate.Name;
                }
                catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
                {
                    if (candidate is not null)
                    {
                        await _DisposeTargetAsync(candidate, ownsDisposal).ConfigureAwait(false);
                    }

                    throw;
                }
#pragma warning disable CA1031, ERP022 // A broken unrelated target must not block invoking a healthy named target.
                catch (Exception)
                {
                    if (candidate is not null)
                    {
                        await _DisposeTargetAsync(candidate, ownsDisposal).ConfigureAwait(false);
                    }

                    continue;
                }
#pragma warning restore CA1031, ERP022

                try
                {
                    if (string.Equals(candidateName, targetName, StringComparison.OrdinalIgnoreCase))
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
                finally
                {
                    await _DisposeTargetAsync(candidate, ownsDisposal).ConfigureAwait(false);
                }
            }

            throw new ArgumentException($"No retention target is named '{targetName}'.", nameof(targetName));
        }

        try
        {
            await using var directScope = _scopeFactory.CreateAsyncScope();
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
        _metrics.RecordFailed(targetName, duration);
        _logger.LogRetentionFailed(targetName, error);

        return new RetentionTargetOutcome
        {
            Name = targetName,
            Status = RetentionTargetStatus.Failed,
            Duration = duration,
            Error = error,
        };
    }

    private (IRetentionTarget Target, bool OwnsDisposal) _ResolveDirectDescriptor(
        ServiceDescriptor descriptor,
        IServiceProvider scopedServices
    )
    {
        if (descriptor.ImplementationInstance is IRetentionTarget instance)
        {
            return (instance, false);
        }

        if (descriptor.Lifetime == ServiceLifetime.Singleton)
        {
            return (_ResolveSingletonDirectDescriptor(descriptor), false);
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return ((IRetentionTarget)factory(scopedServices), true);
        }

        if (descriptor.ImplementationType is { } implementationType)
        {
            return (_CreateInstance(scopedServices, implementationType), true);
        }

        throw new InvalidOperationException("Retention target service descriptor has no implementation.");
    }

    private IRetentionTarget _ResolveSingletonDirectDescriptor(ServiceDescriptor descriptor)
    {
        lock (_singletonLock)
        {
            if (_singletonDirectTargets.TryGetValue(descriptor, out var existing))
            {
                return existing;
            }

            IRetentionTarget created;
            var ownsDisposal = false;

            if (descriptor.ImplementationFactory is { } factory)
            {
                created = (IRetentionTarget)factory(_rootServices);
                ownsDisposal = true;
            }
            else if (descriptor.ImplementationType is { } implementationType)
            {
                created = _CreateInstance(_rootServices, implementationType);
                ownsDisposal = true;
            }
            else
            {
                throw new InvalidOperationException("Retention target service descriptor has no implementation.");
            }

            _singletonDirectTargets[descriptor] = created;

            if (ownsDisposal)
            {
                _ownedSingletons.Add(created);
            }

            return created;
        }
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2067:UnrecognizedReflectionPattern",
        Justification = "Directly registered IRetentionTarget implementation types are registered by the host in DI."
    )]
    private static IRetentionTarget _CreateInstance(IServiceProvider services, Type implementationType)
    {
        return (IRetentionTarget)ActivatorUtilities.CreateInstance(services, implementationType);
    }

    private static async ValueTask _DisposeTargetAsync(IRetentionTarget target, bool ownsDisposal)
    {
        if (!ownsDisposal)
        {
            return;
        }

        if (target is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (target is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static string _GetDirectDescriptorFallbackName(ServiceDescriptor descriptor, int index)
    {
        return descriptor.ImplementationType?.Name
            ?? descriptor.ImplementationInstance?.GetType().Name
            ?? string.Create(CultureInfo.InvariantCulture, $"{_DirectTargetFallbackName}[{index}]");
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
            await using var scope = _scopeFactory.CreateAsyncScope();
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

    private async ValueTask<RetentionTargetProbe> _ProbeDirectDescriptorAsync(ServiceDescriptor descriptor, int index)
    {
        var name = _GetDirectDescriptorFallbackName(descriptor, index);
        var activated = false;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var (target, ownsDisposal) = _ResolveDirectDescriptor(descriptor, scope.ServiceProvider);
            try
            {
                name = target.Name;
                activated = true;
                return new RetentionTargetProbe(name, target.IsEnabled, Error: null, ActivationFailed: false);
            }
            finally
            {
                await _DisposeTargetAsync(target, ownsDisposal).ConfigureAwait(false);
            }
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
            await using var scope = _scopeFactory.CreateAsyncScope();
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
#pragma warning disable CA1031 // Per-target isolation: one failing target must not block remaining targets.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return (RecordFailure(targetName, ex, _timeProvider.GetElapsedTime(started)), !activated);
        }
    }

    private async ValueTask<RetentionTargetOutcome> _ExecuteDirectDescriptorAsync(
        ServiceDescriptor descriptor,
        int index,
        bool respectEnabled,
        CancellationToken budgetToken,
        CancellationToken callerCancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();
        var targetName = _GetDirectDescriptorFallbackName(descriptor, index);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var (target, ownsDisposal) = _ResolveDirectDescriptor(descriptor, scope.ServiceProvider);
            try
            {
                targetName = target.Name;

                return await _ExecuteTargetAsync(target, respectEnabled, budgetToken, callerCancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                await _DisposeTargetAsync(target, ownsDisposal).ConfigureAwait(false);
            }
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
#pragma warning disable CA1031 // Per-target isolation: one failing target must not block remaining targets.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return RecordFailure(targetName, ex, _timeProvider.GetElapsedTime(started));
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
            await using var scope = _scopeFactory.CreateAsyncScope();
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
#pragma warning disable CA1031 // Per-target isolation: one failing target must not block remaining targets.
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

            _metrics.RecordCompleted(target.Name, result.DeletedCount, result.DroppedPartitionCount, duration);

            if (result.DroppedPartitionCount > 0)
            {
                _logger.LogRetentionPartitionsDropped(target.Name, result.DroppedPartitionCount);
            }

            if (result.DeletedCount > 0 || result.FailedSideEffects > 0)
            {
                _logger.LogRetentionDeleted(target.Name, result.DeletedCount, result.BatchesExecuted, result.HasMore);
            }
            else if (result.DroppedPartitionCount == 0)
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
                DroppedPartitionCount = result.DroppedPartitionCount,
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

    [LoggerMessage(
        EventId = 103,
        EventName = "RetentionPartitionsDropped",
        Level = LogLevel.Information,
        Message = "Retention target '{TargetName}' dropped {DroppedPartitionCount} whole partition(s)."
    )]
    internal static partial void LogRetentionPartitionsDropped(
        this ILogger logger,
        string targetName,
        int droppedPartitionCount
    );
}
