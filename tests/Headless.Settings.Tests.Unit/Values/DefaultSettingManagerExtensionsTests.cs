// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.Values;

public sealed class DefaultSettingManagerExtensionsTests : TestBase
{
    private readonly ISettingManager _settingManager = Substitute.For<ISettingManager>();

    #region IsTrueDefaultAsync

    [Fact]
    public async Task should_call_with_default_provider_for_is_true()
    {
        // given
        const string settingName = "TestSetting";
        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, true, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueDefaultAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, true, AbortToken);
    }

    [Fact]
    public async Task should_pass_fallback_for_is_true_default()
    {
        // given
        const string settingName = "TestSetting";
        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, false, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueDefaultAsync(
            settingName,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeTrue();
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, false, AbortToken);
    }

    #endregion

    #region IsFalseDefaultAsync

    [Fact]
    public async Task should_call_with_default_provider_for_is_false()
    {
        // given
        const string settingName = "TestSetting";
        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, true, AbortToken)
            .Returns(new SettingValue(settingName, "false"));

        // when
        var result = await _settingManager.IsFalseDefaultAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, true, AbortToken);
    }

    #endregion

    #region GetDefaultAsync<T>

    [Fact]
    public async Task should_find_typed_from_default_provider()
    {
        // given
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "test" };
        var json = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, true, AbortToken)
            .Returns(new SettingValue(settingName, json));

        // when
        var result = await _settingManager.GetDefaultAsync<TestSettings>(settingName, cancellationToken: AbortToken);

        // then
        result.Should().NotBeNull();
        result!.Value.Should().Be("test");
    }

    #endregion

    #region GetDefaultAsync (string)

    [Fact]
    public async Task should_find_string_from_default_provider()
    {
        // given
        const string settingName = "TestSetting";
        const string expectedValue = "test-value";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, true, AbortToken)
            .Returns(new SettingValue(settingName, expectedValue));

        // when
        var result = await _settingManager.GetDefaultAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().Be(expectedValue);
    }

    [Fact]
    public async Task should_pass_fallback_for_find_default()
    {
        // given
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, false, AbortToken)
            .Returns(new SettingValue(settingName, "value"));

        // when
        await _settingManager.GetDefaultAsync(settingName, fallback: false, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.DefaultValue, null, false, AbortToken);
    }

    #endregion

    #region GetAllDefaultAsync

    [Fact]
    public async Task should_get_all_from_default_provider()
    {
        // given
        List<SettingValue> expectedValues = [new("Setting1", "value1"), new("Setting2", "value2")];

        _settingManager
            .GetAllAsync(SettingValueProviderNames.DefaultValue, null, true, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllDefaultAsync(cancellationToken: AbortToken);

        // then
        result.Should().BeEquivalentTo(expectedValues);
        await _settingManager.Received(1).GetAllAsync(SettingValueProviderNames.DefaultValue, null, true, AbortToken);
    }

    [Fact]
    public async Task should_pass_fallback_for_get_all_default()
    {
        // given
        _settingManager.GetAllAsync(SettingValueProviderNames.DefaultValue, null, false, AbortToken).Returns([]);

        // when
        await _settingManager.GetAllDefaultAsync(fallback: false, cancellationToken: AbortToken);

        // then
        await _settingManager.Received(1).GetAllAsync(SettingValueProviderNames.DefaultValue, null, false, AbortToken);
    }

    [Fact]
    public async Task should_get_named_batch_from_default_provider()
    {
        // given
        string[] settingNames = ["Setting1", "Setting2"];
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager
            .GetAllAsync(settingNames, SettingValueProviderNames.DefaultValue, null, false, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllDefaultAsync(
            settingNames,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeEquivalentTo(expectedValues);
        await _settingManager
            .Received(1)
            .GetAllAsync(settingNames, SettingValueProviderNames.DefaultValue, null, false, AbortToken);
    }

    #endregion

    private sealed class TestSettings
    {
        public string Value { get; init; } = "";
    }
}
