// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions.Resources;
using Headless.Testing.Tests;

namespace Tests.Resources;

public sealed class PermissionErrorsDescriptorTests : TestBase
{
    private readonly DefaultPermissionErrorsDescriptor _sut = new();

    [Fact]
    public void should_emit_unified_g_error_codes_from_permission_error_codes()
    {
        var someUndefined = _sut.SomePermissionsAreNotDefined(["Orders.View"]);
        someUndefined.Code.Should().Be(PermissionErrorCodes.SomeNotDefined);
        someUndefined.Description.Should().Be("Some permissions are not defined.");

        _sut.SomePermissionsAreDisabled(["Orders.View"]).Code.Should().Be(PermissionErrorCodes.SomeDisabled);
        _sut.ProviderNotDefinedForSomePermissions(["Orders.View"], "Role")
            .Code.Should()
            .Be(PermissionErrorCodes.ProviderNotAllowedForSome);
        _sut.PermissionIsNotDefined("Orders.View").Code.Should().Be(PermissionErrorCodes.NotDefined);
        _sut.PermissionDisabled("Orders.View").Code.Should().Be(PermissionErrorCodes.Disabled);
        _sut.PermissionsProviderNotFound("Role").Code.Should().Be(PermissionErrorCodes.ProviderNotFound);
        _sut.PermissionProviderNotDefined("Orders.View", "Role")
            .Code.Should()
            .Be(PermissionErrorCodes.ProviderNotAllowed);
        _sut.VersionMismatch("Role").Code.Should().Be(PermissionErrorCodes.VersionMismatch);
    }
}
