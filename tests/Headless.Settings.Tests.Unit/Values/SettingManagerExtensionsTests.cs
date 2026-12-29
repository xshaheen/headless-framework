// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.Values;

public sealed class SettingManagerExtensionsTests : TestBase
{
    private static readonly Setting<int> _Limit = new("Orders.Limit", SettingScope.User);
    private static readonly Setting<bool> _Enabled = new("Orders.Enabled", SettingScope.User);
    private static readonly Setting<string?> _Currency = new("Orders.Currency", SettingScope.User);
    private static readonly Setting<Window?> _Window = new("Orders.Window", SettingScope.User);

    private readonly ISettingManager _manager = Substitute.For<ISettingManager>();

    #region Reads

    [Fact]
    public async Task should_ask_the_provider_that_each_read_names()
    {
        // given
        _Store(_Limit, "1");
        _Store(_Limit, "2", SettingValueProviderNames.Global);
        _Store(_Limit, "3", SettingValueProviderNames.Tenant, "t1");
        _Store(_Limit, "4", SettingValueProviderNames.User, "u1");

        // when
        int[] values =
        [
            await _manager.GetAsync(_Limit, AbortToken),
            await _manager.GetGlobalAsync(_Limit, AbortToken),
            await _manager.GetForTenantAsync(_Limit, "t1", AbortToken),
            await _manager.GetForUserAsync(_Limit, "u1", AbortToken),
        ];

        // then
        values.Should().Equal(1, 2, 3, 4);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    public async Task should_read_a_boolean_in_any_letter_case_and_a_blank_as_false(string stored, bool expected)
    {
        // given a default that would turn a blank value on
        _Store(_Enabled, stored);
        _Store(_Enabled, "true", SettingValueProviderNames.DefaultValue, fallback: false);

        // when
        var value = await _manager.GetAsync(_Enabled, AbortToken);

        // then
        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("\"USD\"")]
    [InlineData("")]
    public async Task should_read_a_string_as_it_is_stored(string stored)
    {
        // given
        _Store(_Currency, stored);

        // when
        var value = await _manager.GetAsync(_Currency, AbortToken);

        // then
        value.Should().Be(stored);
    }

    [Fact]
    public async Task should_read_an_object_from_json()
    {
        // given
        _Store(_Window, """{"From":1,"To":5}""");

        // when
        var value = await _manager.GetAsync(_Window, AbortToken);

        // then
        value.Should().Be(new Window(1, 5));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("null")]
    public async Task should_read_the_default_when_nothing_usable_is_stored(string? stored)
    {
        // given
        _Store(_Window, stored);
        _Store(_Window, """{"From":0,"To":9}""", SettingValueProviderNames.DefaultValue, fallback: false);

        // when
        var value = await _manager.GetAsync(_Window, AbortToken);

        // then
        value.Should().Be(new Window(0, 9));
    }

    [Fact]
    public async Task should_read_null_only_for_a_nullable_type_with_no_default()
    {
        // given
        _Store(_Limit, stored: null);
        _Store(_Limit, stored: null, SettingValueProviderNames.DefaultValue, fallback: false);
        _Store(_Currency, stored: null);
        _Store(_Currency, stored: null, SettingValueProviderNames.DefaultValue, fallback: false);

        // when
        var currency = await _manager.GetAsync(_Currency, AbortToken);
        var readLimit = async () => await _manager.GetAsync(_Limit, AbortToken);

        // then
        currency.Should().BeNull();
        await readLimit
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "The setting 'Orders.Limit' has no stored value and no default it may use. Define it with a default value, and list 'DefaultValue' when the definition limits its providers."
            );
    }

    [Fact]
    public async Task should_refuse_a_missing_owner_id_instead_of_using_the_current_one()
    {
        // given
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "1" };

        // when
        Func<Task>[] acts =
        [
            async () => await _manager.GetAllForTenantAsync(null!, cancellationToken: AbortToken),
            async () => await _manager.GetAllForTenantAsync([_Limit], null!, cancellationToken: AbortToken),
            async () => await _manager.SetAllForTenantAndCommitAsync(values, null!, AbortToken),
            async () => await _manager.GetAllForUserAsync(null!, cancellationToken: AbortToken),
            async () => await _manager.GetAllForUserAsync([_Limit], null!, cancellationToken: AbortToken),
            async () => await _manager.SetAllForUserAndCommitAsync(values, null!, AbortToken),
        ];

