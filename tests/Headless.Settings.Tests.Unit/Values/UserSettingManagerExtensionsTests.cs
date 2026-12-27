// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.Values;

public sealed class UserSettingManagerExtensionsTests : TestBase
{
    private readonly ISettingManager _settingManager = Substitute.For<ISettingManager>();

    #region IsTrueForUserAsync

    [Fact]
    public async Task should_call_with_user_provider_and_user_id()
    {
        // given
        const string userId = "user-123";
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, userId, true, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueForUserAsync(settingName, userId, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
        await _settingManager
            .Received(1)
            .GetAsync(settingName, SettingValueProviderNames.User, userId, true, AbortToken);
    }

    [Fact]
    public async Task should_pass_fallback_for_is_true_user()
    {
        // given
        const string userId = "user-123";
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, userId, false, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueForUserAsync(
            settingName,
            userId,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeTrue();
    }

    #endregion

    #region IsTrueForCurrentUserAsync

    [Fact]
    public async Task should_call_with_user_provider_and_null_key_for_current()
    {
        // given
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, null, true, AbortToken)
            .Returns(new SettingValue(settingName, "true"));

        // when
        var result = await _settingManager.IsTrueForCurrentUserAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
        await _settingManager.Received(1).GetAsync(settingName, SettingValueProviderNames.User, null, true, AbortToken);
    }

    #endregion

    #region IsFalseForUserAsync

    [Fact]
    public async Task should_call_with_user_provider_for_is_false()
    {
        // given
        const string userId = "user-456";
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, userId, true, AbortToken)
            .Returns(new SettingValue(settingName, "false"));

        // when
        var result = await _settingManager.IsFalseForUserAsync(settingName, userId, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
    }

    #endregion

    #region IsFalseForCurrentUserAsync

    [Fact]
    public async Task should_call_with_user_provider_and_null_key_for_is_false_current()
    {
        // given
        const string settingName = "TestSetting";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, null, true, AbortToken)
            .Returns(new SettingValue(settingName, "false"));

        // when
        var result = await _settingManager.IsFalseForCurrentUserAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().BeTrue();
    }

    #endregion

    #region GetForUserAsync<T>

