// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;

namespace Tests.Models;

public sealed class PermissionGroupDefinitionTests : TestBase
{
    [Fact]
    public void should_create_group_with_name()
    {
        // when
        var group = new PermissionGroupDefinition("TestGroup");

        // then
        group.Name.Should().Be("TestGroup");
        group.DisplayName.Should().Be("TestGroup");
        group.Permissions.Should().BeEmpty();
    }

    [Fact]
    public void should_add_permission_to_group()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");

        // when
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"), "Test Permission Display");

        // then
        group.Permissions.Should().ContainSingle();
        group.Permissions.Should().Contain(permission);
        permission.Name.Should().Be("TestPermission");
    }

    [Fact]
    public void should_return_all_flat_permissions()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var parent1 = group.AddChild(Permission.FromRuntimeName("Parent1"));
        var child1 = parent1.AddChild(Permission.FromRuntimeName("Child1"));
        var child2 = parent1.AddChild(Permission.FromRuntimeName("Child2"));
        var grandChild = child1.AddChild(Permission.FromRuntimeName("GrandChild"));
        var parent2 = group.AddChild(Permission.FromRuntimeName("Parent2"));

        // when
        var flatPermissions = group.GetFlatPermissions();

        // then
        flatPermissions.Should().HaveCount(5);
        flatPermissions.Should().Contain(parent1);
        flatPermissions.Should().Contain(child1);
        flatPermissions.Should().Contain(child2);
        flatPermissions.Should().Contain(grandChild);
        flatPermissions.Should().Contain(parent2);
    }
}
