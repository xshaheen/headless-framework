// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Settings;

/// <summary>Fluent builder passed to the <c>AddHeadlessSettings</c> configuration delegate; used to configure storage, management options, and storage provider extensions.</summary>
[PublicAPI]
public sealed class HeadlessSettingsSetupBuilder
{
    internal HeadlessSettingsSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<ISettingsStorageOptionsExtension> Extensions { get; } = [];

    /// <summary>
    /// Binds the shared <see cref="SettingsStorageOptions"/> from the canonical
    /// <see cref="SettingsStorageOptions.SectionPath"/> (<c>Headless:Settings:Storage</c>) configuration section.
    /// </summary>
    /// <returns>The same builder instance to allow chaining.</returns>
    public HeadlessSettingsSetupBuilder ConfigureStorage()
    {
        Services.AddOptions<SettingsStorageOptions>().BindSection(SettingsStorageOptions.SectionPath);

        return this;
    }

    /// <summary>Applies a configuration delegate to the shared <see cref="SettingsStorageOptions"/>.</summary>
    /// <param name="configure">The delegate that mutates <see cref="SettingsStorageOptions"/>.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessSettingsSetupBuilder ConfigureStorage(Action<SettingsStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds the shared <see cref="SettingsStorageOptions"/> from <paramref name="configuration"/>; pass the
    /// <c>Headless:Settings:Storage</c> section. Repeated calls compose in call order with the delegate overload.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessSettingsSetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<SettingsStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Binds <see cref="SettingManagementOptions"/> from the canonical
    /// <see cref="SettingManagementOptions.SectionPath"/> (<c>Headless:Settings</c>) configuration section.
    /// </summary>
    /// <returns>The same builder instance to allow chaining.</returns>
    public HeadlessSettingsSetupBuilder ConfigureManagement()
    {
        Services.AddOptions<SettingManagementOptions>().BindSection(SettingManagementOptions.SectionPath);

        return this;
    }

    /// <summary>Binds <see cref="SettingManagementOptions"/> from <paramref name="configuration"/>.</summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessSettingsSetupBuilder ConfigureManagement(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<SettingManagementOptions>(configuration);

        return this;
    }

    /// <summary>Applies a configuration delegate to the registered <see cref="SettingManagementOptions"/>.</summary>
    /// <param name="configure">The delegate that mutates <see cref="SettingManagementOptions"/>.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessSettingsSetupBuilder ConfigureManagement(Action<SettingManagementOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Applies a configuration delegate that receives the <see cref="IServiceProvider"/> to the registered <see cref="SettingManagementOptions"/>.</summary>
    /// <param name="configure">The delegate that mutates <see cref="SettingManagementOptions"/> using the service provider.</param>
    /// <returns>The same builder instance to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessSettingsSetupBuilder ConfigureManagement(
        Action<SettingManagementOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>Registers a storage provider extension that contributes its own services during the build phase.</summary>
    /// <param name="extension">The extension to register.</param>
    /// <exception cref="ArgumentNullException"><paramref name="extension"/> is <see langword="null"/>.</exception>
    public void RegisterExtension(ISettingsStorageOptionsExtension extension)
    {
        Argument.IsNotNull(extension);

        Extensions.Add(extension);
    }
}
