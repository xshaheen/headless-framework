// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Values;

public sealed class UnitOfWorkSettingsTests : TestBase
{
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
        await settings.SetAsync("App.Theme", "dark", "Global", null, cancellationToken: AbortToken);
        await settings.SetAsync("App.Count", 3, "Global", null, cancellationToken: AbortToken);
        await settings.SetAsync(batch, "Tenant", "t1", cancellationToken: AbortToken);
        await settings.SetGlobalAsync("App.Mode", "on", AbortToken);
        await settings.SetForTenantAsync("App.Theme", "light", "t1", cancellationToken: AbortToken);
        await settings.SetForUserAsync("App.Theme", "blue", "u1", cancellationToken: AbortToken);
        await settings.SetVersionedAsync(batch, "Tenant", "t1", "v1", AbortToken);
        await settings.DeleteAsync("User", "u1", AbortToken);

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
    }

    [Fact]
    public void should_name_the_registration_when_settings_are_not_registered()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns((IUnitOfWorkSettings?)null);

        // when
        var act = () => _unit.Settings;

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*AddHeadlessSettings*");
    }

    [Fact]
    public async Task should_reject_null_explicit_scope_keys_without_calling_unit_feature()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;

        (Func<Task> Call, string ParamName)[] cases =
        [
            (() => settings.SetForTenantAsync("App.Theme", "light", null!, AbortToken), "tenantId"),
            (() => settings.SetForUserAsync("App.Theme", "blue", null!, AbortToken), "userId"),
            (() => settings.DeleteAsync("User", null!, AbortToken), "providerKey"),
        ];

        // when / then
        foreach (var (call, paramName) in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName(paramName);
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_null_setting_name_with_public_parameter_name()
    {
        // given
        _unit.GetFeature<IUnitOfWorkSettings>().Returns(_feature);
        var settings = _unit.Settings;

        Func<Task>[] cases =
        [
            () => settings.SetAsync(null!, "value", "Global", null, AbortToken),
            () => settings.SetAsync<int>(null!, 1, "Global", null, AbortToken),
            () => settings.SetGlobalAsync(null!, "value", AbortToken),
            () => settings.SetForTenantAsync(null!, "value", "t1", AbortToken),
            () => settings.SetForUserAsync(null!, "value", "u1", AbortToken),
        ];

        // when / then
        foreach (var call in cases)
        {
            await call.Should().ThrowAsync<ArgumentNullException>().WithParameterName("settingName");
        }

        _feature.ReceivedCalls().Should().BeEmpty();
    }

    private static IReadOnlyDictionary<string, string?> _One(string name, string value)
    {
        return Arg.Is<IReadOnlyDictionary<string, string?>>(x =>
            x.Count == 1 && x.ContainsKey(name) && x[name] == value
        );
    }
}
