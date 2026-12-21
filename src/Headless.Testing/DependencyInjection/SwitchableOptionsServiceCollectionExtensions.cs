// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Testing.DependencyInjection;

/// <summary>Extension methods for registering <see cref="SwitchableOptions{TOptions}"/> in test containers.</summary>
[PublicAPI]
public static class SwitchableOptionsServiceCollectionExtensions
{
    /// <summary>
    /// Replaces any <see cref="IOptions{TOptions}"/>, <see cref="IOptionsSnapshot{TOptions}"/>, and
    /// <see cref="IOptionsMonitor{TOptions}"/> registrations with a <see cref="SwitchableOptions{TOptions}"/> seeded
    /// with <paramref name="initialValue"/>, and registers <see cref="SwitchableOptions{TOptions}"/> itself for direct
    /// resolution.
    /// </summary>
    /// <typeparam name="TOptions">The options type.</typeparam>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="initialValue">The initial and default options instance.</param>
    /// <returns>The registered <see cref="SwitchableOptions{TOptions}"/> instance.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="initialValue"/> is <see langword="null"/>.
    /// </exception>
    public static SwitchableOptions<TOptions> AddSwitchableOptions<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
    >(this IServiceCollection services, TOptions initialValue)
        where TOptions : class
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(initialValue);

        return services.AddSwitchableOptions(new SwitchableOptions<TOptions>(initialValue));
    }

    /// <summary>
    /// Replaces any <see cref="IOptions{TOptions}"/>, <see cref="IOptionsSnapshot{TOptions}"/>, and
    /// <see cref="IOptionsMonitor{TOptions}"/> registrations with <paramref name="options"/>, and registers
    /// <see cref="SwitchableOptions{TOptions}"/> itself for direct resolution.
    /// </summary>
    /// <typeparam name="TOptions">The options type.</typeparam>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="options">The <see cref="SwitchableOptions{TOptions}"/> instance to register.</param>
    /// <returns>The registered <paramref name="options"/> instance.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="services"/> or <paramref name="options"/> is <see langword="null"/>.
    /// </exception>
    public static SwitchableOptions<TOptions> AddSwitchableOptions<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
    >(this IServiceCollection services, SwitchableOptions<TOptions> options)
        where TOptions : class
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(options);

        _RemoveExisting<TOptions>(services);

        services.AddSingleton(options);
        services.AddSingleton<IOptions<TOptions>>(options);
        services.AddSingleton<IOptionsSnapshot<TOptions>>(options);
        services.AddSingleton<IOptionsMonitor<TOptions>>(options);

        return options;
    }

    /// <summary>
    /// Replaces any <see cref="IOptions{TOptions}"/>, <see cref="IOptionsSnapshot{TOptions}"/>, and
    /// <see cref="IOptionsMonitor{TOptions}"/> registrations with a <see cref="SwitchableOptions{TOptions}"/> whose
    /// initial value is created by <see cref="IOptionsFactory{TOptions}"/> (preserving the host's configuration
    /// bindings, post-configure callbacks, and option validators), and registers
    /// <see cref="SwitchableOptions{TOptions}"/> itself for direct resolution.
    /// </summary>
    /// <typeparam name="TOptions">The options type.</typeparam>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddSwitchableOptions<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
    >(this IServiceCollection services)
        where TOptions : class
    {
        Argument.IsNotNull(services);

        services.AddOptions();
        _RemoveExisting<TOptions>(services);

        services.AddSingleton(static sp => new SwitchableOptions<TOptions>(
            sp.GetRequiredService<IOptionsFactory<TOptions>>().Create(Options.DefaultName)
        ));
        services.AddSingleton<IOptions<TOptions>>(static sp => sp.GetRequiredService<SwitchableOptions<TOptions>>());
        services.AddSingleton<IOptionsSnapshot<TOptions>>(static sp =>
            sp.GetRequiredService<SwitchableOptions<TOptions>>()
        );
        services.AddSingleton<IOptionsMonitor<TOptions>>(static sp =>
            sp.GetRequiredService<SwitchableOptions<TOptions>>()
        );

        return services;
    }

    private static void _RemoveExisting<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions
    >(IServiceCollection services)
        where TOptions : class
    {
        services.RemoveAll<SwitchableOptions<TOptions>>();
        services.RemoveAll<IOptions<TOptions>>();
        services.RemoveAll<IOptionsSnapshot<TOptions>>();
        services.RemoveAll<IOptionsMonitor<TOptions>>();
    }
}
