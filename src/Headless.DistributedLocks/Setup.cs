// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.DistributedLocks;

/// <summary>
/// Entry point for registering Headless Distributed Locks in the DI container.
/// Call <c>services.AddHeadlessDistributedLocks(setup => setup.Use…(…))</c> once per
/// application to wire a backend provider and the shared lock infrastructure.
/// </summary>
[PublicAPI]
public static class SetupDistributedLocks
{
    private const string _ProvidersHint = "`UseInMemory`, `UseRedis`, `UsePostgreSql`, or `UseSqlServer`";

    private static readonly ServiceDescriptor _StandaloneBinding = ServiceDescriptor.Singleton<
        IConfigureOptions<DistributedLockOptions>
    >(static sp => new ConfigureNamedOptions<DistributedLockOptions>(Options.DefaultName, options =>
        sp.GetService<IConfiguration>()?.GetSection(DistributedLockOptions.SectionPath).Bind(options)
    ));

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers Headless Distributed Locks and a single backend provider with the DI
        /// container. The <paramref name="configure"/> callback must call exactly one
        /// <c>Use*</c> provider extension (e.g., <c>setup.UseRedis(…)</c>); zero or multiple
        /// provider registrations throw <see cref="InvalidOperationException"/> at setup time.
        /// </summary>
        /// <param name="configure">
        /// Delegate that configures the setup builder, including selecting and configuring the
        /// backend provider via a <c>Use*</c> extension method.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="configure"/> is <see langword="null"/>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// Thrown when zero or more than one provider is configured, or when
        /// <c>AddHeadlessDistributedLocks</c> is called more than once for the same provider.
        /// </exception>
        public IServiceCollection AddHeadlessDistributedLocks(Action<HeadlessDistributedLocksSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessDistributedLocksSetupBuilder(services);
            configure(setup);

            return _AddDistributedLocksCore(services, setup);
        }
    }

    /// <summary>
    /// Registers <see cref="DistributedLockOptions"/> for a database package that takes transaction locks without
    /// <c>AddHeadlessDistributedLocks</c>. Such a host has no <c>ConfigureOptions()</c> to call, so this binds the shared
    /// section itself; on a host that also calls <c>AddHeadlessDistributedLocks</c>, in either order, only
    /// <c>ConfigureOptions()</c> binds it.
    /// </summary>
    internal static void AddStandaloneDistributedLockOptions(this IServiceCollection services)
    {
        services.AddOptions<DistributedLockOptions, DistributedLockOptionsValidator>();

        if (!_HasProvider(services))
        {
            services.Add(_StandaloneBinding);
            services.TrackOptionsConfigurationSection<DistributedLockOptions>(DistributedLockOptions.SectionPath);
        }
    }

    private static IServiceCollection _AddDistributedLocksCore(
        IServiceCollection services,
        HeadlessDistributedLocksSetupBuilder setup
    )
    {
        _GuardSingleDistributedLocksProvider(
            services,
            setup.Extensions.Count,
            setup.Extensions.Count == 1 ? setup.Extensions.Single().GetType().FullName ?? "unknown" : "unknown"
        );

        // From here on ConfigureOptions() decides whether the shared section is read, also when a database package
        // registered its standalone transaction locks first.
        services.Remove(_StandaloneBinding);

        services.Configure<DistributedLockOptions, DistributedLockOptionsValidator>(_ => { });

        // Environments sharing one lock store keep their resources, and the Redis release channel built from the same
        // prefix, apart. PostgreSQL and SQL Server locks are scoped to their database, which already keeps environments
        // apart, so those providers leave the host prefix out of their names.
        services.ApplyHeadlessPrefix<DistributedLockOptions>(static (options, prefix) => options.HostPrefix = prefix);

        foreach (var extension in setup.Extensions)
        {
            extension.AddServices(services);
        }

        foreach (var action in setup.CrossCuttingExtensions)
        {
            action(services);
        }

        return services;
    }

    private static void _GuardSingleDistributedLocksProvider(
        IServiceCollection services,
        int extensionCount,
        string extensionTypeName
    )
    {
        if (extensionCount != 1)
        {
            throw new InvalidOperationException(
                extensionCount == 0
                    ? $"Headless.DistributedLocks requires exactly one provider. Call one of {_ProvidersHint}."
                    : $"Headless.DistributedLocks requires exactly one provider. Multiple providers were configured; call only one of {_ProvidersHint}."
            );
        }

        if (_HasProvider(services))
        {
            throw new InvalidOperationException(
                $"Headless.DistributedLocks requires exactly one provider. Multiple providers were configured; call only one of {_ProvidersHint}."
            );
        }

        services.AddSingleton(new DistributedLocksProviderRegistration(extensionTypeName));
    }

    private static bool _HasProvider(IServiceCollection services)
    {
        return services.Any(static descriptor =>
            descriptor.ServiceType == typeof(DistributedLocksProviderRegistration)
        );
    }

    private sealed record DistributedLocksProviderRegistration(string Provider);
}

