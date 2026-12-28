// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;

namespace Tests.Requirements;

public sealed class PermissionsRequirementTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_reject_an_empty_permission_list(bool requiresAll)
    {
        // An empty all-of set is vacuously satisfied, so it would authorize every caller.
        var act = () => new PermissionsRequirement([], requiresAll);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_a_null_permission_list()
    {
        var act = () => new PermissionsRequirement(null!, requiresAll: true);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_drop_duplicate_permission_names_keeping_first_order()
    {
        var requirement = new PermissionsRequirement(
            [
                Permission.FromRuntimeName("Orders.Edit"),
                Permission.FromRuntimeName("Orders.Create"),
                Permission.FromRuntimeName("Orders.Edit"),
            ],
            requiresAll: true
        );

        requirement.Permissions.Select(permission => permission.Name).Should().Equal("Orders.Edit", "Orders.Create");
        requirement.RequiresAll.Should().BeTrue();
    }

    [Fact]
    public void should_reject_null_permissions()
    {
        var single = static () => new PermissionRequirement(null!);
        var multi = static () =>
            new PermissionsRequirement([Permission.FromRuntimeName("Orders.Edit"), null!], requiresAll: false);

        single.Should().Throw<ArgumentNullException>();
        multi.Should().Throw<ArgumentException>();
    }
}
