// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Permissions;
using Headless.Permissions.Testing;
using Headless.Testing.Tests;

namespace Tests.Testing;

public sealed class AlwaysAllowPermissionManagerTests : TestBase
{
    private readonly IPermissionDefinitionManager _definitionManager = Substitute.For<IPermissionDefinitionManager>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly AlwaysAllowPermissionManager _sut;

    public AlwaysAllowPermissionManagerTests()
    {
        _sut = new AlwaysAllowPermissionManager(_definitionManager);
    }

    [Fact]
    public async Task should_always_return_granted()
    {
        // given
        const string permissionName = "Any.Permission";

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            _currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Name.Should().Be(permissionName);
        result.IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task should_return_all_permissions_granted()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission1 = group.AddChild(Permission.FromRuntimeName("Permission1"));
        var permission2 = group.AddChild(Permission.FromRuntimeName("Permission2"));
        var permission3 = group.AddChild(Permission.FromRuntimeName("Permission3"));

        _definitionManager.GetPermissionsAsync(AbortToken).Returns([permission1, permission2, permission3]);

        // when
        var result = await _sut.GetAllAsync(_currentUser, cancellationToken: AbortToken);

        // then
        result.Should().HaveCount(3);
        result.Should().OnlyContain(r => r.IsGranted);
        result.Select(r => r.Name).Should().BeEquivalentTo(["Permission1", "Permission2", "Permission3"]);
    }

    [Fact]
    public async Task should_deduplicate_permissions_by_ordinal_name_in_get_all_and_is_granted()
    {
        // given
        var edit = Permission.FromRuntimeName("Orders.Edit");
        var duplicateEdit = Permission.FromRuntimeName("Orders.Edit");
        var lowerEdit = Permission.FromRuntimeName("orders.edit");
        Permission[] requested = [edit, duplicateEdit, lowerEdit];

        // when
        var all = await _sut.GetAllAsync(requested, _currentUser, cancellationToken: AbortToken);
        var granted = await _sut.IsGrantedAsync(_currentUser, requested, AbortToken);

        // then
        all.Select(r => r.Name).Should().Equal("Orders.Edit", "orders.edit");
        all.Should().OnlyContain(r => r.IsGranted);
        granted.Grants.Should().HaveCount(2);
        granted["Orders.Edit"].Should().BeTrue();
        granted["orders.edit"].Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_null_permissions_or_null_elements_in_get_all()
    {
        // when
        var nullCollection = () => _sut.GetAllAsync(null!, _currentUser, cancellationToken: AbortToken);
        var nullElement = () =>
            _sut.GetAllAsync(
                [Permission.FromRuntimeName("Orders.Edit"), null!],
                _currentUser,
                cancellationToken: AbortToken
            );

        // then
        await nullCollection.Should().ThrowAsync<ArgumentNullException>();
        await nullElement.Should().ThrowAsync<ArgumentException>();
    }
}