    [Fact]
    public async Task should_find_typed_from_user_provider()
    {
        // given
        const string userId = "user-123";
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "user-test" };
        var json = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, userId, true, AbortToken)
            .Returns(new SettingValue(settingName, json));

        // when
        var result = await _settingManager.GetForUserAsync<TestSettings>(
            settingName,
            userId,
            cancellationToken: AbortToken
        );

        // then
        result.Should().NotBeNull();
        result!.Value.Should().Be("user-test");
    }

    #endregion

    #region GetForCurrentUserAsync<T>

    [Fact]
    public async Task should_find_typed_from_current_user()
    {
        // given
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "current-user-test" };
        var json = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, null, true, AbortToken)
            .Returns(new SettingValue(settingName, json));

        // when
        var result = await _settingManager.GetForCurrentUserAsync<TestSettings>(
            settingName,
            cancellationToken: AbortToken
        );

        // then
        result.Should().NotBeNull();
        result!.Value.Should().Be("current-user-test");
    }

    #endregion

    #region GetForUserAsync (string)

    [Fact]
    public async Task should_find_string_from_user_provider()
    {
        // given
        const string userId = "user-789";
        const string settingName = "TestSetting";
        const string expectedValue = "user-value";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, userId, true, AbortToken)
            .Returns(new SettingValue(settingName, expectedValue));

        // when
        var result = await _settingManager.GetForUserAsync(settingName, userId, cancellationToken: AbortToken);

        // then
        result.Should().Be(expectedValue);
    }

    #endregion

    #region GetForCurrentUserAsync (string)

    [Fact]
    public async Task should_find_string_from_current_user()
    {
        // given
        const string settingName = "TestSetting";
        const string expectedValue = "current-user-value";

        _settingManager
            .GetAsync(settingName, SettingValueProviderNames.User, null, true, AbortToken)
            .Returns(new SettingValue(settingName, expectedValue));

        // when
        var result = await _settingManager.GetForCurrentUserAsync(settingName, cancellationToken: AbortToken);

        // then
        result.Should().Be(expectedValue);
    }

    #endregion

    #region GetAllForUserAsync

    [Fact]
    public async Task should_get_all_from_user_provider()
    {
        // given
        const string userId = "user-123";
        List<SettingValue> expectedValues = [new("Setting1", "value1"), new("Setting2", "value2")];

        _settingManager.GetAllAsync(SettingValueProviderNames.User, userId, true, AbortToken).Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForUserAsync(userId, cancellationToken: AbortToken);

        // then
        result.Should().BeEquivalentTo(expectedValues);
    }

    [Fact]
    public async Task should_get_named_batch_from_user_provider()
    {
        // given
        const string userId = "user-123";
        string[] settingNames = ["Setting1", "Setting2"];
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager
            .GetAllAsync(settingNames, SettingValueProviderNames.User, userId, false, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForUserAsync(
            settingNames,
            userId,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeEquivalentTo(expectedValues);
        await _settingManager
            .Received(1)
            .GetAllAsync(settingNames, SettingValueProviderNames.User, userId, false, AbortToken);
    }

    #endregion

    #region GetAllForCurrentUserAsync

    [Fact]
    public async Task should_get_all_from_current_user()
    {
        // given
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager.GetAllAsync(SettingValueProviderNames.User, null, true, AbortToken).Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForCurrentUserAsync(cancellationToken: AbortToken);

        // then
        result.Should().BeEquivalentTo(expectedValues);
    }

    [Fact]
    public async Task should_get_named_batch_from_current_user()
    {
        // given
        string[] settingNames = ["Setting1", "Setting2"];
        List<SettingValue> expectedValues = [new("Setting1", "value1")];

        _settingManager
            .GetAllAsync(settingNames, SettingValueProviderNames.User, null, false, AbortToken)
            .Returns(expectedValues);

        // when
        var result = await _settingManager.GetAllForCurrentUserAsync(
            settingNames,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeEquivalentTo(expectedValues);
        await _settingManager
            .Received(1)
            .GetAllAsync(settingNames, SettingValueProviderNames.User, null, false, AbortToken);
    }

    #endregion

    #region SetForUserAsync (string)

    [Fact]
    public async Task should_set_value_for_user_provider()
    {
        // given
        const string userId = "user-123";
        const string settingName = "TestSetting";
        const string value = "new-user-value";

        // when
        await _settingManager.SetForUserAsync(settingName, value, userId, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.User, userId, cancellationToken: AbortToken);
    }

    #endregion

    #region SetForCurrentUserAsync (string)

    [Fact]
    public async Task should_set_value_for_current_user()
    {
        // given
        const string settingName = "TestSetting";
        const string value = "current-user-value";

        // when
        await _settingManager.SetForCurrentUserAsync(settingName, value, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, value, SettingValueProviderNames.User, null, cancellationToken: AbortToken);
    }

    #endregion

    #region SetForUserAsync<T>

    [Fact]
    public async Task should_set_typed_value_for_user()
    {
        // given
        const string userId = "user-123";
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "typed-user-value" };
        var expectedJson = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        // when
        await _settingManager.SetForUserAsync(settingName, testObj, userId, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, expectedJson, SettingValueProviderNames.User, userId, cancellationToken: AbortToken);
    }

    #endregion

    #region SetForCurrentUserAsync<T>

    [Fact]
    public async Task should_set_typed_value_for_current_user()
    {
        // given
        const string settingName = "TestSetting";
        var testObj = new TestSettings { Value = "typed-current-user-value" };
        var expectedJson = JsonSerializer.Serialize(testObj, JsonConstants.DefaultInternalJsonOptions);

        // when
        await _settingManager.SetForCurrentUserAsync(settingName, testObj, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(settingName, expectedJson, SettingValueProviderNames.User, null, cancellationToken: AbortToken);
    }

    #endregion

    #region SetAllForUserAsync / SetAllForCurrentUserAsync

    [Fact]
    public async Task should_set_batch_for_user_provider()
    {
        // given
        const string userId = "user-123";
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["S1"] = "v1", ["S2"] = null };

        // when
        await _settingManager.SetAllForUserAsync(values, userId, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(values, SettingValueProviderNames.User, userId, cancellationToken: AbortToken);
    }

    [Fact]
    public async Task should_set_batch_for_current_user()
    {
        // given
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["S1"] = "v1" };

        // when
        await _settingManager.SetAllForCurrentUserAsync(values, cancellationToken: AbortToken);

        // then
        await _settingManager
            .Received(1)
            .SetAsync(values, SettingValueProviderNames.User, null, cancellationToken: AbortToken);
    }

    [Fact]
    public async Task should_reject_null_user_id_on_explicit_user_helpers()
    {
        // given
        string[] names = ["S1"];
        Dictionary<string, string?> values = new(StringComparer.Ordinal) { ["S1"] = "v1" };

        Func<Task>[] calls =
        [
            async () => _ = await _settingManager.IsTrueForUserAsync("S1", null!, cancellationToken: AbortToken),
            async () => _ = await _settingManager.IsFalseForUserAsync("S1", null!, cancellationToken: AbortToken),
            async () =>
                _ = await _settingManager.GetForUserAsync<TestSettings>("S1", null!, cancellationToken: AbortToken),
            async () => _ = await _settingManager.GetForUserAsync("S1", null!, cancellationToken: AbortToken),
            async () => _ = await _settingManager.GetAllForUserAsync((string)null!, cancellationToken: AbortToken),
            async () => _ = await _settingManager.GetAllForUserAsync(names, null!, cancellationToken: AbortToken),
            () => _settingManager.SetForUserAsync("S1", "v1", null!, cancellationToken: AbortToken),
            () => _settingManager.SetForUserAsync("S1", new TestSettings(), null!, cancellationToken: AbortToken),
            () => _settingManager.SetAllForUserAsync(values, null!, cancellationToken: AbortToken),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName("userId");
        }

        _settingManager.ReceivedCalls().Should().BeEmpty();
    }

    #endregion

    private sealed class TestSettings
    {
        public string Value { get; init; } = "";
    }
}
