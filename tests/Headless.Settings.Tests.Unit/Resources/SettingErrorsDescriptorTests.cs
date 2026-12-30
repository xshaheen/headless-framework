// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Headless.Settings.Resources;
using Headless.Testing.Tests;

namespace Tests.Resources;

public sealed class SettingErrorsDescriptorTests : TestBase
{
    private readonly DefaultSettingErrorsDescriptor _sut = new();

    [Fact]
    public void should_emit_unified_g_error_codes_from_setting_error_codes()
    {
        _sut.NotDefined("App.Theme").Code.Should().Be(SettingErrors.Codes.SettingNotDefined);
        _sut.ProviderNotFound("Custom").Code.Should().Be(SettingErrors.Codes.SettingProviderNotFound);
        _sut.ProviderIsReadonly("Default").Code.Should().Be(SettingErrors.Codes.SettingProviderReadonly);
        _sut.ProviderNotAllowed("App.Theme", "User").Code.Should().Be(SettingErrors.Codes.SettingProviderNotAllowed);
        _sut.CurrentUserNotAvailable().Code.Should().Be(SettingErrors.Codes.SettingUserNotAvailable);
        _sut.CurrentTenantNotAvailable().Code.Should().Be(SettingErrors.Codes.SettingTenantNotAvailable);
        _sut.DecryptionFailed("App.Secret").Code.Should().Be(SettingErrors.Codes.SettingDecryptionFailed);
        _sut.VersionMismatch("Tenant").Code.Should().Be(SettingErrors.Codes.SettingVersionMismatch);
        _sut.VersionMismatch("Tenant").Params!["providerName"].Should().Be("Tenant");
    }
}
