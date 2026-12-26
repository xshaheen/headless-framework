using Headless;
using Headless.Encryption;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Settings;
using Headless.Settings.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.TestSetup;

namespace Tests;

public sealed class SettingManagerTests(SettingsTestFixture fixture) : SettingsTestBase(fixture)
{
    private static readonly List<SettingDefinition> _Definitions = _CreateDefinitions();

    private static List<SettingDefinition> _CreateDefinitions()
    {
        var context = new SettingDefinitionContext(
            [with(StringComparer.Ordinal)],
            JsonConstants.DefaultStorageJsonOptions
        );

        context.Add(Setting.FromRuntimeName<string?>("Setting1"), "Value1", new() { DisplayName = "Display1" });
        context.Add(Setting.FromRuntimeName<string?>("Setting2"), "Value2", new() { Description = "Description2" });
        context.Add(Setting.FromRuntimeName<string?>("Setting3"), "Value3", new() { IsInherited = true });
        context.Add(
            Setting.FromRuntimeName<string?>("Setting4"),
            "Value4",
            new() { IsVisibleToClients = true, IsEncrypted = true }
        );
        context.Add(
            Setting.FromRuntimeName<string?>("Setting5"),
            "Value5",
            new() { IsInherited = true, IsEncrypted = true }
        );

        return [.. context.GetAll()];
    }

    [Fact]
    public async Task should_get_default_value()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        var settingValue = await settingManager.GetAsync(
            Setting.FromRuntimeName<string?>("Setting1"),
            cancellationToken: AbortToken
        );

