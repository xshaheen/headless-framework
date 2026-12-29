// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Values;

public sealed class UnitOfWorkSettingsTests : TestBase
{
    private static readonly Setting<string?> _Theme = Setting.FromRuntimeName<string?>("App.Theme");

    private readonly IUnitOfWorkSettings _feature = Substitute.For<IUnitOfWorkSettings>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();

    public UnitOfWorkSettingsTests()
    {
        _unit
            .GetOrAdd(
                Arg.Any<IUnitOfWorkSettings>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkSettings, UnitOfWorkSettings>>()
            )
            .Returns(call =>
                call.Arg<Func<IUnitOfWork, IUnitOfWorkSettings, UnitOfWorkSettings>>()(
                    _unit,
                    call.Arg<IUnitOfWorkSettings>()
                )
            );
    }

    [Fact]
    public async Task should_bind_every_write_to_the_unit_it_was_read_from()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;
        var batch = new Dictionary<string, string?>(StringComparer.Ordinal) { ["App.Locale"] = "ar" };

        // when
        await settings.SetAsync(
            Setting.FromRuntimeName<string>("App.Theme"),
            "dark",
            "Global",
            null,
            cancellationToken: AbortToken
        );
        await settings.SetAsync(
            Setting.FromRuntimeName<int>("App.Count"),
            3,
            "Global",
            null,
            cancellationToken: AbortToken
        );
        await settings.SetAsync(batch, "Tenant", "t1", cancellationToken: AbortToken);
        await settings.SetGlobalAsync(Setting.FromRuntimeName<string>("App.Mode"), "on", AbortToken);
        await settings.SetForTenantAsync(
            Setting.FromRuntimeName<string>("App.Theme"),
            "light",
            "t1",
            cancellationToken: AbortToken
        );
        await settings.SetForUserAsync(
            Setting.FromRuntimeName<string>("App.Theme"),
            "blue",
            "u1",
            cancellationToken: AbortToken
        );
        await settings.SetVersionedAsync(batch, "Tenant", "t1", "v1", AbortToken);
        await settings.DeleteAsync("User", "u1", AbortToken);
        await settings.DeleteAsync("Workspace", ["ws:u1", "ws:u2"], AbortToken);
        await settings.DeleteByProviderKeyPrefixAsync("Workspace", "ws:", AbortToken);

        // then
        await _feature.Received(1).SetVersionedAsync(_unit, batch, "Tenant", "t1", "v1", AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, _One("App.Theme", "dark"), "Global", null, cancellationToken: AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, _One("App.Count", "3"), "Global", null, cancellationToken: AbortToken);
        await _feature.Received(1).SetAsync(_unit, batch, "Tenant", "t1", cancellationToken: AbortToken);
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                _One("App.Mode", "on"),
                SettingValueProviderNames.Global,
                null,
                cancellationToken: AbortToken
            );
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                _One("App.Theme", "light"),
                SettingValueProviderNames.Tenant,
                "t1",
                cancellationToken: AbortToken
            );
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                _One("App.Theme", "blue"),
                SettingValueProviderNames.User,
                "u1",
                cancellationToken: AbortToken
            );
        await _feature.Received(1).DeleteAsync(_unit, "User", "u1", AbortToken);
        await _feature
            .Received(1)
            .DeleteAsync(
                _unit,
                "Workspace",
                Arg.Is<IReadOnlyCollection<string>>(keys => keys.SequenceEqual(new[] { "ws:u1", "ws:u2" })),
                AbortToken
            );
        await _feature.Received(1).DeleteByProviderKeyPrefixAsync(_unit, "Workspace", "ws:", AbortToken);
    }

    [Fact]
    public async Task should_clear_one_value_and_write_a_batch_at_every_level()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;
        var batch = new Dictionary<string, string?>(StringComparer.Ordinal) { ["App.Locale"] = "ar" };

        // when
        await settings.UnsetGlobalAsync(_Theme, AbortToken);
        await settings.SetAllGlobalAsync(batch, AbortToken);
        await settings.UnsetForTenantAsync(_Theme, "t1", AbortToken);
        await settings.SetAllForTenantAsync(batch, "t1", AbortToken);
        await settings.UnsetForUserAsync(_Theme, "u1", AbortToken);
        await settings.SetAllForUserAsync(batch, "u1", AbortToken);

        // then
        (string Provider, string? Key)[] scopes =
        [
            (SettingValueProviderNames.Global, null),
            (SettingValueProviderNames.Tenant, "t1"),
            (SettingValueProviderNames.User, "u1"),
        ];

        foreach (var (provider, key) in scopes)
        {
            await _feature.Received(1).SetAsync(_unit, _One("App.Theme", null), provider, key, AbortToken);
            await _feature.Received(1).SetAsync(_unit, batch, provider, key, AbortToken);
        }
    }

    [Fact]
    public async Task should_refuse_a_null_tenant_or_user_id()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;
        var batch = new Dictionary<string, string?>(StringComparer.Ordinal) { ["App.Locale"] = "ar" };
        Func<Task>[] writes =
        [
            () => settings.SetForTenantAsync(_Theme, "dark", null!, AbortToken),
            () => settings.UnsetForTenantAsync(_Theme, null!, AbortToken),
            () => settings.SetAllForTenantAsync(batch, null!, AbortToken),
            () => settings.SetForUserAsync(_Theme, "dark", null!, AbortToken),
            () => settings.UnsetForUserAsync(_Theme, null!, AbortToken),
            () => settings.SetAllForUserAsync(batch, null!, AbortToken),
        ];

        // when & then
        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<ArgumentNullException>();
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void should_name_the_registration_when_settings_are_not_registered()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns((IUnitOfWorkSettings?)null);

        // when
        var act = () => _unit.Settings;

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*AddHeadlessSettings*UsePostgreSql, UseSqlServer, or UseSqlite.*")
            .Which.Message.Should()
            .NotContain("UseEntityFramework");
    }

    [Fact]
    public async Task should_reject_null_explicit_scope_keys_without_calling_unit_feature()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;

        (Func<Task> Call, string ParamName)[] cases =
        [
            (() => settings.SetForTenantAsync(_Theme, "light", null!, AbortToken), "tenantId"),
            (() => settings.SetForUserAsync(_Theme, "blue", null!, AbortToken), "userId"),
            (() => settings.DeleteAsync("User", (string)null!, AbortToken), "providerKey"),
            (() => settings.DeleteAsync("Workspace", (IReadOnlyCollection<string>)null!, AbortToken), "providerKeys"),
            (() => settings.DeleteByProviderKeyPrefixAsync("Workspace", null!, AbortToken), "providerKeyPrefix"),
        ];

        // when / then
        foreach (var (call, paramName) in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName(paramName);
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_null_setting_with_public_parameter_name()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;

        Func<Task>[] cases =
        [
            () => settings.SetAsync<string>(null!, "value", "Global", null, AbortToken),
            () => settings.SetAsync<int>(null!, 1, "Global", null, AbortToken),
            () => settings.SetGlobalAsync<string>(null!, "value", AbortToken),
            () => settings.SetForTenantAsync<string>(null!, "value", "t1", AbortToken),
            () => settings.SetForUserAsync<string>(null!, "value", "u1", AbortToken),
        ];

        // when / then
        foreach (var call in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName("setting");
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    private static IReadOnlyDictionary<string, string?> _One(string name, string? value)
    {
        return Arg.Is<IReadOnlyDictionary<string, string?>>(x =>
            x.Count == 1 && x.ContainsKey(name) && x[name] == value
        );
    }
}
