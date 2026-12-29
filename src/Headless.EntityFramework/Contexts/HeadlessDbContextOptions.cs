// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.EntityFramework;

/// <summary>
/// Configures the save-time pipeline used by <see cref="HeadlessDbContext"/>. The primary knob is the
/// ordered chain of <see cref="IHeadlessSaveEntryProcessor"/> implementations that runs against every
/// tracked <see cref="Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry"/> before <c>SaveChanges</c>
/// is dispatched to the database.
/// </summary>
/// <remarks>
/// Processors execute in registration order. The entity and audit defaults run before consumer-supplied
/// processors. The lifecycle event and message collector defaults stay terminal so custom processors can
/// enrich entries or queue messages before the framework collects and publishes them. Registering the same
/// processor type more than once removes the prior registration and inserts the new one at its effective
/// priority.
/// </remarks>
public sealed class HeadlessDbContextOptions
{
    private static readonly Type[] _TerminalProcessorOrder =
    [
        typeof(HeadlessLocalEventSaveEntryProcessor),
        typeof(HeadlessMessageCollectorSaveEntryProcessor),
    ];

    // The default chain, in order. The constructor registers exactly these, so the chain and the built-in check
    // cannot disagree: a type registered but not listed would keep a change-detection pass it does not need, and a
    // listed type that writes CLR members behind the tracker's back would let a save skip the audit recapture.
    private static readonly Type[] _BuiltInProcessorTypes =
    [
        typeof(HeadlessEntitySaveEntryProcessor),
        typeof(HeadlessAuditSaveEntryProcessor),
        typeof(HeadlessLocalEventSaveEntryProcessor),
        typeof(HeadlessMessageCollectorSaveEntryProcessor),
    ];

    private readonly List<SaveEntryProcessorRegistration> _saveEntryProcessors = [];

    /// <summary>
    /// Initializes the options with the framework's default save-entry processor chain (entity, audit,
    /// local-event, and message-collector processors) in their canonical order.
    /// </summary>
    public HeadlessDbContextOptions()
    {
        foreach (var type in _BuiltInProcessorTypes)
        {
            _InsertSaveEntryProcessor(new(type, ServiceLifetime.Singleton));
        }
    }

    /// <summary>
    /// Registers a save-entry processor. The processor is resolved from the request <see cref="IServiceProvider"/>
    /// once per <c>SaveChanges</c> call and invoked in registration order during the initial pass and again during
    /// domain-event recollection whenever a tracked entity enters a mutating state (<c>Added</c>, <c>Modified</c>,
    /// or <c>Deleted</c>) not yet processed in that save.
    /// </summary>
    /// <typeparam name="TProcessor">Processor implementation to register.</typeparam>
    /// <param name="lifetime">DI lifetime used when registering and resolving the processor.</param>
    /// <returns>The same options instance to support chaining.</returns>
    /// <remarks>
    /// If <typeparamref name="TProcessor"/> is already registered, the prior entry is removed first. Normal
    /// processors are inserted before the terminal lifecycle and message collector processors. Terminal
    /// processors keep their relative framework order.
    /// <para>
    /// A custom registration list (rather than DI's <c>TryAddEnumerable</c>) is intentional: it guarantees
    /// terminal-stage ordering of audit/entity processors before the local-event and message-collector
    /// processors, and provides idempotent re-registration by type (a second registration of the same
    /// <typeparamref name="TProcessor"/> replaces the prior entry rather than producing a duplicate).
    /// </para>
    /// </remarks>
    public HeadlessDbContextOptions AddSaveEntryProcessor<TProcessor>(ServiceLifetime lifetime)
        where TProcessor : class, IHeadlessSaveEntryProcessor
    {
        RemoveSaveEntryProcessor<TProcessor>();
        _InsertSaveEntryProcessor(new(typeof(TProcessor), lifetime));

        return this;
    }

