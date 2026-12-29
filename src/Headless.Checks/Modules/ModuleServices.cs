// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Hosting;

/// <summary>What a generated module calls to register classes that a hand-written registration may already cover.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ModuleServices
{
    /// <summary>
    /// Registers <typeparamref name="TImplementation"/> as itself, unless <paramref name="services"/> already holds it,
    /// and as one of the services of <typeparamref name="TService"/>, unless it already is one.
    /// </summary>
    /// <remarks>
    /// The second registration hands out the object of the first, so the lifetime of the class is stated once, and a line
    /// that registers the class itself decides it, before or after this call. For a disposable class that line has to come
    /// before this call, which reads the lifetime from it.
    /// </remarks>
    /// <typeparam name="TService">The contract whose every service runs.</typeparam>
    /// <typeparam name="TImplementation">The class.</typeparam>
    /// <param name="services">The service collection to register in.</param>
    /// <param name="lifetime">The lifetime of the class when nobody registered it.</param>
    public static void AddRole<
        TService,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation
    >(IServiceCollection services, ServiceLifetime lifetime)
        where TService : class
        where TImplementation : class, TService
    {
        Argument.IsNotNull(services);

        services.TryAdd(ServiceDescriptor.Describe(typeof(TImplementation), typeof(TImplementation), lifetime));

        // Transient asks for the object each time, so it fits any lifetime of the class. But a container disposes what a
        // transient factory returns together with the scope, which would end a disposable singleton early.
        var isDisposable =
            typeof(IDisposable).IsAssignableFrom(typeof(TImplementation))
            || typeof(IAsyncDisposable).IsAssignableFrom(typeof(TImplementation));

        services.TryAddEnumerable(
            ServiceDescriptor.Describe(
                typeof(TService),
                (Func<IServiceProvider, TImplementation>)(
                    static provider => provider.GetRequiredService<TImplementation>()
                ),
                isDisposable ? _LifetimeOf(services, typeof(TImplementation)) : ServiceLifetime.Transient
            )
        );
    }

    private static ServiceLifetime _LifetimeOf(IServiceCollection services, Type type)
    {
        var index = services.Count - 1;

        // AddRole just made sure that there is one. The last one answers.
        while (services[index].IsKeyedService || services[index].ServiceType != type)
        {
            index--;
        }

        return services[index].Lifetime;
    }

    /// <summary>
    /// Adds each of <paramref name="descriptors"/> whose class <paramref name="services"/> does not hold yet, neither as a
    /// service nor as the implementation of one.
    /// </summary>
    /// <remarks>
    /// A class that somebody registered by hand has the lifetime they chose, so the module must not add a second one. A
    /// keyed registration does not count, because it never answers a constructor that asks for the class.
    /// </remarks>
    /// <param name="services">The service collection to register in.</param>
    /// <param name="descriptors">The classes, each registered as itself.</param>
    public static void AddMissing(IServiceCollection services, params ReadOnlySpan<ServiceDescriptor> descriptors)
    {
        Argument.IsNotNull(services);

        // One pass over the collection, however many classes the module has.
        var held = new HashSet<Type>(services.Count);

        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService)
            {
                continue;
            }

            held.Add(descriptor.ServiceType);

            if ((descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType()) is { } implementation)
            {
                held.Add(implementation);
            }
        }

        foreach (var descriptor in descriptors)
        {
            if (held.Add(descriptor.ServiceType))
            {
                services.Add(descriptor);
            }
        }
    }

    /// <summary>
    /// Records the keys of one family that a project declares, so that the start of a host that uses the family names
    /// each one that nothing defines.
    /// </summary>
    /// <remarks>
    /// It only records them. A host that never sets the family up checks nothing, so a project may declare keys that its
    /// host has no use for.
    /// </remarks>
    /// <typeparam name="TKey">The key type of the family, such as <c>Permission</c>.</typeparam>
    /// <param name="services">The service collection to register in.</param>
    /// <param name="keys">The keys. The array is kept, not copied.</param>
    public static void AddKeys<TKey>(IServiceCollection services, params DeclaredKey[] keys)
        where TKey : class
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(keys);

        services.AddSingleton(new DeclaredKeys<TKey>(keys));
    }
}
