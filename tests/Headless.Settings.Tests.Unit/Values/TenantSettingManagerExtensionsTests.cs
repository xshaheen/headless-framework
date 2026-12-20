// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.Values;

public sealed class TenantSettingManagerExtensionsTests : TestBase
{
    private readonly ISettingManager _settingManager = Substitute.For<ISettingManager>();

    #region IsTrueForTenantAsync

    [Fact]
    public async Task should_call_with_tenant_provider_and_tenant_id()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, tenantId, true, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueForTenantAsync(tenantId, settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.Tenant, tenantId, true, AbortToken);
    }

    [Fact]
    public async Task should_pass_fallback_for_is_true_tenant()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, tenantId, false, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueForTenantAsync(
            tenantId,
            settingName,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeTrue();
    }

    #endregion

    #region IsTrueForCurrentTenantAsync

    [Fact]
    public async Task should_call_with_tenant_provider_and_null_key_for_current()
    {
        // given
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, null, true, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueForCurrentTenantAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.Tenant, null, true, AbortToken);
    }

    #endregion

    #region IsFalseForTenantAsync

    [Fact]
    public async Task should_call_with_tenant_provider_for_is_false()
    {
        // given
        const string tenantId = "tenant-456";
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, tenantId, true, AbortToken)
            .Returns(new SettingValue(settingName, "false"));

        // when
        var result = await _settingManager.IsFalseForTenantAsync(tenantId, settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
    }

    #endregion

    #region IsFalseForCurrentTenantAsync

    [Fact]
    public async Task should_call_with_tenant_provider_and_null_key_for_is_false_current()
    {
        // given
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, null, true, AbortToken)
            .Returns(new SettingValue(settingName, "false"));

        // when
        var result = await _settingManager.IsFalseForCurrentTenantAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
    }

    #endregion

    #region GetForTenantAsync<T>

    [Fact]
    public async Task should_find_typed_from_tenant_provider()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "tenant-test" };
        var json = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, tenantId, true, AbortToken)
            .Returns(new SettingValue(settingName, json));

        // when
        var result = await _settingManager.GetForTenantAsync<TestSettings>(
            tenantId,
            settingName,
            cancellationToken: AbortToken
        );

        // then
        result.Should().NotBeNull();
        result!.Value.Should().Be("tenant-test");
    }

    #endregion

    #region GetForCurrentTenantAsync<T>

    [Fact]
    public async Task should_find_typed_from_current_tenant()
    {
        // given
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "current-tenant-test" };
        var json = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, null, true, AbortToken)
            .Returns(new SettingValue(settingName, json));

        // when
        var result = await _settingManager.GetForCurrentTenantAsync<TestSettings>(
            settingName,
            cancellationToken: AbortToken
        );

        // then
        result.Should().NotBeNull();
        result!.Value.Should().Be("current-tenant-test");
    }

    #endregion

    #region GetForTenantAsync (string)

    [Fact]
    public async Task should_find_string_from_tenant_provider()
    {
        // given
        const string tenantId = "tenant-789";
        const string settingName = "TestSetting";
        const string expectedValue = "tenant-value";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, tenantId, true, AbortToken)
            .Returns(new SettingValue(settingName, expectedValue));

        // when
        var result = await _settingManager.GetForTenantAsync(tenantId, settingName, cancellationToken: AbortToken);

        // then
        result.Should().Be(expectedValue);
    }

    #endregion

    #region GetForCurrentTenantAsync (string)

    [Fact]
    public async Task should_find_string_from_current_tenant()
    {
        // given
        const string settingName = "TestSetting";
        const string expectedValue = "current-tenant-value";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.Tenant, null, true, AbortToken)
            .Returns(new SettingValue(settingName, expectedValue));

        // when
        var result = await _settingManager.GetForCurrentTenantAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().Be(expectedValue);
    }

    #endregion

    #region GetAllForTenantAsync

    [Fact]
    public async Task should_get_all_from_tenant_provider()
    {
        // given
        const string tenantId = "tenant-123";
        List<SettingValue> expectedValues = [new("Setting1", "value1"), new("Setting2", "value2")];

        _settingManager
            .GetAllAsync(SettingValueProviderNames.Tenant, tenantId, true, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForTenantAsync(tenantId, cancellationToken: AbortToken);

        // then
        result.Should().BeEquivalentTo(expectedValues);
    }

    [Fact]
    public async Task should_get_named_batch_from_tenant_provider()
    {
        // given
        const string tenantId = "tenant-123";
        string[] settingNames = ["Setting1", "Setting2"];
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager
            .GetAllAsync(settingNames, SettingValueProviderNames.Tenant, tenantId, false, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForTenantAsync(
            tenantId,
            settingNames,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeEquivalentTo(expectedValues);
        await _settingManager
            .Received(1)
            .GetAllAsync(settingNames, SettingValueProviderNames.Tenant, tenantId, false, AbortToken);
    }

    #endregion

    #region GetAllForCurrentTenantAsync

    [Fact]
    public async Task should_get_all_from_current_tenant()
    {
        // given
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager.GetAllAsync(SettingValueProviderNames.Tenant, null, true, AbortToken).Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForCurrentTenantAsync(cancellationToken: AbortToken);

        // then
        result.Should().BeEquivalentTo(expectedValues);
    }

    [Fact]
    public async Task should_get_named_batch_from_current_tenant()
    {
        // given
        string[] settingNames = ["Setting1", "Setting2"];
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager
            .GetAllAsync(settingNames, SettingValueProviderNames.Tenant, null, false, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForCurrentTenantAsync(
            settingNames,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeEquivalentTo(expectedValues);
        await _settingManager
            .Received(1)
            .GetAllAsync(settingNames, SettingValueProviderNames.Tenant, null, false, AbortToken);
    }

    #endregion

    #region SetForTenantAsync (string)

    [Fact]
    public async Task should_set_value_for_tenant_provider()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";
        const string value = "new-tenant-value";

        // when
        await _settingManager.SetForTenantAsync(tenantId, settingName, value, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.Tenant, tenantId, false, AbortToken);
    }

    [Fact]
    public async Task should_pass_force_to_set_for_tenant()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";
        const string value = "forced-value";

        // when
        await _settingManager.SetForTenantAsync(
            tenantId,
            settingName,
            value,
            forceToSet: true,
            cancellationToken: AbortToken
        );

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.Tenant, tenantId, true, AbortToken);
    }

    #endregion

    #region SetForCurrentTenantAsync (string)

    [Fact]
    public async Task should_set_value_for_current_tenant()
    {
        // given
        const string settingName = "TestSetting";
        const string value = "current-tenant-value";

        // when
        await _settingManager.SetForCurrentTenantAsync(settingName, value, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.Tenant, null, false, AbortToken);
    }

    #endregion

    #region SetForTenantOrGlobalAsync (string)

    [Fact]
    public async Task should_set_for_tenant_when_tenant_id_provided()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";
        const string value = "tenant-or-global-value";

        // when
        await _settingManager.SetForTenantOrGlobalAsync(tenantId, settingName, value, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.Tenant, tenantId, false, AbortToken);
    }

    [Fact]
    public async Task should_set_for_global_when_tenant_id_is_null()
    {
        // given
        const string settingName = "TestSetting";
        const string value = "global-fallback-value";

        // when
        await _settingManager.SetForTenantOrGlobalAsync(null, settingName, value, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.Global, null, false, AbortToken);
    }

    #endregion

    #region SetForTenantAsync<T>

    [Fact]
    public async Task should_set_typed_value_for_tenant()
    {
        // given
        const string tenantId = "tenant-123";
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "typed-tenant-value" };
        var expectedJson = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        // when
        await _settingManager.SetForTenantAsync(tenantId, settingName, testObj, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, expectedJson, SettingValueProviderNames.Tenant, tenantId, false, AbortToken);
    }

    #endregion

    #region SetForCurrentTenantAsync<T>

    [Fact]
    public async Task should_set_typed_value_for_current_tenant()
    {
        // given
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "typed-current-tenant-value" };
        var expectedJson = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        // when
        await _settingManager.SetForCurrentTenantAsync(settingName, testObj, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, expectedJson, SettingValueProviderNames.Tenant, null, false, AbortToken);
    }

    #endregion

    #region SetForTenantOrGlobalAsync<T>

    [Fact]
    public async Task should_set_typed_for_tenant_when_tenant_id_provided()
    {
        // given
        const string tenantId = "tenant-456";
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "typed-tenant-or-global" };
        var expectedJson = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        // when
        await _settingManager.SetForTenantOrGlobalAsync(tenantId, settingName, testObj, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, expectedJson, SettingValueProviderNames.Tenant, tenantId, false, AbortToken);
    }

    [Fact]
    public async Task should_set_typed_for_global_when_tenant_id_is_null()
    {
        // given
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "typed-global-fallback" };
        var expectedJson = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        // when
        await _settingManager.SetForTenantOrGlobalAsync(null, settingName, testObj, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, expectedJson, SettingValueProviderNames.Global, null, false, AbortToken);
    }

    #endregion

    #region SetAllForTenantAsync / SetAllForCurrentTenantAsync / SetAllForTenantOrGlobalAsync

    [Fact]
    public async Task should_set_batch_for_tenant_provider()
    {
        // given
        const string tenantId = "tenant-123";
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["S1"] = "v1", ["S2"] = null };

        // when
        await _settingManager.SetAllForTenantAsync(tenantId, values, forceToSet: true, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(values, SettingValueProviderNames.Tenant, tenantId, forceToSet: true, AbortToken);
    }

    [Fact]
    public async Task should_set_batch_for_current_tenant()
    {
        // given
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["S1"] = "v1" };

        // when
        await _settingManager.SetAllForCurrentTenantAsync(values, forceToSet: true, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(values, SettingValueProviderNames.Tenant, null, forceToSet: true, AbortToken);
    }

    [Fact]
    public async Task should_set_batch_for_tenant_or_global_depending_on_tenant_id()
    {
        // given
        const string tenantId = "tenant-123";
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["S1"] = "v1" };

        // when
        await _settingManager.SetAllForTenantOrGlobalAsync(
            tenantId,
            values,
            forceToSet: true,
            cancellationToken: AbortToken
        );
        await _settingManager.SetAllForTenantOrGlobalAsync(null, values, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(values, SettingValueProviderNames.Tenant, tenantId, forceToSet: true, AbortToken);
        await _settingManager
            .Received(1)
            .SetAsync(values, SettingValueProviderNames.Global, null, forceToSet: false, AbortToken);
    }

    #endregion

    private sealed class TestSettings
    {
        public string Value { get; init; } = "";
    }
}