    /// <summary>
    /// Removes any registration of <typeparamref name="TProcessor"/> from the processor chain.
    /// </summary>
    /// <typeparam name="TProcessor">Processor implementation to remove.</typeparam>
    /// <returns><see langword="true"/> if a registration was removed; otherwise <see langword="false"/>.</returns>
    public bool RemoveSaveEntryProcessor<TProcessor>()
        where TProcessor : class, IHeadlessSaveEntryProcessor
    {
        return _saveEntryProcessors.RemoveAll(x => x.ImplementationType == typeof(TProcessor)) > 0;
    }

    internal void RegisterServices(IServiceCollection services)
    {
        foreach (var registration in _saveEntryProcessors)
        {
            services.TryAdd(
                ServiceDescriptor.Describe(
                    registration.ImplementationType,
                    registration.ImplementationType,
                    registration.Lifetime
                )
            );
        }
    }

    /// <summary>
    /// Whether the chain holds only the framework's processors, which write every stamp through the change tracker.
    /// A consumer processor may write CLR members that only a change-detection pass reveals.
    /// </summary>
    internal bool HasOnlyBuiltInSaveEntryProcessors =>
        _saveEntryProcessors.TrueForAll(static x => Array.IndexOf(_BuiltInProcessorTypes, x.ImplementationType) >= 0);

    /// <summary>Whether a save hands the created, updated, and deleted events of its entities to the dispatcher.</summary>
    internal bool DispatchesLifecycleEvents =>
        // The one adds the events to the entity, and the other collects them from it.
        _HasSaveEntryProcessor(typeof(HeadlessLocalEventSaveEntryProcessor))
        && _HasSaveEntryProcessor(typeof(HeadlessMessageCollectorSaveEntryProcessor));

    internal IHeadlessSaveEntryProcessor[] ResolveSaveEntryProcessors(IServiceProvider serviceProvider)
    {
        return
        [
            .. _saveEntryProcessors.Select(x =>
                (IHeadlessSaveEntryProcessor)serviceProvider.GetRequiredService(x.ImplementationType)
            ),
        ];
    }

    private bool _HasSaveEntryProcessor(Type type) => _saveEntryProcessors.Exists(x => x.ImplementationType == type);

    private void _InsertSaveEntryProcessor(SaveEntryProcessorRegistration registration)
    {
        var terminalOrder = _GetTerminalOrder(registration.ImplementationType);

        if (terminalOrder is null)
        {
            _InsertBeforeTerminalProcessors(registration);
            return;
        }

        _InsertTerminalProcessor(registration, terminalOrder.Value);
    }

    private void _InsertBeforeTerminalProcessors(SaveEntryProcessorRegistration registration)
    {
        var firstTerminalIndex = _saveEntryProcessors.FindIndex(x =>
            _GetTerminalOrder(x.ImplementationType) is not null
        );

        if (firstTerminalIndex < 0)
        {
            _saveEntryProcessors.Add(registration);
            return;
        }

        _saveEntryProcessors.Insert(firstTerminalIndex, registration);
    }

    private void _InsertTerminalProcessor(SaveEntryProcessorRegistration registration, int terminalOrder)
    {
        var nextTerminalIndex = _saveEntryProcessors.FindIndex(x =>
        {
            var existingOrder = _GetTerminalOrder(x.ImplementationType);

            return existingOrder is not null && existingOrder > terminalOrder;
        });

        if (nextTerminalIndex < 0)
        {
            _saveEntryProcessors.Add(registration);
            return;
        }

        _saveEntryProcessors.Insert(nextTerminalIndex, registration);
    }

    private static int? _GetTerminalOrder(Type implementationType)
    {
        for (var i = 0; i < _TerminalProcessorOrder.Length; i++)
        {
            if (_TerminalProcessorOrder[i] == implementationType)
            {
                return i;
            }
        }

        return null;
    }

    private readonly record struct SaveEntryProcessorRegistration(Type ImplementationType, ServiceLifetime Lifetime);
}
