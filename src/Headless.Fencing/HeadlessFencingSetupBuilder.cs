// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Fencing;

/// <summary>
/// Configures fenced leases during <c>AddHeadlessFencing(setup =&gt; …)</c>: the lease-duration bounds, the storage
/// schema, and exactly one provider chosen through a <c>Use…</c> call such as <c>UseInMemory</c>,
/// <c>UsePostgreSql</c>, or <c>UseSqlServer</c>.
/// </summary>
[PublicAPI]
public sealed class HeadlessFencingSetupBuilder
{
    internal HeadlessFencingSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<IFencingProviderOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Binds <see cref="FencingOptions" /> from the canonical <see cref="FencingOptions.SectionPath" />
    /// (<c>Headless:Fencing</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessFencingSetupBuilder ConfigureOptions()
    {
        Services.AddOptions<FencingOptions>().BindSection(FencingOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="FencingOptions" /> from <paramref name="configuration" />.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
    public HeadlessFencingSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<FencingOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="FencingOptions" />. Repeated calls run in call order against the same instance, so a
    /// later call overrides an earlier one.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessFencingSetupBuilder ConfigureOptions(Action<FencingOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Configures <see cref="FencingOptions" /> with a delegate that can resolve services.</summary>
    /// <param name="configure">Delegate that mutates the options using the service provider.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessFencingSetupBuilder ConfigureOptions(Action<FencingOptions, IServiceProvider> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Configures <see cref="FencingStorageOptions" />, the schema the lease table lives in.</summary>
    /// <param name="configure">Delegate that mutates the storage options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    public HeadlessFencingSetupBuilder ConfigureStorage(Action<FencingStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        // No validator here: the selected provider attaches the one that knows its dialect, so the same schema
        // string is checked against PostgreSQL or SQL Server identifier rules, never both.
        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds <see cref="FencingStorageOptions" /> from the canonical <see cref="FencingStorageOptions.SectionPath" />
    /// (<c>Headless:Fencing:Storage</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessFencingSetupBuilder ConfigureStorage()
    {
        Services.AddOptions<FencingStorageOptions>().BindSection(FencingStorageOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Binds <see cref="FencingStorageOptions" /> from <paramref name="configuration" />; pass the
    /// <c>Headless:Fencing:Storage</c> section to bind <c>Headless:Fencing:Storage:Schema</c>.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
    public HeadlessFencingSetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<FencingStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Registers a provider extension whose services are added when setup completes. Called by provider packages'
    /// <c>Use…</c> members rather than by application code.
    /// </summary>
    /// <param name="extension">The provider extension.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension" /> is <see langword="null" />.</exception>
    public void RegisterExtension(IFencingProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        Extensions.Add(extension);
    }
}
