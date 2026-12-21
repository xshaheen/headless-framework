// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Features;

/// <summary>Builder passed to the <c>AddHeadlessFeatures</c> configure delegate; used to select a storage provider and tune management options.</summary>
/// <remarks>
/// Exactly one storage provider must be selected per registration (for example <c>UseEntityFramework</c>,
/// <c>UsePostgreSql</c>, or <c>UseSqlServer</c>). Call <c>ConfigureStorage</c> to override table
/// and schema names, and <c>ConfigureManagement</c> to tune caching, lock timeouts, or the dynamic
/// store toggle. Calling <c>AddHeadlessFeatures</c> a second time on the same <c>IServiceCollection</c>
/// is safe — the core services are registered only once.
/// </remarks>
[PublicAPI]
public sealed class HeadlessFeaturesSetupBuilder
{
    internal HeadlessFeaturesSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<IFeaturesStorageOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Binds the shared <see cref="FeaturesStorageOptions"/> from the canonical
    /// <see cref="FeaturesStorageOptions.SectionPath"/> (<c>Headless:Features:Storage</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessFeaturesSetupBuilder ConfigureStorage()
    {
        Services.AddOptions<FeaturesStorageOptions>().BindSection(FeaturesStorageOptions.SectionPath);

        return this;
    }

    /// <summary>Applies <paramref name="configure"/> to the shared <see cref="FeaturesStorageOptions"/> (schema names, table names, etc.).</summary>
    /// <param name="configure">A delegate that mutates the storage options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessFeaturesSetupBuilder ConfigureStorage(Action<FeaturesStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds the shared <see cref="FeaturesStorageOptions"/> from <paramref name="configuration"/>; pass the
    /// <c>Headless:Features:Storage</c> section. Repeated calls compose in call order with the delegate overload.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessFeaturesSetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<FeaturesStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Binds <see cref="FeatureManagementOptions"/> from the canonical
    /// <see cref="FeatureManagementOptions.SectionPath"/> (<c>Headless:Features</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessFeaturesSetupBuilder ConfigureManagement()
    {
        Services.AddOptions<FeatureManagementOptions>().BindSection(FeatureManagementOptions.SectionPath);

        return this;
    }

    /// <summary>Binds <see cref="FeatureManagementOptions"/> from <paramref name="configuration"/>.</summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessFeaturesSetupBuilder ConfigureManagement(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<FeatureManagementOptions>(configuration);

        return this;
    }

    /// <summary>Registers a management options configuration delegate that is resolved at startup.</summary>
    /// <param name="configure">A delegate that mutates <see cref="FeatureManagementOptions"/>.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessFeaturesSetupBuilder ConfigureManagement(Action<FeatureManagementOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Registers a management options configuration delegate that receives the <see cref="IServiceProvider"/> for late-bound configuration.</summary>
    /// <param name="configure">A delegate that mutates <see cref="FeatureManagementOptions"/> using resolved services.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessFeaturesSetupBuilder ConfigureManagement(
        Action<FeatureManagementOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Adds a storage provider extension that contributes its services during the <c>AddHeadlessFeatures</c> pipeline.</summary>
    /// <param name="extension">The extension to register.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension"/> is <see langword="null"/>.</exception>
    public void RegisterExtension(IFeaturesStorageOptionsExtension extension)
    {
        Argument.IsNotNull(extension);

        Extensions.Add(extension);
    }
}
