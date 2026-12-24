// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs.SshNet;
using Headless.Checks;
using Headless.Hosting;
using Headless.Serializer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Blobs;

/// <summary>Extension methods to register the SFTP/SSH blob storage provider.</summary>
[PublicAPI]
public static class SetupSsh
{
    extension(HeadlessBlobsSetupBuilder setup)
    {
        /// <summary>
        /// Uses SSH/SFTP as the default (unkeyed) <see cref="IBlobStorage"/>, binding
        /// <see cref="SshBlobStorageOptions"/> from the <see cref="SshBlobStorageOptions.SectionPath"/>
        /// (<c>Headless:Blobs:SshNet</c>) configuration section.
        /// </summary>
        public HeadlessBlobsSetupBuilder UseSsh()
        {
            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(
                    SshBlobStorageOptions.SectionPath
                );
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses SSH/SFTP as the default (unkeyed) <see cref="IBlobStorage"/>.</summary>
        public HeadlessBlobsSetupBuilder UseSsh(Action<SshBlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses SSH/SFTP as the default (unkeyed) <see cref="IBlobStorage"/> with service provider-aware configuration.</summary>
        public HeadlessBlobsSetupBuilder UseSsh(Action<SshBlobStorageOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(setupAction);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }

        /// <summary>Uses SSH/SFTP as the default (unkeyed) <see cref="IBlobStorage"/>, binding options from configuration.</summary>
        public HeadlessBlobsSetupBuilder UseSsh(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterDefaultProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(configuration);
                _AddBlobsDefaultCore(services);
            });

            return setup;
        }
    }

    private static IServiceCollection _AddBlobsDefaultCore(IServiceCollection services)
    {
        _AddSshSharedServices(services);

        var normalizer = new CrossOsNamingNormalizer();
        services.AddSingleton(new BlobNamingNormalizerRegistration(normalizer));

        // Pool is registered as a DI singleton so the container owns its disposal. Built via a factory so a
        // missing ILogger (host without AddLogging) falls back to NullLogger instead of failing activation.
        services.AddSingleton(serviceProvider => new SftpClientPool(
            serviceProvider.GetRequiredService<IOptions<SshBlobStorageOptions>>(),
            serviceProvider.GetService<ILogger<SftpClientPool>>() ?? NullLogger<SftpClientPool>.Instance
        ));

        services.AddSingleton<IBlobStorage>(serviceProvider => new SshBlobStorage(
            serviceProvider.GetRequiredService<SftpClientPool>(),
            normalizer,
            serviceProvider.GetRequiredService<IJsonSerializer>(),
            serviceProvider.GetRequiredService<IOptionsMonitor<SshBlobStorageOptions>>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILogger<SshBlobStorage>>() ?? NullLogger<SshBlobStorage>.Instance
        )
        {
            StorageJsonOptions = StorageJson.ForHost(serviceProvider),
        });

        // Container lifecycle is a separately-resolved capability (not a cast from IBlobStorage), so the SSH
        // provider registers a dedicated manager that shares the DI-owned pool with the storage.
        services.AddSingleton<IBlobContainerManager>(serviceProvider => new SshBlobContainerManager(
            serviceProvider.GetRequiredService<SftpClientPool>(),
            normalizer,
            serviceProvider.GetService<ILogger<SshBlobContainerManager>>()
                ?? NullLogger<SshBlobContainerManager>.Instance
        ));

        return services;
    }