        // then
        settingValue.Should().Be("Value1");
    }

    [Fact]
    public async Task should_get_all_default_values()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        var settingValues = await settingManager.GetAllAsync(
            SettingValueProviderNames.DefaultValue,
            cancellationToken: AbortToken
        );

        // then
        var expected = _Definitions.ConvertAll(x => new SettingValue(
            x.Name,
            x.DefaultValue,
            new SettingValueProvider(DefaultValueSettingValueProvider.ProviderName, Key: null)
        ));
        settingValues.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task should_throw_error_when_set_not_defined_setting()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var userId = Guid.NewGuid().ToString();
        const string settingName = "NotDefinedSetting";
        var settingsErrorsProvider = scope.ServiceProvider.GetRequiredService<ISettingErrorsDescriptor>();
        var error = settingsErrorsProvider.NotDefined(settingName);

        // when
        var act = () =>
            settingManager.SetForUserAndCommitAsync(Setting.FromRuntimeName<string?>(settingName), "NewValue", userId);

        // then
        var assertions = await act.Should().ThrowAsync<ConflictException>();
        var exception = assertions.Which;
        exception.Error.Should().Be(Error.Conflict(error));
    }

    [Fact]
    public async Task should_set_value_when_setting_exist()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var userId = Guid.NewGuid().ToString();
        const string settingName = "Setting1";

        // when
        await settingManager.SetForUserAndCommitAsync(
            Setting.FromRuntimeName<string?>(settingName),
            "NewValue",
            userId,
            cancellationToken: AbortToken
        );

        var settingValue = await settingManager.GetForUserAsync(
            Setting.FromRuntimeName<string?>(settingName),
            userId,
            cancellationToken: AbortToken
        );

        // then
        settingValue.Should().Be("NewValue");
    }

    [Fact]
    public async Task should_set_encrypted_value_when_setting_exist_and_get_it_decrypted()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var valueRepository = scope.ServiceProvider.GetRequiredService<ISettingValueRecordRepository>();
        var userId = Guid.NewGuid().ToString();
        const string settingName = "Setting4";

        // when
        await settingManager.SetForUserAndCommitAsync(
            Setting.FromRuntimeName<string?>(settingName),
            "NewValue",
            userId,
            cancellationToken: AbortToken
        );

        var settingValue = await settingManager.GetForUserAsync(
            Setting.FromRuntimeName<string?>(settingName),
            userId,
            cancellationToken: AbortToken
        );

        // then
        settingValue.Should().Be("NewValue");
        var dbRecord = await valueRepository.FindAsync(
            settingName,
            UserSettingValueProvider.ProviderName,
            userId,
            AbortToken
        );
        dbRecord.Should().NotBeNull();
        dbRecord.Name.Should().Be(settingName);
        dbRecord.Value.Should().NotBe("NewValue");
    }

    [Fact]
    public async Task should_read_a_user_setting_from_host_scope_through_the_users_tenant()
    {
        // given a host-scope manager that can tell which tenant the user belongs to, and that tenant's overrides
        await Fixture.ResetAsync();
        var userId = Guid.NewGuid().ToString();
        var tenantId = Guid.NewGuid().ToString();
        var resolver = Substitute.For<IUserTenantResolver>();
        resolver.GetTenantIdAsync(userId, Arg.Any<CancellationToken>()).Returns(tenantId);
        using var host = CreateHost(b =>
        {
            b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>();
            b.Services.AddSingleton<ICurrentTenant>(new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance));
            b.Services.AddSingleton(resolver);
        });
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        await settingManager.SetForTenantAndCommitAsync(
            Setting.FromRuntimeName<string?>("Setting3"),
            "TenantValue",
            tenantId,
            cancellationToken: AbortToken
        );
        await settingManager.SetForTenantAndCommitAsync(
            Setting.FromRuntimeName<string?>("Setting5"),
            "TenantSecret",
            tenantId,
            cancellationToken: AbortToken
        );

        // when
        var plain = await settingManager.GetForUserAsync(
            Setting.FromRuntimeName<string?>("Setting3"),
            userId,
            cancellationToken: AbortToken
        );
        var secret = await settingManager.GetForUserAsync(
            Setting.FromRuntimeName<string?>("Setting5"),
            userId,
            cancellationToken: AbortToken
        );
        var all = await settingManager.GetAllForUserAsync(userId, cancellationToken: AbortToken);

        // then the user sees the tenant's values, the encrypted one decrypted under the tenant's key
        plain.Should().Be("TenantValue");
        secret.Should().Be("TenantSecret");
        all.Single(x => string.Equals(x.Name, "Setting3", StringComparison.Ordinal))
            .Provider.Should()
            .Be(new SettingValueProvider(TenantSettingValueProvider.ProviderName, tenantId));
    }

    [Fact]
    public async Task should_encrypt_tenant_value_under_the_tenant_key_and_refuse_it_after_the_tenant_is_shredded()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var keyStore = scope.ServiceProvider.GetRequiredService<IDataKeyStore>();
        var keyManager = scope.ServiceProvider.GetRequiredService<IDataKeyManager>();
        var errorsDescriptor = scope.ServiceProvider.GetRequiredService<ISettingErrorsDescriptor>();
        var tenantId = Guid.NewGuid().ToString();
        const string settingName = "Setting4";

        await settingManager.SetForTenantAndCommitAsync(
            Setting.FromRuntimeName<string?>(settingName),
            "TenantSecret",
            tenantId,
            cancellationToken: AbortToken
        );

        // when
        var settingValue = await settingManager.GetForTenantAsync(
            Setting.FromRuntimeName<string?>(settingName),
            tenantId,
            cancellationToken: AbortToken
        );
        var tenantKeys = await keyStore.ListScopeAsync(tenantId, AbortToken);
        var hostKeys = await keyStore.ListScopeAsync(FieldContext.HostScope, AbortToken);

        await keyManager.ShredAsync(tenantId, AbortToken);
        var afterShred = () =>
            settingManager.GetForTenantAsync(
                Setting.FromRuntimeName<string?>(settingName),
                tenantId,
                cancellationToken: AbortToken
            );

        // then
        settingValue.Should().Be("TenantSecret");
        tenantKeys.Should().ContainSingle(k => k.Kind == DataKeyKind.Data);
        hostKeys.Should().BeEmpty();
        var assertions = await afterShred.Should().ThrowAsync<ConflictException>();
        assertions.Which.Error.Should().Be(Error.Conflict(errorsDescriptor.DecryptionFailed(settingName)));
    }

    [Fact]
    public async Task should_invalidate_cached_user_setting_end_to_end_when_repository_updates_record()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var valueRepository = scope.ServiceProvider.GetRequiredService<ISettingValueRecordRepository>();
        var userId = Guid.NewGuid().ToString();
        const string settingName = "Setting1";
        const string initialValue = "InitialValue";
        const string updatedValue = "UpdatedByRepository";

        await settingManager.SetForUserAndCommitAsync(
            Setting.FromRuntimeName<string?>(settingName),
            initialValue,
            userId,
            cancellationToken: AbortToken
        );

        (
            await settingManager.GetForUserAsync(
                Setting.FromRuntimeName<string?>(settingName),
                userId,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(initialValue);

        var record = await valueRepository.FindAsync(
            settingName,
            UserSettingValueProvider.ProviderName,
            userId,
            AbortToken
        );
        record.Should().NotBeNull();

        // when
        var updatedRecord = new Headless.Settings.SettingValueRecord(
            record!.Id,
            record.Name,
            updatedValue,
            record.ProviderName,
            record.ProviderKey
        );
        await valueRepository.UpdateAsync(updatedRecord, AbortToken);

        // then
        (
            await settingManager.GetForUserAsync(
                Setting.FromRuntimeName<string?>(settingName),
                userId,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(updatedValue);
    }

    [Fact]
    public async Task should_get_dynamic_settings()
    {
        // given: host1 with dynamic setting store enabled
        await Fixture.ResetAsync();
        using var host1 = _CreateDynamicEnabledHostBuilder<Host1SettingsDefinitionProvider>().Build();
        await using var scope1 = host1.Services.CreateAsyncScope();
        var settingManager1 = scope1.ServiceProvider.GetRequiredService<ISettingManager>();
        var dynamicStore1 = scope1.ServiceProvider.GetRequiredService<IDynamicSettingDefinitionStore>();
        const string host1Setting = "Setting1";
        const string host1SettingValue = "Value1";

        // given: host2 with dynamic setting store enabled
        using var host2 = _CreateDynamicEnabledHostBuilder<Host2SettingsDefinitionProvider>().Build();
        await using var scope2 = host2.Services.CreateAsyncScope();
        var settingManager2 = scope2.ServiceProvider.GetRequiredService<ISettingManager>();
        var dynamicStore2 = scope2.ServiceProvider.GetRequiredService<IDynamicSettingDefinitionStore>();
        const string host2Setting = "Setting2";
        const string host2SettingValue = "Value2";

        // given: host2 saved its local settings to dynamic store
        await dynamicStore2.SaveAsync(AbortToken);

        // when: get dynamic settings from host1
        var host1LocalSetting = await settingManager1.GetAsync(
            Setting.FromRuntimeName<string?>(host1Setting),
            cancellationToken: AbortToken
        );
        var host1DynamicSetting = await settingManager1.GetAsync(
            Setting.FromRuntimeName<string?>(host2Setting),
            cancellationToken: AbortToken
        );

        // then: dynamic settings should be returned
        host1LocalSetting.Should().Be(host1SettingValue);
        host1DynamicSetting.Should().Be(host2SettingValue);

        // given: host1 saved its local settings to dynamic store
        await dynamicStore1.SaveAsync(AbortToken);

        // when: get dynamic settings from host1
        var host2LocalSetting = await settingManager2.GetAsync(
            Setting.FromRuntimeName<string?>(host2Setting),
            cancellationToken: AbortToken
        );
        var host2DynamicSetting = await settingManager2.GetAsync(
            Setting.FromRuntimeName<string?>(host1Setting),
            cancellationToken: AbortToken
        );

        // then: dynamic settings should be returned
        host2LocalSetting.Should().Be(host2SettingValue);
        host2DynamicSetting.Should().Be(host1SettingValue);

        // when: change dynamic setting value in host1
        var userId = Guid.NewGuid().ToString();
        await settingManager1.SetForUserAndCommitAsync(
            Setting.FromRuntimeName<string?>(host1Setting),
            "NewValue1",
            userId,
            cancellationToken: AbortToken
        );

        // then: dynamic setting value should be changed

        (
            await settingManager1.GetForUserAsync(
                Setting.FromRuntimeName<string?>(host1Setting),
                userId,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be("NewValue1");
        (
            await settingManager2.GetForUserAsync(
                Setting.FromRuntimeName<string?>(host1Setting),
                userId,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be("NewValue1");

        // when: change dynamic setting value in host2
        await settingManager2.SetForUserAndCommitAsync(
            Setting.FromRuntimeName<string?>(host2Setting),
            "NewValue2",
            userId,
            cancellationToken: AbortToken
        );

        // then: dynamic setting value should be changed
        (
            await settingManager2.GetForUserAsync(
                Setting.FromRuntimeName<string?>(host2Setting),
                userId,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be("NewValue2");
        (
            await settingManager1.GetForUserAsync(
                Setting.FromRuntimeName<string?>(host2Setting),
                userId,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be("NewValue2");
    }

    private HostApplicationBuilder _CreateDynamicEnabledHostBuilder<T>()
        where T : class, ISettingDefinitionProvider
    {
        var builder = CreateHostBuilder();
        builder.Services.AddSettingDefinitionProvider<T>();
        builder.Services.Configure<SettingManagementOptions>(options => options.IsDynamicSettingStoreEnabled = true);

        return builder;
    }

    [UsedImplicitly]
    private sealed class Host1SettingsDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(Setting.FromRuntimeName<string?>("Setting1"), "Value1");
        }
    }

    [UsedImplicitly]
    private sealed class Host2SettingsDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(Setting.FromRuntimeName<string?>("Setting2"), "Value2");
        }
    }

    [UsedImplicitly]
    [Fact]
    public async Task should_read_a_versioned_group_with_stored_decrypted_and_inherited_values()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var tenantId = Guid.NewGuid().ToString();
        await settingManager.SetForTenantAndCommitAsync(
            Setting.FromRuntimeName<string?>("Setting1"),
            "Stored",
            tenantId,
            cancellationToken: AbortToken
        );
        await settingManager.SetForTenantAndCommitAsync(
            Setting.FromRuntimeName<string?>("Setting4"),
            "Secret",
            tenantId,
            cancellationToken: AbortToken
        );

        // when
        var group = await settingManager.GetVersionedAsync(
            [
                Setting.FromRuntimeName<string?>("Setting1"),
                Setting.FromRuntimeName<string?>("Setting3"),
                Setting.FromRuntimeName<string?>("Setting4"),
            ],
            TenantSettingValueProvider.ProviderName,
            tenantId,
            fallback: true,
            cancellationToken: AbortToken
        );
        var scopeOnly = await settingManager.GetVersionedAsync(
            [
                Setting.FromRuntimeName<string?>("Setting1"),
                Setting.FromRuntimeName<string?>("Setting3"),
                Setting.FromRuntimeName<string?>("Setting4"),
            ],
            TenantSettingValueProvider.ProviderName,
            tenantId,
            cancellationToken: AbortToken
        );

        // then the stored values come back decrypted, and the inherited one shows what the tenant inherits
        var tenant = new SettingValueProvider(TenantSettingValueProvider.ProviderName, tenantId);
        group
            .Values.Should()
            .BeEquivalentTo([
                new SettingValue("Setting1", "Stored", tenant),
                new SettingValue(
                    "Setting3",
                    "Value3",
                    new SettingValueProvider(DefaultValueSettingValueProvider.ProviderName, Key: null)
                ),
                new SettingValue("Setting4", "Secret", tenant),
            ]);
        group.Version.Should().NotBeNullOrWhiteSpace();

        // and by default the read stays in the tenant's scope, so an edit form never saves back an inherited value
        scopeOnly.Values.Should().ContainSingle(x => x.Name == "Setting3").Which.Value.Should().BeNull();
        scopeOnly.Version.Should().Be(group.Version);
    }

    [Fact]
    public async Task should_refuse_a_versioned_save_with_version_mismatch_after_another_save()
    {
        // given two admins read the same tenant group; the first saves
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddSettingDefinitionProvider<SettingsDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var settingManager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var errorsDescriptor = scope.ServiceProvider.GetRequiredService<ISettingErrorsDescriptor>();
        var tenantId = Guid.NewGuid().ToString();
        Setting[] names = [Setting.FromRuntimeName<string?>("Setting1"), Setting.FromRuntimeName<string?>("Setting2")];
        var read = await settingManager.GetVersionedAsync(
            names,
            TenantSettingValueProvider.ProviderName,
            tenantId,
            cancellationToken: AbortToken
        );
        await settingManager.SetVersionedAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Setting1"] = "First", ["Setting2"] = null },
            TenantSettingValueProvider.ProviderName,
            tenantId,
            read.Version,
            cancellationToken: AbortToken
        );

        // when the second saves from the version it read
        var act = () =>
            settingManager.SetVersionedAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Setting1"] = "Second",
                    ["Setting2"] = "Second",
                },
                TenantSettingValueProvider.ProviderName,
                tenantId,
                read.Version,
                cancellationToken: AbortToken
            );

        // then
        var exception = (await act.Should().ThrowExactlyAsync<VersionMismatchException>()).Which;
        exception
            .Error.Should()
            .Be(Error.Conflict(errorsDescriptor.VersionMismatch(TenantSettingValueProvider.ProviderName)));
        var current = await settingManager.GetVersionedAsync(
            names,
            TenantSettingValueProvider.ProviderName,
            tenantId,
            fallback: false,
            cancellationToken: AbortToken
        );
        current
            .Values.Single(x => string.Equals(x.Name, "Setting1", StringComparison.Ordinal))
            .Value.Should()
            .Be("First");
        current.Values.Single(x => string.Equals(x.Name, "Setting2", StringComparison.Ordinal)).Value.Should().BeNull();
        current.Version.Should().NotBe(read.Version);
    }

    private sealed class SettingsDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            foreach (var settingDefinition in _Definitions)
            {
                context.Add(settingDefinition);
            }
        }
    }
}
