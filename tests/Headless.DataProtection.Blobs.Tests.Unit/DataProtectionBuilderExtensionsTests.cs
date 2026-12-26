// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml.Linq;
using Headless.Blobs;
using Headless.DataProtection;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class DataProtectionBuilderExtensionsTests : TestBase
{
    #region PersistKeysToBlobStorage(storage, loggerFactory) Tests

    [Theory]
    [InlineData("default")]
    [InlineData("explicit")]
    [InlineData("null")]
    public void should_configure_xml_repository_with_storage_and_optional_logger_factory(string loggerFactoryMode)
    {
        // given
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();
        var storage = Substitute.For<IBlobStorage>();

        // when
        switch (loggerFactoryMode)
        {
            case "default":
                builder.PersistKeysToBlobStorage(storage);
                break;
            case "explicit":
                builder.PersistKeysToBlobStorage(storage, Substitute.For<ILoggerFactory>());
                break;
            case "null":
                builder.PersistKeysToBlobStorage(storage, loggerFactory: null);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(loggerFactoryMode));
        }

        // then
        _ = _ResolveRepository(services);
    }

    [Fact]
    public void should_return_builder_for_chaining()
    {
        // given
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();

        // when
        var result = builder.PersistKeysToBlobStorage(Substitute.For<IBlobStorage>());

        // then
        result.Should().BeSameAs(builder);
    }

    [Fact]
    public void should_throw_at_config_time_when_storage_requires_provisioning_and_no_manager()
    {
        // given: an Azure/S3/file-system-shaped storage — a missing container is an error the repository can never fix
        // because the storage-only overload has no manager to ensure it.
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();
        var storage = _StorageRequiringProvisioning();

        // when
        var act = () => builder.PersistKeysToBlobStorage(storage);

        // then: fail at configuration time, not at the first key write, with the actionable fixes named.
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*data-protection key container*")
            .WithMessage("*IBlobContainerManager*")
            .WithMessage("*BlobContainerProvisioning.PreProvisioned*")
            .WithMessage("*Cloudflare R2*");
    }

    [Theory]
    [InlineData(true, BlobContainerProvisioning.PreProvisioned)]
    [InlineData(false, BlobContainerProvisioning.Managed)]
    public void should_configure_without_manager_when_provisioning_is_satisfied(
        bool requiresProvisioning,
        BlobContainerProvisioning provisioning
    )
    {
        // given: either pre-provisioned out-of-band (R2) or a lazy backend (Redis) that creates containers on write.
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();
        var storage = _StorageRequiringProvisioning(requiresProvisioning);

        // when
        if (provisioning == BlobContainerProvisioning.Managed)
        {
            builder.PersistKeysToBlobStorage(storage);
        }
        else
        {
            builder.PersistKeysToBlobStorage(storage, provisioning: provisioning);
        }

        // then
        _ = _ResolveRepository(services);
    }

    #endregion

    #region PersistKeysToBlobStorage(storage, containerManager) Tests

    [Fact]
    public async Task should_store_keys_without_creating_the_container()
    {
        // given
        var services = new ServiceCollection();
        var storage = Substitute.For<IBlobStorage>();
        var containerManager = Substitute.For<IBlobContainerManager>();

        // when
        services.AddDataProtection().PersistKeysToBlobStorage(storage, containerManager);

        // then: a running host never creates shared resources; the manager is kept for 'resources provision' and the
        // read-only checks, and a key write goes straight to the existing container.
        var repository = _ResolveRepository(services);
        repository.ContainerManager.Should().BeSameAs(containerManager);
        repository.StoreElement(new XElement("key"), "friendly");

        await containerManager.DidNotReceiveWithAnyArgs().EnsureContainerAsync(default!, AbortToken);
        await _AssertUploadedToAsync(storage, "DataProtection", "friendly.xml");
    }

    [Fact]
    public void should_not_require_acknowledgment_when_manager_is_supplied()
    {
        // given: a provisioning-requiring storage is fine without any acknowledgment when a manager covers the ensure.
        var services = new ServiceCollection();
        var storage = _StorageRequiringProvisioning();
        var containerManager = Substitute.For<IBlobContainerManager>();

        // when
        services.AddDataProtection().PersistKeysToBlobStorage(storage, containerManager);

        // then: configures without acknowledgment, with the manager wired for the provision step.
        _ResolveRepository(services).ContainerManager.Should().BeSameAs(containerManager);
    }

    #endregion

    #region Container name

    [Fact]
    public async Task should_store_keys_in_the_configured_container()
    {
        // given
        var services = new ServiceCollection();
        var storage = Substitute.For<IBlobStorage>();

        // when
        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(storage, Substitute.For<IBlobContainerManager>(), configure: options =>
                options.ContainerName = "orders-api-keys"
            );

        // then
        _ResolveRepository(services).StoreElement(new XElement("key"), "friendly");
        await _AssertUploadedToAsync(storage, "orders-api-keys", "friendly.xml");
    }

    [Fact]
    public async Task should_read_the_container_name_from_registered_options_on_the_di_overload()
    {
        // given: the name comes from the application's options, not the call
        var services = new ServiceCollection();
        var storage = Substitute.For<IBlobStorage>();
        services.AddSingleton(storage);
        services.AddSingleton(Substitute.For<IBlobContainerManager>());
        services.Configure<BlobStorageDataProtectionOptions>(options => options.ContainerName = "billing-keys");

        // when
        services.AddDataProtection().PersistKeysToBlobStorage();

        // then
        _ResolveRepository(services).StoreElement(new XElement("key"), "friendly");
        await _AssertUploadedToAsync(storage, "billing-keys", "friendly.xml");
    }

    [Fact]
    public void should_reject_an_empty_container_name()
    {
        // given
        var services = new ServiceCollection();
        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(
                Substitute.For<IBlobStorage>(),
                Substitute.For<IBlobContainerManager>(),
                configure: options => options.ContainerName = " "
            );

        // when / then
        _ResolvingRepository(services).Should().Throw<OptionsValidationException>();
    }

    #endregion

    #region PersistKeysToBlobStorage(storageFactory) Tests

    [Fact]
    public void should_resolve_storage_from_factory()
    {
        // given
        var services = new ServiceCollection();
        var storage = Substitute.For<IBlobStorage>();
        var factoryInvoked = false;

        // when
        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(_ =>
            {
                factoryInvoked = true;
                return storage;
            });

        // then
        _ = _ResolveRepository(services);
        factoryInvoked.Should().BeTrue();
    }

    [Fact]
    public void should_resolve_logger_factory_from_services()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        var storage = Substitute.For<IBlobStorage>();

        // when
        services.AddDataProtection().PersistKeysToBlobStorage(_ => storage);

        // then
        _ = _ResolveRepository(services);
    }

    [Fact]
    public void should_register_as_singleton()
    {
        // given
        var services = new ServiceCollection();
        var storage = Substitute.For<IBlobStorage>();
        var invokeCount = 0;

        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(_ =>
            {
                invokeCount++;
                return storage;
            });

        // when
        using var provider = services.BuildServiceProvider();
        var options1 = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        var options2 = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        // then - factory invoked once for singleton registration
        invokeCount.Should().Be(1);
        options1.XmlRepository.Should().BeSameAs(options2.XmlRepository);
    }

    #endregion

    #region PersistKeysToBlobStorage() and (serviceKey) DI Tests

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_resolve_storage_from_di(bool registerLogging)
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IBlobStorage>());

        if (registerLogging)
        {
            services.AddLogging();
        }

        // when
        services.AddDataProtection().PersistKeysToBlobStorage();

        // then
        _ = _ResolveRepository(services);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_resolve_keyed_storage_with_or_without_keyed_container_manager(bool registerManager)
    {
        // given: a keyed store with no matching keyed manager still configures (ensure becomes a no-op).
        const string key = "dpkeys";
        var services = new ServiceCollection();
        services.AddKeyedSingleton(key, Substitute.For<IBlobStorage>());

        if (registerManager)
        {
            services.AddKeyedSingleton(key, Substitute.For<IBlobContainerManager>());
        }

        // when
        services.AddDataProtection().PersistKeysToBlobStorage(key);

        // then
        _ = _ResolveRepository(services);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing-key")]
    public void should_throw_when_di_storage_not_registered(string? serviceKey)
    {
        // given
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();

        // when
        if (serviceKey is null)
        {
            builder.PersistKeysToBlobStorage();
        }
        else
        {
            builder.PersistKeysToBlobStorage(serviceKey);
        }

        // then
        _ResolvingRepository(services).Should().Throw<InvalidOperationException>();
    }

    #endregion

    #region PersistKeysToBlobStorage(storageFactory, containerManagerFactory) Tests

    [Fact]
    public void should_invoke_container_manager_factory_when_supplied()
    {
        // given
        var services = new ServiceCollection();
        var managerFactoryInvoked = false;

        // when
        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(
                _ => Substitute.For<IBlobStorage>(),
                _ =>
                {
                    managerFactoryInvoked = true;
                    return Substitute.For<IBlobContainerManager>();
                }
            );

        // then
        _ = _ResolveRepository(services);
        managerFactoryInvoked.Should().BeTrue();
    }

    [Fact]
    public void should_not_fall_back_to_unkeyed_manager_when_factory_returns_null()
    {
        // A supplied factory is authoritative: returning null must NOT silently resolve the unkeyed default manager
        // (which would ensure the wrong store's container). The unkeyed manager here must never be resolved.
        var services = new ServiceCollection();
        var unkeyedManager = Substitute.For<IBlobContainerManager>();
        services.AddSingleton(unkeyedManager);
        var factoryReturnedNull = false;

        // when
        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(
                _ => Substitute.For<IBlobStorage>(),
                _ =>
                {
                    factoryReturnedNull = true;
                    return null;
                }
            );

        // then
        _ = _ResolveRepository(services);
        factoryReturnedNull.Should().BeTrue();
        // The unkeyed manager was registered but must not have been touched, proving no silent fallback.
        unkeyedManager.ReceivedCalls().Should().BeEmpty();
    }

    #endregion

    #region Provisioning guardrail (DI paths)

    [Theory]
    [InlineData("factory")]
    [InlineData("keyed")]
    [InlineData("parameterless")]
    public void should_throw_at_first_resolution_when_di_path_has_no_manager_and_storage_requires_provisioning(
        string registrationPath
    )
    {
        // given: storage demands a provisioned container and no manager is available on the selected DI path.
        var services = _ConfigureDiPathWithoutManager(registrationPath, BlobContainerProvisioning.Managed);

        // when / then: misconfiguration surfaces at first options resolution, not at first key write.
        _ResolvingRepository(services)
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*BlobContainerProvisioning.PreProvisioned*");
    }

    [Theory]
    [InlineData("factory")]
    [InlineData("keyed")]
    [InlineData("parameterless")]
    public void should_resolve_when_di_path_pre_provisioned_is_acknowledged(string registrationPath)
    {
        // given
        var services = _ConfigureDiPathWithoutManager(registrationPath, BlobContainerProvisioning.PreProvisioned);

        // when / then
        _ = _ResolveRepository(services);
    }

    [Fact]
    public void should_still_use_manager_even_when_di_paths_pre_provisioned_is_acknowledged()
    {
        // PreProvisioned only suppresses the guardrail; a manager that IS resolvable must still be wired so
        // 'resources provision' can create the container and the checks can read its existence.
        var services = new ServiceCollection();
        var storage = _StorageRequiringProvisioning();
        var containerManager = Substitute.For<IBlobContainerManager>();
        services.AddSingleton(storage);
        services.AddSingleton(containerManager);

        services.AddDataProtection().PersistKeysToBlobStorage(provisioning: BlobContainerProvisioning.PreProvisioned);

        // when / then
        _ResolveRepository(services).ContainerManager.Should().BeSameAs(containerManager);
    }

    #endregion

    #region Resource provisioning

    [Fact]
    public async Task should_offer_the_key_ring_as_a_provisioned_resource_once_when_called_twice()
    {
        // given
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();
        var storage = Substitute.For<IBlobStorage>();
        var containerManager = Substitute.For<IBlobContainerManager>();

        // when: two composition helpers wire the same key ring.
        builder.PersistKeysToBlobStorage(storage, containerManager);
        builder.PersistKeysToBlobStorage(storage, containerManager);

        // then
        await using var provider = services.BuildServiceProvider();
        var sources = provider.GetServices<IResourceProvisionerSource>().ToList();
        sources.Should().ContainSingle(source => source is DataProtectionKeysProvisionerSource);
        var provisioners = await sources.Single().GetProvisionersAsync(AbortToken);
        provisioners
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<IResourceProvisioner>(p =>
                p.Kind == BlobStorageDataProtectionOptions.KeysResourceKind && p.Name == "DataProtection"
            );
    }

    [Fact]
    public async Task should_replace_prior_blob_storage_registration_when_called_twice()
    {
        // given: shared host setup registers unkeyed PersistKeysToBlobStorage(), and the app overrides it with a
        // keyed store without registering an unkeyed IBlobStorage at all.
        const string key = "dp-keys";
        var services = new ServiceCollection();
        var keyedStorage = Substitute.For<IBlobStorage>();
        var keyedManager = Substitute.For<IBlobContainerManager>();
        services.AddKeyedSingleton(key, keyedStorage);
        services.AddKeyedSingleton(key, keyedManager);

        // when
        services.AddDataProtection().PersistKeysToBlobStorage().PersistKeysToBlobStorage(serviceKey: key);

        // then: the superseded unkeyed registration never runs, and the overriding keyed store wins.
        var repository = _ResolveRepository(services);
        repository.ContainerManager.Should().BeSameAs(keyedManager);
        repository.StoreElement(new XElement("key"), "override-key");
        await _AssertUploadedToAsync(keyedStorage, "DataProtection", "override-key.xml");
    }

    [Fact]
    public async Task should_preserve_last_call_wins_ordering_when_re_registering_after_another_repository()
    {
        // given: an initial blob registration, overridden by another repository, then overridden again by blob storage.
        var services = new ServiceCollection();
        var firstFactoryCalled = false;
        var finalStorage = Substitute.For<IBlobStorage>();
        var finalManager = Substitute.For<IBlobContainerManager>();

        services
            .AddDataProtection()
            .PersistKeysToBlobStorage(_ =>
            {
                firstFactoryCalled = true;
                throw new InvalidOperationException("Superseded registration should not run.");
            });
        services.Configure<KeyManagementOptions>(options =>
            options.XmlRepository = Substitute.For<Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository>()
        );
        services.AddDataProtection().PersistKeysToBlobStorage(finalStorage, finalManager);

        // when / then
        var repository = _ResolveRepository(services);
        firstFactoryCalled.Should().BeFalse();
        repository.ContainerManager.Should().BeSameAs(finalManager);
        repository.StoreElement(new XElement("key"), "final-key");
        await _AssertUploadedToAsync(finalStorage, "DataProtection", "final-key.xml");
    }

    #endregion

    #region Overload resolution pins

    [Fact]
    public void bool_argument_binds_the_keyed_service_overload()
    {
        // Overload-resolution pin: a bool literal is a legitimate keyed-service key. It must bind to
        // (object serviceKey) — never to a provisioning acknowledgment — or a bool-keyed consumer silently
        // routes to the wrong (unkeyed) store. This is why the acknowledgment is an enum, not a bool.
        var services = new ServiceCollection();
        services.AddKeyedSingleton(true, Substitute.For<IBlobStorage>());

        // when
        services.AddDataProtection().PersistKeysToBlobStorage(true);

        // then: only the keyed registration exists, so successful resolution proves the keyed lookup ran under
        // key `true` (an unkeyed lookup would throw for the missing plain IBlobStorage).
        _ = _ResolveRepository(services);
    }

    [Fact]
    public void enum_argument_binds_the_provisioning_overload_not_the_keyed_one()
    {
        // Overload-resolution pin: an exact enum match must beat boxing to (object serviceKey). Only the unkeyed
        // storage is registered, so successful resolution proves the enum overload ran (the keyed overload would
        // throw looking up a store keyed by the enum value).
        var services = new ServiceCollection();
        services.AddSingleton(_StorageRequiringProvisioning());

        // when
        services.AddDataProtection().PersistKeysToBlobStorage(BlobContainerProvisioning.PreProvisioned);

        // then
        _ = _ResolveRepository(services);
    }

    #endregion

    #region Helper Methods

    private static IBlobStorage _StorageRequiringProvisioning(bool requiresProvisioning = true)
    {
        var storage = Substitute.For<IBlobStorage>();
        storage.RequiresContainerProvisioning.Returns(requiresProvisioning);

        return storage;
    }

    private static ServiceCollection _ConfigureDiPathWithoutManager(
        string registrationPath,
        BlobContainerProvisioning provisioning
    )
    {
        var services = new ServiceCollection();
        var storage = _StorageRequiringProvisioning();
        var builder = services.AddDataProtection();

        switch (registrationPath)
        {
            case "factory":
                if (provisioning == BlobContainerProvisioning.Managed)
                {
                    builder.PersistKeysToBlobStorage(_ => storage, _ => null);
                }
                else
                {
                    builder.PersistKeysToBlobStorage(_ => storage, _ => null, provisioning: provisioning);
                }

                break;
            case "keyed":
                const string key = "dpkeys";
                services.AddKeyedSingleton(key, storage);
                if (provisioning == BlobContainerProvisioning.Managed)
                {
                    builder.PersistKeysToBlobStorage(key);
                }
                else
                {
                    builder.PersistKeysToBlobStorage(key, provisioning: provisioning);
                }

                break;
            case "parameterless":
                services.AddSingleton(storage);
                if (provisioning == BlobContainerProvisioning.Managed)
                {
                    builder.PersistKeysToBlobStorage();
                }
                else
                {
                    builder.PersistKeysToBlobStorage(provisioning: provisioning);
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(registrationPath));
        }

        return services;
    }

    private static BlobStorageDataProtectionXmlRepository _ResolveRepository(ServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository;

        return repository.Should().BeOfType<BlobStorageDataProtectionXmlRepository>().Which;
    }

    private static Action _ResolvingRepository(ServiceCollection services)
    {
        return () =>
        {
            using var provider = services.BuildServiceProvider();
            _ = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        };
    }

    private static async Task _AssertUploadedToAsync(IBlobStorage storage, string container, string path)
    {
        await storage
            .Received(1)
            .UploadAsync(
                new BlobLocation(container, path),
                Arg.Any<Stream>(),
                contentType: null,
                metadata: null,
                Arg.Any<CancellationToken>()
            );
    }

    #endregion
}