/// <summary>
/// Extension methods for registering storage-backed distributed-lock primitives
/// (<see cref="IDistributedLock"/>, <see cref="IDistributedReadWriteLock"/>, and
/// <see cref="IDistributedSemaphoreProvider"/>) from an <see cref="IDistributedLocksOptionsExtension"/>.
/// </summary>
[PublicAPI]
public static class DistributedLockCoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers mutex-lock core services using <typeparamref name="TStorage"/> as the
    /// singleton storage backend. Delegates to the factory overload.
    /// </summary>
    public static IServiceCollection AddDistributedLockCore<TStorage>(this IServiceCollection services)
        where TStorage : class, IDistributedLockStorage
    {
        Argument.IsNotNull(services);

        services.TryAddSingleton<TStorage>();

        return services.AddDistributedLockCore(static provider => provider.GetRequiredService<TStorage>());
    }

    /// <summary>
    /// Registers <see cref="IDistributedLock"/> and its <see cref="IDistributedLockReleaseListener"/>
    /// entry using the supplied <paramref name="storageFactory"/>. All registrations are idempotent
    /// via <c>TryAdd*</c> so repeated calls do not accumulate duplicate descriptors.
    /// </summary>
    public static IServiceCollection AddDistributedLockCore(
        this IServiceCollection services,
        Func<IServiceProvider, IDistributedLockStorage> storageFactory
    )
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(storageFactory);

        services.AddSingletonOptionValue<DistributedLockOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHeadlessGuidGenerator();
        services.AddLocalReleaseSignal();

        // TryAddSingleton on the concrete + the public interface keeps repeated
        // AddHeadlessDistributedLocks(...) calls idempotent inside a single provider extension.
        // Two AddSingleton calls would accumulate descriptors and register two distinct lambdas
        // resolving against the same concrete type.
        services.TryAddSingleton<DistributedLock>(provider => new DistributedLock(
            storageFactory(provider),
            provider.GetRequiredService<IDistributedLockReleaseSignal>(),
            provider.GetRequiredService<DistributedLockOptions>(),
            provider.GetRequiredService<IGuidGenerator>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<DistributedLock>>()
        ));

        services.TryAddSingleton<IDistributedLock>(sp => sp.GetRequiredService<DistributedLock>());

        // Register the listener pointing at the same concrete instance so that a decorator wrapped around
        // IDistributedLock does not break the lock-release wake-up signal (the transport always reaches the real
        // DistributedLock). TryAddEnumerable keeps repeated primitive registrations idempotent, and the transport fans
        // out over the collected IEnumerable<IDistributedLockReleaseListener>, so the mutex, semaphore, and
        // reader-writer providers share one wake-up seam.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDistributedLockReleaseListener, DistributedLock>(static sp =>
                sp.GetRequiredService<DistributedLock>()
            )
        );

        return services;
    }

    /// <summary>
    /// Registers reader-writer lock core services using <typeparamref name="TStorage"/> as the
    /// singleton storage backend. Delegates to the factory overload.
    /// </summary>
    public static IServiceCollection AddDistributedReadWriteLockCore<TStorage>(this IServiceCollection services)
        where TStorage : class, IDistributedReadWriteLockStorage
    {
        Argument.IsNotNull(services);

        services.TryAddSingleton<TStorage>();

        return services.AddDistributedReadWriteLockCore(static provider => provider.GetRequiredService<TStorage>());
    }

    /// <summary>
    /// Registers <see cref="IDistributedReadWriteLock"/> and its <see cref="IDistributedLockReleaseListener"/>
    /// entry using the supplied <paramref name="storageFactory"/>. All registrations are idempotent via
    /// <c>TryAdd*</c>.
    /// </summary>
    public static IServiceCollection AddDistributedReadWriteLockCore(
        this IServiceCollection services,
        Func<IServiceProvider, IDistributedReadWriteLockStorage> storageFactory
    )
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(storageFactory);

        services.AddSingletonOptionValue<DistributedLockOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHeadlessGuidGenerator();
        services.AddLocalReleaseSignal();

        services.TryAddSingleton<DistributedReadWriteLock>(provider => new DistributedReadWriteLock(
            storageFactory(provider),
            provider.GetRequiredService<IDistributedLockReleaseSignal>(),
            provider.GetRequiredService<DistributedLockOptions>(),
            provider.GetRequiredService<IGuidGenerator>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<DistributedReadWriteLock>>()
        ));

        services.TryAddSingleton<IDistributedReadWriteLock>(sp => sp.GetRequiredService<DistributedReadWriteLock>());

        // Join the lock-released fan-out with the same singleton so a release wakes reader-writer waiters too.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDistributedLockReleaseListener, DistributedReadWriteLock>(static sp =>
                sp.GetRequiredService<DistributedReadWriteLock>()
            )
        );

        return services;
    }

    /// <summary>
    /// Registers semaphore core services using <typeparamref name="TStorage"/> as the
    /// singleton storage backend. Delegates to the factory overload.
    /// </summary>
    public static IServiceCollection AddDistributedSemaphoreCore<TStorage>(this IServiceCollection services)
        where TStorage : class, IDistributedSemaphoreStorage
    {
        Argument.IsNotNull(services);

        services.TryAddSingleton<TStorage>();

        return services.AddDistributedSemaphoreCore(static provider => provider.GetRequiredService<TStorage>());
    }

    /// <summary>
    /// Registers <see cref="IDistributedSemaphoreProvider"/> and its
    /// <see cref="IDistributedLockReleaseListener"/> entry using the supplied
    /// <paramref name="storageFactory"/>. All registrations are idempotent via <c>TryAdd*</c>.
    /// </summary>
    public static IServiceCollection AddDistributedSemaphoreCore(
        this IServiceCollection services,
        Func<IServiceProvider, IDistributedSemaphoreStorage> storageFactory
    )
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(storageFactory);

        services.AddSingletonOptionValue<DistributedLockOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHeadlessGuidGenerator();
        services.AddLocalReleaseSignal();

        services.TryAddSingleton(provider => new DistributedSemaphoreProvider(
            storageFactory(provider),
            provider.GetRequiredService<IDistributedLockReleaseSignal>(),
            provider.GetRequiredService<DistributedLockOptions>(),
            provider.GetRequiredService<IGuidGenerator>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<DistributedSemaphoreProvider>>()
        ));

        services.TryAddSingleton<IDistributedSemaphoreProvider>(sp =>
            sp.GetRequiredService<DistributedSemaphoreProvider>()
        );

        // Register as a release listener so a release signal wakes semaphore waiters
        // alongside mutex waiters. TryAddEnumerable keeps repeated registrations idempotent.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IDistributedLockReleaseListener, DistributedSemaphoreProvider>(static sp =>
                sp.GetRequiredService<DistributedSemaphoreProvider>()
            )
        );

        return services;
    }
}

internal static class DistributedLockReleaseSignalServiceCollectionExtensions
{
    /// <summary>
    /// Registers the default release signal, which wakes this process's waiters and logs once that other hosts poll.
    /// <c>TryAdd</c> keeps a signal registered first, such as the in-process provider's silent one, and a cross-host
    /// transport replaces it from a cross-cutting extension that runs after the provider.
    /// </summary>
    internal static IServiceCollection AddLocalReleaseSignal(this IServiceCollection services)
    {
        services.TryAddSingleton<IDistributedLockReleaseSignal>(static sp => new LocalDistributedLockReleaseSignal(
            sp,
            sp.GetRequiredService<ILogger<LocalDistributedLockReleaseSignal>>()
        ));

        return services;
    }

    /// <summary>
    /// Registers the in-process release signal without its log line, for a provider that only ever runs in one process,
    /// where a release has no other host to reach.
    /// </summary>
    internal static IServiceCollection AddSingleProcessReleaseSignal(this IServiceCollection services)
    {
        services.TryAddSingleton<IDistributedLockReleaseSignal>(static sp => new LocalDistributedLockReleaseSignal(
            sp,
            logger: null
        ));

        return services;
    }
}
