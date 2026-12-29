// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.ValueProviders;

public sealed class TenantSettingValueProviderTests : TestBase
{
    private readonly ISettingValueStore _store = Substitute.For<ISettingValueStore>();
    private readonly ICurrentTenant _tenant = Substitute.For<ICurrentTenant>();
    private readonly TenantSettingValueProvider _sut;

    public TenantSettingValueProviderTests()
    {
        _sut = new TenantSettingValueProvider(_store, _tenant);
    }

    [Fact]
    public async Task should_read_from_store_with_tenant_key()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns("tenant-123");
        _store
            .GetOrDefaultAsync("tenant.setting", SettingValueProviderNames.Tenant, "tenant-123", AbortToken)
            .Returns("tenant-value");

        // when
        var result = await _sut.GetOrDefaultAsync(setting, cancellationToken: AbortToken);

        // then
        result.Should().Be("tenant-value");
    }

    [Fact]
    public async Task should_use_current_tenant_id()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns("current-tenant-id");

        // when
        await _sut.GetOrDefaultAsync(setting, providerKey: null, AbortToken);

        // then
        await _store
            .Received(1)
            .GetOrDefaultAsync("tenant.setting", SettingValueProviderNames.Tenant, "current-tenant-id", AbortToken);
    }

    [Fact]
    public async Task should_use_provided_key_over_current()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns("current-tenant-id");

        // when
        await _sut.GetOrDefaultAsync(setting, providerKey: "explicit-tenant-id", AbortToken);

        // then
        await _store
            .Received(1)
            .GetOrDefaultAsync("tenant.setting", SettingValueProviderNames.Tenant, "explicit-tenant-id", AbortToken);
    }

    [Fact]
    public async Task should_return_null_when_no_tenant()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns((string?)null);

        // when
        var result = await _sut.GetOrDefaultAsync(setting, cancellationToken: AbortToken);
        var all = await _sut.GetAllAsync([setting], cancellationToken: AbortToken);

        // then
        result.Should().BeNull();
        all.Should().ContainSingle().Which.Should().Be(new SettingValue(setting.Name, Value: null));
        await _store.DidNotReceiveWithAnyArgs().GetOrDefaultAsync(default!, default!, default, AbortToken);
        await _store.DidNotReceiveWithAnyArgs().GetAllAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_refuse_writes_clears_and_deletes_without_active_tenant()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns((string?)null);
        var unit = Substitute.For<Headless.UnitOfWork.IUnitOfWork>();

        Func<Task>[] calls =
        [
            () => _sut.SetAsync(setting, "v", providerKey: null, AbortToken),
            () => _sut.SetAllAsync([new(setting, "v")], providerKey: null, AbortToken),
            () => _sut.ClearAsync(setting, providerKey: null, AbortToken),
            async () => _ = await _sut.DeleteAllAsync(providerKey: null, AbortToken),
            () => _sut.SetAllEnlistedAsync(unit, [new(setting, "v")], providerKey: null, AbortToken),
            async () => _ = await _sut.DeleteAllEnlistedAsync(unit, providerKey: null, AbortToken),
            async () => _ = await _sut.SetAllVersionedAsync([new(setting, "v")], providerKey: null, "v1", AbortToken),
            async () =>
                _ = await _sut.SetAllVersionedEnlistedAsync(
                    unit,
                    [new(setting, "v")],
                    providerKey: null,
                    "v1",
                    AbortToken
                ),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<MissingTenantContextException>();
        }

        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_write_to_store_with_tenant_key()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns("tenant-456");

        // when
        await _sut.SetAsync(setting, "new-tenant-value", providerKey: null, AbortToken);

        // then
        await _store
            .Received(1)
            .SetAsync("tenant.setting", "new-tenant-value", SettingValueProviderNames.Tenant, "tenant-456", AbortToken);
    }

    [Fact]
    public async Task should_clear_from_store()
    {
        // given
        var setting = new SettingDefinition("tenant.setting");
        _tenant.Id.Returns("tenant-789");

        // when
        await _sut.ClearAsync(setting, providerKey: null, AbortToken);

        // then
        await _store
            .Received(1)
            .DeleteAsync("tenant.setting", SettingValueProviderNames.Tenant, "tenant-789", AbortToken);
    }

    [Fact]
    public void should_return_provider_name()
    {
        // when & then
        _sut.Name.Should().Be(SettingValueProviderNames.Tenant);
        TenantSettingValueProvider.ProviderName.Should().Be("Tenant");
    }
}