    internal static IServiceCollection AddBlobsNamedCore(IServiceCollection services, string name)
    {
        _AddSshSharedServices(services);

        var normalizer = new CrossOsNamingNormalizer();
        services.AddKeyedSingleton(name, new BlobNamingNormalizerRegistration(normalizer));

        // Each named store gets its own pool bound to its named options. The pool is registered as a keyed
        // singleton so the DI container owns its lifecycle and calls Dispose when the provider is disposed.
        services.AddKeyedSingleton<SftpClientPool>(name, (serviceProvider, _) =>
        {
            var monitor = serviceProvider.GetRequiredService<IOptionsMonitor<SshBlobStorageOptions>>();
            var poolLogger = serviceProvider.GetService<ILogger<SftpClientPool>>()
                ?? NullLogger<SftpClientPool>.Instance;

            return new SftpClientPool(Options.Create(monitor.Get(name)), poolLogger);
        });

        services.AddKeyedSingleton<IBlobStorage>(name, (serviceProvider, _) =>
        {
            var pool = serviceProvider.GetRequiredKeyedService<SftpClientPool>(name);
            var monitor = serviceProvider.GetRequiredService<IOptionsMonitor<SshBlobStorageOptions>>();
            // Wrap the named snapshot so the engine's .CurrentValue calls see this instance's options.
            var namedMonitor = new OptionsMonitorWrapper<SshBlobStorageOptions>(monitor.Get(name));

            return new SshBlobStorage(
                pool,
                normalizer,
                serviceProvider.GetRequiredService<IJsonSerializer>(),
                namedMonitor,
                serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
                serviceProvider.GetService<ILogger<SshBlobStorage>>() ?? NullLogger<SshBlobStorage>.Instance
            )
            {
                StorageJsonOptions = StorageJson.ForHost(serviceProvider),
            };
        });

        // Keyed container-management capability for this named instance, sharing the keyed pool (per-instance
        // isolation). This is a separate registration, not a cast from the keyed storage.
        services.AddKeyedSingleton<IBlobContainerManager>(name, (serviceProvider, _) =>
            new SshBlobContainerManager(
                serviceProvider.GetRequiredKeyedService<SftpClientPool>(name),
                normalizer,
                serviceProvider.GetService<ILogger<SshBlobContainerManager>>()
                    ?? NullLogger<SshBlobContainerManager>.Instance
            )
        );

        return services;
    }

    private static IServiceCollection _AddSshSharedServices(IServiceCollection services)
    {
        // Sidecar metadata is serialized through the buffer-first JSON serializer. Register a default if the host
        // has not already supplied one (mirrors the Redis blob provider).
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

/// <summary>Extension methods to register the SFTP/SSH blob storage provider as a named store.</summary>
[PublicAPI]
public static class SetupSshNamed
{
    extension(HeadlessBlobInstanceBuilder instance)
    {
        /// <summary>
        /// Uses SSH/SFTP for this named instance, binding <see cref="SshBlobStorageOptions"/> from the
        /// <c>Headless:Blobs:SshNet:{name}</c> configuration section. Named instances read only their own sub-section
        /// and never inherit values from the default section.
        /// </summary>
        public HeadlessBlobInstanceBuilder UseSsh()
        {
            var name = instance.Name;
            var sectionPath = ConfigurationPath.Combine(SshBlobStorageOptions.SectionPath, name);

            instance.RegisterProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(sectionPath, name);
                SetupSsh.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses SSH/SFTP for this named instance, resolvable as a keyed <see cref="IBlobStorage"/> or through <see cref="IBlobStorageProvider"/>.</summary>
        public HeadlessBlobInstanceBuilder UseSsh(Action<SshBlobStorageOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(setupAction, name);
                SetupSsh.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses SSH/SFTP for this named instance with service provider-aware configuration.</summary>
        public HeadlessBlobInstanceBuilder UseSsh(Action<SshBlobStorageOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(setupAction, name);
                SetupSsh.AddBlobsNamedCore(services, name);
            });

            return instance;
        }

        /// <summary>Uses SSH/SFTP for this named instance, binding options from configuration.</summary>
        public HeadlessBlobInstanceBuilder UseSsh(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            var name = instance.Name;

            instance.RegisterProvider(services =>
            {
                services.Configure<SshBlobStorageOptions, SshBlobStorageOptionsValidator>(configuration, name);
                SetupSsh.AddBlobsNamedCore(services, name);
            });

            return instance;
        }
    }
}
