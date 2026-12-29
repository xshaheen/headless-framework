// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Permissions;

/// <summary>
/// Fluent builder passed to the <c>configure</c> callback of
/// <see cref="SetupPermissions.AddHeadlessPermissions"/>. Use it to choose a storage provider
/// (<c>UsePostgreSql</c>, <c>UseSqlServer</c>, or <c>UseSqlite</c>) and to tune storage
/// and management options.
/// </summary>
public sealed class HeadlessPermissionsSetupBuilder
{
    internal HeadlessPermissionsSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal IList<IPermissionsStorageOptionsExtension> Extensions { get; } = [];

    internal bool RegisterPermissionNamePolicies { get; private set; } = true;

    /// <summary>
    /// Skips registering <see cref="PermissionPolicyProvider"/>, so a defined permission name no
    /// longer resolves as an authorization policy by itself; the host's own or ASP.NET Core's default
    /// <see cref="Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider"/> stays in place. Use it on hosts
    /// that own policy resolution or want every policy registered explicitly.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    public HeadlessPermissionsSetupBuilder DisablePermissionNamePolicies()
    {
        RegisterPermissionNamePolicies = false;

        return this;
    }

    /// <summary>
    /// Binds the shared <see cref="PermissionsStorageOptions"/> from the canonical
    /// <see cref="PermissionsStorageOptions.SectionPath"/> (<c>Headless:Permissions:Storage</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessPermissionsSetupBuilder ConfigureStorage()
    {
        Services.AddOptions<PermissionsStorageOptions>().BindSection(PermissionsStorageOptions.SectionPath);

        return this;
    }

    /// <summary>
    /// Configures shared storage options (schema name, table names).
    /// Calls are applied in order and composed with provider-specific defaults.
    /// </summary>
    public HeadlessPermissionsSetupBuilder ConfigureStorage(Action<PermissionsStorageOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Binds the shared <see cref="PermissionsStorageOptions"/> from <paramref name="configuration"/>; pass the
    /// <c>Headless:Permissions:Storage</c> section. Repeated calls compose in call order with the delegate overload.
    /// </summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessPermissionsSetupBuilder ConfigureStorage(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<PermissionsStorageOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Binds <see cref="PermissionManagementOptions"/> from the canonical
    /// <see cref="PermissionManagementOptions.SectionPath"/> (<c>Headless:Permissions</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessPermissionsSetupBuilder ConfigureOptions()
    {
        Services.AddOptions<PermissionManagementOptions>().BindSection(PermissionManagementOptions.SectionPath);

        return this;
    }

    /// <summary>Binds <see cref="PermissionManagementOptions"/> from <paramref name="configuration"/>.</summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessPermissionsSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);

        Services.BindOptions<PermissionManagementOptions>(configuration);

        return this;
    }

    /// <summary>
    /// Configures <see cref="PermissionManagementOptions"/> via the DI pipeline (validated on startup).
    /// Composes with any <c>services.Configure&lt;PermissionManagementOptions&gt;(...)</c> calls made before or
    /// after, regardless of order.
    /// </summary>
    public HeadlessPermissionsSetupBuilder ConfigureOptions(Action<PermissionManagementOptions> configure)
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Configures <see cref="PermissionManagementOptions"/> with access to the resolved
    /// <see cref="IServiceProvider"/>, for cases where option values come from other registered services.
    /// </summary>
    public HeadlessPermissionsSetupBuilder ConfigureOptions(
        Action<PermissionManagementOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(configure);

        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Registers a storage provider extension. Called by provider packages (e.g. <c>UsePostgreSql</c>,
    /// <c>UseSqlServer</c>, or <c>UseSqlite</c>); do not call directly in application code.
    /// </summary>
    public void RegisterExtension(IPermissionsStorageOptionsExtension extension)
    {
        Argument.IsNotNull(extension);

        Extensions.Add(extension);
    }
}