        // then
        foreach (var act in acts)
        {
            await act.Should().ThrowAsync<ArgumentNullException>();
        }
    }

    [Fact]
    public async Task should_refuse_a_value_of_another_type_without_showing_it()
    {
        // given
        _Store(_Limit, "top-secret");
        _Store(_Enabled, "top-secret");

        // when
        var readLimit = async () => await _manager.GetAsync(_Limit, AbortToken);
        var readEnabled = async () => await _manager.GetAsync(_Enabled, AbortToken);

        // then
        (await readLimit.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("The stored value of the setting 'Orders.Limit' is not a valid Int32.")
            .Which.ToString()
            .Should()
            .NotContain("top-secret");
        (await readEnabled.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("The stored value of the setting 'Orders.Enabled' is not a valid Boolean.")
            .Which.ToString()
            .Should()
            .NotContain("top-secret");
    }

    #endregion

    #region Writes

    [Fact]
    public async Task should_write_a_string_raw_and_every_other_type_as_json()
    {
        // when
        await _manager.SetGlobalAndCommitAsync(_Currency, "USD", AbortToken);
        await _manager.SetGlobalAndCommitAsync(_Limit, 5, AbortToken);
        await _manager.SetGlobalAndCommitAsync(_Enabled, value: true, AbortToken);
        await _manager.SetGlobalAndCommitAsync(_Window, new Window(1, 5), AbortToken);

        // then
        await _ReceivedAsync(_Currency, "USD", SettingValueProviderNames.Global);
        await _ReceivedAsync(_Limit, "5", SettingValueProviderNames.Global);
        await _ReceivedAsync(_Enabled, "true", SettingValueProviderNames.Global);
        await _ReceivedAsync(_Window, """{"From":1,"To":5}""", SettingValueProviderNames.Global);
    }

    [Fact]
    public async Task should_write_and_remove_through_the_provider_that_each_call_names()
    {
        // when
        await _manager.SetForTenantAndCommitAsync(_Limit, 3, "t1", AbortToken);
        await _manager.SetForUserAndCommitAsync(_Limit, 4, "u1", AbortToken);
        await _manager.SetAndCommitAsync(_Limit, 5, "Account", "a1", AbortToken);
        await _manager.UnsetGlobalAndCommitAsync(_Limit, AbortToken);
        await _manager.UnsetForTenantAndCommitAsync(_Limit, "t1", AbortToken);
        await _manager.UnsetForUserAndCommitAsync(_Limit, "u1", AbortToken);

        // then
        await _ReceivedAsync(_Limit, "3", SettingValueProviderNames.Tenant, "t1");
        await _ReceivedAsync(_Limit, "4", SettingValueProviderNames.User, "u1");
        await _ReceivedAsync(_Limit, "5", "Account", "a1");
        await _ReceivedAsync(_Limit, text: null, SettingValueProviderNames.Global);
        await _ReceivedAsync(_Limit, text: null, SettingValueProviderNames.Tenant, "t1");
        await _ReceivedAsync(_Limit, text: null, SettingValueProviderNames.User, "u1");
    }

    [Fact]
    public async Task should_pass_a_raw_batch_to_the_provider_that_each_call_names()
    {
        // given
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "1", ["B"] = null };

        // when
        await _manager.SetAllGlobalAndCommitAsync(values, AbortToken);
        await _manager.SetAllForTenantAndCommitAsync(values, "t1", AbortToken);
        await _manager.SetAllForUserAndCommitAsync(values, "u1", AbortToken);

        // then
        await _manager.Received(1).SetAndCommitAsync(values, SettingValueProviderNames.Global, null, AbortToken);
        await _manager.Received(1).SetAndCommitAsync(values, SettingValueProviderNames.Tenant, "t1", AbortToken);
        await _manager.Received(1).SetAndCommitAsync(values, SettingValueProviderNames.User, "u1", AbortToken);
    }

    [Fact]
    public async Task should_refuse_a_null_tenant_or_user_instead_of_using_the_current_one()
    {
        // when
        Func<Task>[] calls =
        [
            async () => _ = await _manager.GetForTenantAsync(_Limit, null!, AbortToken),
            async () => _ = await _manager.GetForUserAsync(_Limit, null!, AbortToken),
            () => _manager.SetForTenantAndCommitAsync(_Limit, 1, null!, AbortToken),
            () => _manager.SetForUserAndCommitAsync(_Limit, 1, null!, AbortToken),
            () => _manager.UnsetForTenantAndCommitAsync(_Limit, null!, AbortToken),
            () => _manager.UnsetForUserAndCommitAsync(_Limit, null!, AbortToken),
        ];

        // then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<ArgumentNullException>();
        }

        _manager.ReceivedCalls().Should().BeEmpty();
    }

    #endregion

    #region Raw reads of a scope

    [Fact]
    public async Task should_read_every_value_of_the_provider_that_each_call_names()
    {
        // given
        Setting[] settings = [_Limit, _Currency];

        // when
        await _manager.GetAllGlobalAsync(fallback: false, AbortToken);
        await _manager.GetAllForTenantAsync("t1", fallback: false, AbortToken);
        await _manager.GetAllForUserAsync("u1", fallback: false, AbortToken);
        await _manager.GetAllForTenantAsync(settings, "t1", fallback: false, AbortToken);
        await _manager.GetAllForUserAsync(settings, "u1", fallback: false, AbortToken);

        // then
        await _manager.Received(1).GetAllAsync(SettingValueProviderNames.Global, null, false, AbortToken);
        await _manager.Received(1).GetAllAsync(SettingValueProviderNames.Tenant, "t1", false, AbortToken);
        await _manager.Received(1).GetAllAsync(SettingValueProviderNames.User, "u1", false, AbortToken);
        await _manager.Received(1).GetAllAsync(settings, SettingValueProviderNames.Tenant, "t1", false, AbortToken);
        await _manager.Received(1).GetAllAsync(settings, SettingValueProviderNames.User, "u1", false, AbortToken);
    }

    #endregion

    #region Helpers

    private void _Store(
        Setting setting,
        string? stored,
        string? providerName = null,
        string? providerKey = null,
        bool fallback = true
    )
    {
        _manager
            .GetValueAsync(setting, providerName, providerKey, fallback, AbortToken)
            .Returns(new SettingValue(setting.Name, stored));
    }

    private Task _ReceivedAsync(Setting setting, string? text, string providerName, string? providerKey = null)
    {
        return _manager
            .Received(1)
            .SetAndCommitAsync(
                Arg.Is<IReadOnlyDictionary<string, string?>>(x => x.Count == 1 && x[setting.Name] == text),
                providerName,
                providerKey,
                AbortToken
            );
    }

    private sealed record Window(int From, int To);

    #endregion
}
