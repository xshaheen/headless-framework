// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings.Resources;
using Headless.Testing.Tests;

namespace Tests.Resources;

public sealed class SettingErrorsDescriptorTests : TestBase
{
    private readonly DefaultSettingErrorsDescriptor _sut = new();

    [Fact]
    public void should_emit_unified_g_error_codes_from_setting_error_codes()
    {
        _sut.NotDefined("App.Theme").Code.Should().Be(SettingErrorCodes.NotDefined);
        _sut.ProviderNotFound("Custom").Code.Should().Be(SettingErrorCodes.ProviderNotFound);
        _sut.ProviderIsReadonly("Default").Code.Should().Be(SettingErrorCodes.ProviderReadOnly);
        _sut.ProviderNotAllowed("App.Theme", "User").Code.Should().Be(SettingErrorCodes.ProviderNotAllowed);
        _sut.CurrentUserNotAvailable().Code.Should().Be(SettingErrorCodes.UserNotAvailable);
        _sut.CurrentTenantNotAvailable().Code.Should().Be(SettingErrorCodes.TenantNotAvailable);
        _sut.DecryptionFailed("App.Secret").Code.Should().Be(SettingErrorCodes.DecryptionFailed);
        _sut.VersionMismatch("Tenant").Code.Should().Be(SettingErrorCodes.VersionMismatch);
    }
}
