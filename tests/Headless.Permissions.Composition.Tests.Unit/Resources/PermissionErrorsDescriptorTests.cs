// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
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
        someUndefined.Code.Should().Be(PermissionErrors.Codes.PermissionSomeNotDefined);
        someUndefined.Message.Should().Be("Some permissions are not defined.");

        _sut.SomePermissionsAreDisabled(["Orders.View"])
            .Code.Should()
            .Be(PermissionErrors.Codes.PermissionSomeDisabled);
        _sut.ProviderNotDefinedForSomePermissions(["Orders.View"], "Role")
            .Code.Should()
            .Be(PermissionErrors.Codes.PermissionProviderNotAllowedForSome);
        _sut.PermissionIsNotDefined("Orders.View").Code.Should().Be(PermissionErrors.Codes.PermissionNotDefined);
        _sut.PermissionDisabled("Orders.View").Code.Should().Be(PermissionErrors.Codes.PermissionDisabled);
        _sut.PermissionsProviderNotFound("Role").Code.Should().Be(PermissionErrors.Codes.PermissionProviderNotFound);
        _sut.PermissionProviderNotDefined("Orders.View", "Role")
            .Code.Should()
            .Be(PermissionErrors.Codes.PermissionProviderNotAllowed);
        _sut.VersionMismatch("Role").Code.Should().Be(PermissionErrors.Codes.PermissionVersionMismatch);
    }

    [Fact]
    public void should_send_permission_and_provider_names_as_params()
    {
        string[] names = ["Orders.View"];

        _sut.SomePermissionsAreNotDefined(names).Params!["permissionNames"].Should().BeSameAs(names);
        _sut.SomePermissionsAreDisabled(names).Params!["permissionNames"].Should().BeSameAs(names);
        _sut.VersionMismatch("Role").Params!["providerName"].Should().Be("Role");

        var notAllowed = _sut.ProviderNotDefinedForSomePermissions(names, "Role");
        notAllowed.Message.Should().Be("The provider 'Role' is not defined for some permissions.");
        notAllowed.Params!["permissionNames"].Should().BeSameAs(names);
        notAllowed.Params!["providerName"].Should().Be("Role");
    }
}
