// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;

namespace Tests.Grants;

public sealed class PermissionManagerExtensionsTests : TestBase
{
    private static readonly Permission _View = new("Orders.View");
    private static readonly Permission _Edit = new("Orders.Edit");

    private readonly IPermissionManager _permissionManager = Substitute.For<IPermissionManager>();

    [Fact]
    public async Task should_grant_to_role()
    {
        // given
        const string roleName = "Admin";

        // when
        await _permissionManager.GrantToRoleAndCommitAsync(_View, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAndCommitAsync(_View, PermissionGrantProviderNames.Role, roleName, isGranted: true, AbortToken);
    }

    [Fact]
    public async Task should_revoke_from_role()
    {
        // given
        const string roleName = "Admin";

        // when
        await _permissionManager.RevokeFromRoleAndCommitAsync(_View, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAndCommitAsync(_View, PermissionGrantProviderNames.Role, roleName, isGranted: false, AbortToken);
    }

    [Fact]
    public async Task should_grant_to_user()
    {
        // given
        const string userId = "user-123";

        // when
        await _permissionManager.GrantToUserAndCommitAsync(_View, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAndCommitAsync(_View, PermissionGrantProviderNames.User, userId, isGranted: true, AbortToken);
    }

    [Fact]
    public async Task should_revoke_from_user()
    {
        // given
        const string userId = "user-123";

        // when
        await _permissionManager.RevokeFromUserAndCommitAsync(_View, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAndCommitAsync(_View, PermissionGrantProviderNames.User, userId, isGranted: false, AbortToken);
    }

    [Fact]
    public async Task should_unset_for_user()
    {
        // given
        const string userId = "user-123";

        // when
        await _permissionManager.UnsetForUserAndCommitAsync(_View, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .UnsetAndCommitAsync(_View, PermissionGrantProviderNames.User, userId, AbortToken);
    }

    [Fact]
    public async Task should_unset_for_role()
    {
        // given
        const string roleName = "Admin";

        // when
        await _permissionManager.UnsetForRoleAndCommitAsync(_View, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .UnsetAndCommitAsync(_View, PermissionGrantProviderNames.Role, roleName, AbortToken);
    }

    [Fact]
    public async Task should_set_grant_revoke_and_unset_batch_for_user()
    {
        // given
        Permission[] permissions = [_View, _Edit];
        const string userId = "user-123";

        // when
        await _permissionManager.SetToUserAndCommitAsync(permissions, userId, isGranted: true, AbortToken);
        await _permissionManager.SetToUserAndCommitAsync(permissions, userId, isGranted: false, AbortToken);
        await _permissionManager.GrantToUserAndCommitAsync(permissions, userId, AbortToken);
        await _permissionManager.RevokeFromUserAndCommitAsync(permissions, userId, AbortToken);
        await _permissionManager.UnsetForUserAndCommitAsync(permissions, userId, AbortToken);

        // then
        await _permissionManager
            .Received(2)
            .SetAndCommitAsync(permissions, PermissionGrantProviderNames.User, userId, isGranted: true, AbortToken);
        await _permissionManager
            .Received(2)
            .SetAndCommitAsync(permissions, PermissionGrantProviderNames.User, userId, isGranted: false, AbortToken);
        await _permissionManager
            .Received(1)
            .UnsetAndCommitAsync(permissions, PermissionGrantProviderNames.User, userId, AbortToken);
    }

    [Fact]
    public async Task should_set_grant_revoke_and_unset_batch_for_role()
    {
        // given
        Permission[] permissions = [_View, _Edit];
        const string roleName = "Admin";

        // when
        await _permissionManager.SetToRoleAndCommitAsync(permissions, roleName, isGranted: true, AbortToken);
        await _permissionManager.SetToRoleAndCommitAsync(permissions, roleName, isGranted: false, AbortToken);
        await _permissionManager.GrantToRoleAndCommitAsync(permissions, roleName, AbortToken);
        await _permissionManager.RevokeFromRoleAndCommitAsync(permissions, roleName, AbortToken);
        await _permissionManager.UnsetForRoleAndCommitAsync(permissions, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(2)
            .SetAndCommitAsync(permissions, PermissionGrantProviderNames.Role, roleName, isGranted: true, AbortToken);
        await _permissionManager
            .Received(2)
            .SetAndCommitAsync(permissions, PermissionGrantProviderNames.Role, roleName, isGranted: false, AbortToken);
        await _permissionManager
            .Received(1)
            .UnsetAndCommitAsync(permissions, PermissionGrantProviderNames.Role, roleName, AbortToken);
    }
}
