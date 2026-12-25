// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using tusdotnet.Interfaces;

namespace Headless.Tus;

/// <summary>Extension methods to select the file-system TUS store.</summary>
[PublicAPI]
public static class SetupTusFileSystem
{
    /// <summary>
    /// The <see cref="IResourceProvisioner.Kind" /> of the store's root folder, which <c>resources provision -k</c>
    /// selects.
    /// </summary>
    public const string DirectoryResourceKind = "TusDirectory";

    extension(HeadlessTusSetupBuilder setup)
    {
        /// <summary>
        /// Uses <see cref="TusFileSystemStore"/> as the host's tus store, binding
        /// <see cref="TusFileSystemStoreOptions"/> from the
        /// <see cref="TusFileSystemStoreOptions.SectionPath"/> (<c>Headless:Tus:FileSystem</c>) configuration
        /// section and validating it at startup.
        /// </summary>
        /// <returns>The builder for chaining.</returns>
        /// <remarks><inheritdoc cref="UseFileSystem(HeadlessTusSetupBuilder, IConfiguration)" path="/remarks"/></remarks>
        public HeadlessTusSetupBuilder UseFileSystem()
        {
            setup.RegisterStore<TusFileSystemStore>(static services =>
            {
                services.Configure<TusFileSystemStoreOptions, TusFileSystemStoreOptionsValidator>(
                    TusFileSystemStoreOptions.SectionPath
                );
                _AddStoreCore(services);
            });

            return setup;
        }

        /// <summary>
        /// Uses <see cref="TusFileSystemStore"/> as the host's tus store, with options bound from
        /// <paramref name="configuration"/> and validated at startup.
        /// </summary>
        /// <param name="configuration">
        /// The configuration section to bind <see cref="TusFileSystemStoreOptions"/> from.
        /// </param>
        /// <returns>The builder for chaining.</returns>
        /// <remarks>
        /// The root folder is registered as a provisioned resource of kind <c>TusDirectory</c>: a deploy step creates
        /// it with <c>resources provision</c>, and a starting host holds readiness until it exists and is writable.
        /// An <c>ITusFileIdProvider</c> or <c>ITusFileLockProvider</c> the application registers is honored. It
        /// also adds <c>IHttpContextAccessor</c>, which carries a creating request's free-space reservation to the
        /// store and tells it about an <c>Upload-Checksum</c> trailer.
        /// </remarks>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseFileSystem(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterStore<TusFileSystemStore>(services =>
            {
                services.Configure<TusFileSystemStoreOptions, TusFileSystemStoreOptionsValidator>(configuration);
                _AddStoreCore(services);
            });

            return setup;
        }

        /// <inheritdoc cref="UseFileSystem(HeadlessTusSetupBuilder, IConfiguration)"/>
        /// <param name="setupAction">Delegate configuring <see cref="TusFileSystemStoreOptions"/>.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseFileSystem(Action<TusFileSystemStoreOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterStore<TusFileSystemStore>(services =>
            {
                services.Configure<TusFileSystemStoreOptions, TusFileSystemStoreOptionsValidator>(setupAction);
                _AddStoreCore(services);
            });

            return setup;
        }

        /// <inheritdoc cref="UseFileSystem(HeadlessTusSetupBuilder, IConfiguration)"/>
        /// <param name="setupAction">
        /// Delegate configuring <see cref="TusFileSystemStoreOptions"/> with access to the service provider.
        /// </param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessTusSetupBuilder UseFileSystem(Action<TusFileSystemStoreOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterStore<TusFileSystemStore>(services =>
            {
                services.Configure<TusFileSystemStoreOptions, TusFileSystemStoreOptionsValidator>(setupAction);
                _AddStoreCore(services);
            });

            return setup;
        }
    }

    private static void _AddStoreCore(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();

        services.AddSingleton(provider => new TusFileSystemStore(
            provider.GetRequiredService<IOptions<TusFileSystemStoreOptions>>().Value,
            // Registered by AddHeadlessTus: the store keeps each tenant's uploads in a folder of their own once the
            // application's tenancy setup scopes uploads by tenant.
            provider.GetRequiredService<TusTenantScope>(),
            provider.GetRequiredService<TusUploadLifetimeScope>(),
            provider.GetService<ITusFileIdProvider>(),
            // The lock the upload endpoints take, so the expired-uploads pass never deletes an upload being written.
            provider.GetService<ITusFileLockProvider>(),
            provider.GetService<ILoggerFactory>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IHttpContextAccessor>(),
            availableFreeSpace: null
        ));

        services.AddResourceProvisioner(static provider => new TusFileSystemProvisioner(
            provider.GetRequiredService<IOptions<TusFileSystemStoreOptions>>().Value
        ));
    }
}
