// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.DistributedLocks;

/// <summary>
/// Fluent builder passed to the <c>configure</c> callback of
/// <see cref="SetupDistributedLocks"/> that lets callers bind global lock options and register
/// exactly one backend provider before the DI container is finalized.
/// </summary>
/// <remarks>
/// Exactly one provider extension must be registered via <see cref="RegisterExtension"/> before
/// <see cref="SetupDistributedLocks"/> completes; zero or multiple registrations throw
/// <see cref="InvalidOperationException"/> at setup time.
/// </remarks>
[PublicAPI]
public sealed class HeadlessDistributedLocksSetupBuilder
{
    internal HeadlessDistributedLocksSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<IDistributedLocksOptionsExtension> Extensions { get; } = [];

    internal Action<IServiceCollection>? ReleaseSignal { get; private set; }

    internal List<Action<IServiceCollection>> CrossCuttingExtensions { get; } = [];

    /// <summary>
    /// Binds <see cref="DistributedLockOptions"/> from the canonical <see cref="DistributedLockOptions.SectionPath"/>
    /// (<c>Headless:DistributedLocks</c>) configuration section and registers FluentValidation-backed startup
    /// validation. Returns the same builder for chaining.
    /// </summary>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    public HeadlessDistributedLocksSetupBuilder ConfigureOptions()
    {
        Services.AddOptions<DistributedLockOptions>().BindSection(DistributedLockOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="DistributedLockOptions"/> from the supplied <paramref name="configuration"/>
    /// section and registers FluentValidation-backed startup validation.
    /// Returns the same builder for chaining.
    /// </summary>
    /// <param name="configuration">
    /// The configuration section whose values are bound to <see cref="DistributedLockOptions"/>.
    /// </param>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="configuration"/> is <see langword="null"/>.
    /// </exception>
    public HeadlessDistributedLocksSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.Configure<DistributedLockOptions, DistributedLockOptionsValidator>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="DistributedLockOptions"/> with an inline delegate and registers
    /// FluentValidation-backed startup validation.
    /// Returns the same builder for chaining.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options instance.</param>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    public HeadlessDistributedLocksSetupBuilder ConfigureOptions(Action<DistributedLockOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure<DistributedLockOptions, DistributedLockOptionsValidator>(configure);

        return this;
    }

    /// <summary>
    /// Configures <see cref="DistributedLockOptions"/> with a delegate that receives both the
    /// options instance and the resolved <see cref="IServiceProvider"/>, and registers
    /// FluentValidation-backed startup validation.
    /// Returns the same builder for chaining.
    /// </summary>
    /// <param name="configure">
    /// Delegate that mutates the options instance using resolved services.
    /// </param>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    public HeadlessDistributedLocksSetupBuilder ConfigureOptions(
        Action<DistributedLockOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(configure);

        Services.Configure<DistributedLockOptions, DistributedLockOptionsValidator>(configure);

        return this;
    }

    /// <summary>
    /// Configures <see cref="DistributedLocksStorageOptions"/> (the schema the fencing sequence lives in) using
    /// the supplied delegate. Applies to every relational provider; providers that create no schema-bound object
    /// ignore it.
    /// </summary>
    /// <param name="configure">Delegate that mutates the storage options instance.</param>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="configure"/> is <see langword="null"/>.
    /// </exception>
    public HeadlessDistributedLocksSetupBuilder ConfigureStorage(Action<DistributedLocksStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        // No validator here: the selected provider attaches the one that knows its dialect, so the same
        // schema string is checked against PostgreSQL or SQL Server identifier rules, never both.
        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds <see cref="DistributedLocksStorageOptions"/> from the canonical
    /// <see cref="DistributedLocksStorageOptions.SectionPath"/> (<c>Headless:DistributedLocks:Storage</c>)
    /// configuration section.
    /// </summary>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    public HeadlessDistributedLocksSetupBuilder ConfigureStorage()
    {
        Services.AddOptions<DistributedLocksStorageOptions>().BindSection(DistributedLocksStorageOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="DistributedLocksStorageOptions"/> from the supplied <see cref="IConfiguration"/>
    /// section — pass the <c>Headless:DistributedLocks:Storage</c> section to bind
    /// <c>Headless:DistributedLocks:Storage:Schema</c>.
    /// </summary>
    /// <param name="configuration">The configuration section whose values are bound to the storage options.</param>
    /// <returns>The same <see cref="HeadlessDistributedLocksSetupBuilder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="configuration"/> is <see langword="null"/>.
    /// </exception>
    public HeadlessDistributedLocksSetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<DistributedLocksStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Registers a backend provider extension. Exactly one extension must be registered;
    /// <see cref="SetupDistributedLocks"/> enforces this constraint at setup time.
    /// Provider packages call this method from their <c>Use*</c> builder extensions — callers
    /// should not need to call it directly.
    /// </summary>
    /// <param name="extension">The provider extension to register.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="extension"/> is <see langword="null"/>.
    /// </exception>
    public void RegisterExtension(IDistributedLocksOptionsExtension extension)
    {
        Argument.IsNotNull(extension);

        Extensions.Add(extension);
    }

    /// <summary>
    /// Queues the signal that announces a release to the waiters on other hosts. A later call replaces an earlier one, and
    /// only the last one's action runs, after the provider and before the cross-cutting extensions, so a replaced signal
    /// leaves nothing registered.
    /// </summary>
    /// <param name="action">
    /// The deferred action that replaces the default <see cref="IDistributedLockReleaseSignal"/> and registers what the
    /// new one needs.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="action"/> is <see langword="null"/>.
    /// </exception>
    public void RegisterReleaseSignal(Action<IServiceCollection> action)
    {
        ReleaseSignal = Argument.IsNotNull(action);
    }

    /// <summary>
    /// Queues a cross-cutting contribution applied after the provider, so it can replace a default the provider
    /// registered. Unlike <see cref="RegisterExtension"/>, it does not count as a provider.
    /// </summary>
    /// <param name="action">The deferred service registration action.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="action"/> is <see langword="null"/>.
    /// </exception>
    public void RegisterCrossCuttingExtension(Action<IServiceCollection> action)
    {
        Argument.IsNotNull(action);

        CrossCuttingExtensions.Add(action);
    }
}
