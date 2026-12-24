// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs.FileSystem;
using Headless.Checks;
using Headless.Serializer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Blobs;

/// <summary>Extension methods to register the file-system blob storage provider.</summary>
[PublicAPI]
public static class SetupFileSystemBlob
{
    extension(HeadlessBlobsSetupBuilder setup)
    {
        /// <summary>
        /// Uses the file system as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="FileSystemBlobStorageOptions"/> from the <see cref="FileSystemBlobStorageOptions.SectionPath"/>
        /// (<c>Headless:Blobs:FileSystem</c>) configuration section.
        /// </summary>
        public HeadlessBlobsSetupBuilder UseFileSystem()
        {
            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(
                    FileSystemBlobStorageOptions.SectionPath
                );
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses the file system as the default (unkeyed) <see cref="IBlobStorage"/>.</summary>
        public HeadlessBlobsSetupBuilder UseFileSystem(Action<FileSystemBlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses the file system as the default (unkeyed) <see cref="IBlobStorage"/> with service provider-aware configuration.</summary>
        public HeadlessBlobsSetupBuilder UseFileSystem(
            Action<FileSystemBlobStorageOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses the file system as the default (unkeyed) <see cref="IBlobStorage"/>, binding options from configuration.</summary>
        public HeadlessBlobsSetupBuilder UseFileSystem(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(configuration);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }
    }

    private static IServiceCollection _AddBlobsDefaultCore(IServiceCollection services)
    {
        _AddBlobsCoreShared(services);

        var normalizer = new CrossOsNamingNormalizer();
        services.AddSingleton(new BlobNamingNormalizerRegistration(normalizer));

        services.AddSingleton<IBlobStorage>(serviceProvider => new FileSystemBlobStorage(
            serviceProvider.GetRequiredService<IOptions<FileSystemBlobStorageOptions>>(),
            serviceProvider.GetRequiredService<IJsonSerializer>(),
            normalizer,
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILogger<FileSystemBlobStorage>>()
        )
        {
            StorageJsonOptions = StorageJson.ForHost(serviceProvider),
        });

        // Container lifecycle is a separately-resolved capability (not a cast from IBlobStorage), registered with
        // its own per-store options + normalizer to mirror the storage's isolation.
        services.AddSingleton<IBlobContainerManager>(serviceProvider => new FileSystemBlobContainerManager(
            serviceProvider.GetRequiredService<IOptions<FileSystemBlobStorageOptions>>(),
            normalizer
        ));

        return services;
    }

    internal static IServiceCollection AddBlobsNamedCore(IServiceCollection services, string name)
    {
        _AddBlobsCoreShared(services);

        var normalizer = new CrossOsNamingNormalizer();
        services.AddKeyedSingleton(name, new BlobNamingNormalizerRegistration(normalizer));

        services.AddKeyedSingleton<IBlobStorage>(name, (serviceProvider, _) =>
            new FileSystemBlobStorage(
                Options.Create(
                    serviceProvider.GetRequiredService<IOptionsMonitor<FileSystemBlobStorageOptions>>().Get(name)
                ),
                serviceProvider.GetRequiredService<IJsonSerializer>(),
                normalizer,
                serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
                serviceProvider.GetService<ILogger<FileSystemBlobStorage>>()
            )
            {
                StorageJsonOptions = StorageJson.ForHost(serviceProvider),
            }
        );

        // Keyed container-management capability for this named instance (separate registration, not a cast).
        services.AddKeyedSingleton<IBlobContainerManager>(name, (serviceProvider, _) =>
            new FileSystemBlobContainerManager(
                Options.Create(
                    serviceProvider.GetRequiredService<IOptionsMonitor<FileSystemBlobStorageOptions>>().Get(name)
                ),
                normalizer
            )
        );

        return services;
    }

    private static IServiceCollection _AddBlobsCoreShared(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IJsonOptionsProvider>(sp => new DefaultJsonOptionsProvider(
            sp.GetService<EnumNaming>()
        ));
        services.TryAddSingleton<IJsonSerializer>(serviceProvider => new SystemJsonSerializer(
            serviceProvider.GetRequiredService<IJsonOptionsProvider>()
        ));

        return services;
    }
}

/// <summary>Extension methods to register the file-system blob storage provider as a named store.</summary>
[PublicAPI]
public static class SetupFileSystemBlobNamed
{
    extension(HeadlessBlobInstanceBuilder instance)
    {
        /// <summary>
        /// Uses the file system for this named instance, binding <see cref="FileSystemBlobStorageOptions"/> from the
        /// <c>Headless:Blobs:FileSystem:{name}</c> configuration section. Named instances read only their own
        /// sub-section and never inherit values from the default section.
        /// </summary>
        public HeadlessBlobInstanceBuilder UseFileSystem()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(FileSystemBlobStorageOptions.SectionPath, name);

            instance.RegisterProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(
                    sectionPath,
                    name
                );
                SetupFileSystemBlob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses the file system for this named instance, resolvable as a keyed <see cref="IBlobStorage"/> or through <see cref="IBlobStorageProvider"/>.</summary>
        public HeadlessBlobInstanceBuilder UseFileSystem(Action<FileSystemBlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(
                    setupAction,
                    name
                );
                SetupFileSystemBlob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses the file system for this named instance with service provider-aware configuration.</summary>
        public HeadlessBlobInstanceBuilder UseFileSystem(
            Action<FileSystemBlobStorageOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(
                    setupAction,
                    name
                );
                SetupFileSystemBlob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses the file system for this named instance, binding options from configuration.</summary>
        public HeadlessBlobInstanceBuilder UseFileSystem(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<FileSystemBlobStorageOptions, FileSystemBlobStorageOptionsValidator>(
                    configuration,
                    name
                );
                SetupFileSystemBlob.AddBlobsNamedCore(services, name);
            });

            return instance;
        }
    }
}
