// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;

namespace Tests.Models;

public sealed class PermissionDefinitionTests : TestBase
{
    [Fact]
    public void should_create_definition_with_name_only()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");

        // when
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // then
        permission.Name.Should().Be("TestPermission");
        permission.DisplayName.Should().Be("TestPermission");
        permission.IsEnabled.Should().BeTrue();
        permission.DependsOn.Should().BeEmpty();
        permission.IsSecurityCritical.Should().BeFalse();
    }

    [Fact]
    public void should_create_definition_with_custom_display_name()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");

        // when
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"), "Test Permission Display");

        // then
        permission.Name.Should().Be("TestPermission");
        permission.DisplayName.Should().Be("Test Permission Display");
    }

    [Fact]
    public void should_default_is_enabled_to_true()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");

        // when
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // then
        permission.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void should_create_definition_with_is_enabled_false()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");

        // when
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"), isEnabled: false);

        // then
        permission.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void should_throw_when_name_is_null()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");

        // when
        var action = () => group.AddChild(null!);

        // then
        action.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_empty_or_whitespace_name_and_display_name(string invalid)
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // when
        var addChildBlankName = () => group.AddChild(Permission.FromRuntimeName(invalid));
        var addChildBlankDisplayName = () => group.AddChild(Permission.FromRuntimeName("TestPermission2"), invalid);
        var setDisplayName = () => permission.DisplayName = invalid;
        var createBlankGroup = () => new PermissionGroupDefinition(invalid);
        var setGroupDisplayName = () => group.DisplayName = invalid;

        // then
        addChildBlankName.Should().Throw<ArgumentException>();
        addChildBlankDisplayName.Should().Throw<ArgumentException>();
        setDisplayName.Should().Throw<ArgumentException>();
        createBlankGroup.Should().Throw<ArgumentException>();
        setGroupDisplayName.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_throw_when_display_name_setter_is_null()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // when
        var action = () => permission.DisplayName = null!;

        // then
        action.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_add_child_permission()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var parent = group.AddChild(Permission.FromRuntimeName("ParentPermission"));

        // when
        var child = parent.AddChild(Permission.FromRuntimeName("ChildPermission"));

        // then
        parent.Children.Should().ContainSingle();
        parent.Children.Should().Contain(child);
    }

    [Fact]
    public void should_add_multiple_children()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var parent = group.AddChild(Permission.FromRuntimeName("ParentPermission"));

        // when
        var child1 = parent.AddChild(Permission.FromRuntimeName("Child1"));
        var child2 = parent.AddChild(Permission.FromRuntimeName("Child2"));
        var child3 = parent.AddChild(Permission.FromRuntimeName("Child3"));

        // then
        parent.Children.Should().HaveCount(3);
        parent.Children.Should().ContainInOrder(child1, child2, child3);
    }

    [Fact]
    public void should_set_parent_reference_on_child()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var parent = group.AddChild(Permission.FromRuntimeName("ParentPermission"));

        // when
        var child = parent.AddChild(Permission.FromRuntimeName("ChildPermission"));

        // then
        child.Parent.Should().Be(parent);
        parent.Parent.Should().BeNull();
    }

    [Fact]
    public void should_get_and_set_properties_via_indexer()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // when
        permission["CustomKey"] = "CustomValue";
        permission["IntKey"] = 42;

        // then
        permission["CustomKey"].Should().Be("CustomValue");
        permission["IntKey"].Should().Be(42);
        permission["NonExistent"].Should().BeNull();
    }

    [Fact]
    public void should_allow_adding_providers()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // when
        permission.Providers.Add("Provider1");
        permission.Providers.Add("Provider2");

        // then
        permission.Providers.Should().HaveCount(2);
        permission.Providers.Should().Contain("Provider1");
        permission.Providers.Should().Contain("Provider2");
    }

    [Fact]
    public void should_add_deduplicated_dependencies_in_order_and_chain_security_critical()
    {
        // given
        var group = new PermissionGroupDefinition("Orders");
        var permission = group.AddChild(Permission.FromRuntimeName("Orders.Refund"));

        // when
        var returned = permission
            .AddDependency(Permission.FromRuntimeName("Orders.View"))
            .AddDependencies(
                Permission.FromRuntimeName("Payments.View"),
                Permission.FromRuntimeName("Orders.View"),
                Permission.FromRuntimeName("orders.view")
            )
            .WithSecurityCritical();

        // then
        returned.Should().BeSameAs(permission);
        permission.DependsOn.Should().Equal("Orders.View", "Payments.View", "orders.view");
        permission.IsSecurityCritical.Should().BeTrue();

        permission.WithSecurityCritical(false).Should().BeSameAs(permission);
        permission.IsSecurityCritical.Should().BeFalse();
    }

    [Fact]
    public void should_remove_existing_dependency_and_ignore_absent_name()
    {
        // given
        var group = new PermissionGroupDefinition("Orders");
        var permission = group
            .AddChild(Permission.FromRuntimeName("Orders.Refund"))
            .AddDependencies(Permission.FromRuntimeName("Orders.View"), Permission.FromRuntimeName("Payments.View"));

        // when
        var returned = permission
            .RemoveDependency(Permission.FromRuntimeName("Orders.View"))
            .RemoveDependency(Permission.FromRuntimeName("Missing.Permission"));

        // then
        returned.Should().BeSameAs(permission);
        permission.DependsOn.Should().Equal("Payments.View");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_null_or_whitespace_dependency_names(string? invalidName)
    {
        // given
        var group = new PermissionGroupDefinition("Orders");
        var permission = group.AddChild(Permission.FromRuntimeName("Orders.Refund"));

        // when
        var addSingle = () => permission.AddDependency(Permission.FromRuntimeName(invalidName!));
        var addMany = () =>
            permission.AddDependencies(
                Permission.FromRuntimeName("Orders.View"),
                Permission.FromRuntimeName(invalidName!)
            );
        var remove = () => permission.RemoveDependency(Permission.FromRuntimeName(invalidName!));

        // then
        addSingle.Should().Throw<ArgumentException>();
        addMany.Should().Throw<ArgumentException>();
        remove.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_format_to_string_correctly()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));

        // when
        var result = permission.ToString();

        // then
        result.Should().Be("[PermissionDefinition TestPermission]");
    }
}
