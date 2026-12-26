// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.MultiTenancy;

/// <summary>
/// Fluent builder passed to the <c>HeadlessTenancyBuilder.Catalog(...)</c> configuration delegate; used
/// to configure <see cref="TenantCatalogOptions"/> and register exactly one storage provider extension.
/// </summary>
[PublicAPI]
public sealed class HeadlessTenancyCatalogSetupBuilder
{
    internal HeadlessTenancyCatalogSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<ITenantCatalogStorageOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Binds <see cref="TenantCatalogOptions"/> from the canonical <see cref="TenantCatalogOptions.SectionPath"/>
    /// (<c>Headless:MultiTenancy:Catalog</c>) configuration section.
    /// </summary>
    /// <returns>The same builder instance to allow chaining.</returns>
    public HeadlessTenancyCatalogSetupBuilder ConfigureOptions()
    {
        Services.AddOptions<TenantCatalogOptions>().BindSection(TenantCatalogOptions.SectionPath);

        return this;
    }

    /// <summary>Binds <see cref="TenantCatalogOptions"/> from <paramref name="configuration"/>.</summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessTenancyCatalogSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<TenantCatalogOptions>(configuration);

        return this;
    }

    /// <summary>Applies a configuration delegate to the shared <see cref="TenantCatalogOptions"/>.</summary>
    /// <param name="configure">The delegate that mutates <see cref="TenantCatalogOptions"/>.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessTenancyCatalogSetupBuilder ConfigureOptions(Action<TenantCatalogOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Applies a configuration delegate with access to the resolved <see cref="IServiceProvider"/> to the shared
    /// <see cref="TenantCatalogOptions"/>.
    /// </summary>
    /// <param name="configure">The delegate that mutates <see cref="TenantCatalogOptions"/> using resolved services.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessTenancyCatalogSetupBuilder ConfigureOptions(Action<TenantCatalogOptions, IServiceProvider> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Registers a storage provider extension that contributes its own services during the build phase.</summary>
    /// <param name="extension">The extension to register.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension"/> is <see langword="null"/>.</exception>
    public void RegisterExtension(ITenantCatalogStorageOptionsExtension extension)
    {
        Argument.IsNotNull(extension);

        Extensions.Add(extension);
    }
}
