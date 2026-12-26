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
        await _permissionManager.GrantToRoleAsync(_View, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(_View, PermissionGrantProviderNames.Role, roleName, isGranted: true, AbortToken);
    }

    [Fact]
    public async Task should_revoke_from_role()
    {
        // given
        const string roleName = "Admin";

        // when
        await _permissionManager.RevokeFromRoleAsync(_View, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(_View, PermissionGrantProviderNames.Role, roleName, isGranted: false, AbortToken);
    }

    [Fact]
    public async Task should_grant_to_user()
    {
        // given
        const string userId = "user-123";

        // when
        await _permissionManager.GrantToUserAsync(_View, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(_View, PermissionGrantProviderNames.User, userId, isGranted: true, AbortToken);
    }

    [Fact]
    public async Task should_revoke_from_user()
    {
        // given
        const string userId = "user-123";

        // when
        await _permissionManager.RevokeFromUserAsync(_View, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(_View, PermissionGrantProviderNames.User, userId, isGranted: false, AbortToken);
    }

    [Fact]
    public async Task should_unset_for_user()
    {
        // given
        const string userId = "user-123";

        // when
        await _permissionManager.UnsetForUserAsync(_View, userId, AbortToken);

        // then
        await _permissionManager.Received(1).UnsetAsync(_View, PermissionGrantProviderNames.User, userId, AbortToken);
    }

    [Fact]
    public async Task should_unset_for_role()
    {
        // given
        const string roleName = "Admin";

        // when
        await _permissionManager.UnsetForRoleAsync(_View, roleName, AbortToken);

        // then
        await _permissionManager.Received(1).UnsetAsync(_View, PermissionGrantProviderNames.Role, roleName, AbortToken);
    }

    [Fact]
    public async Task should_set_grant_revoke_and_unset_batch_for_user()
    {
        // given
        Permission[] permissions = [_View, _Edit];
        const string userId = "user-123";

        // when
        await _permissionManager.SetToUserAsync(permissions, userId, isGranted: true, AbortToken);
        await _permissionManager.SetToUserAsync(permissions, userId, isGranted: false, AbortToken);
        await _permissionManager.GrantToUserAsync(permissions, userId, AbortToken);
        await _permissionManager.RevokeFromUserAsync(permissions, userId, AbortToken);
        await _permissionManager.UnsetForUserAsync(permissions, userId, AbortToken);

        // then
        await _permissionManager
            .Received(2)
            .SetAsync(permissions, PermissionGrantProviderNames.User, userId, isGranted: true, AbortToken);
        await _permissionManager
            .Received(2)
            .SetAsync(permissions, PermissionGrantProviderNames.User, userId, isGranted: false, AbortToken);
        await _permissionManager
            .Received(1)
            .UnsetAsync(permissions, PermissionGrantProviderNames.User, userId, AbortToken);
    }

    [Fact]
    public async Task should_set_grant_revoke_and_unset_batch_for_role()
    {
        // given
        Permission[] permissions = [_View, _Edit];
        const string roleName = "Admin";

        // when
        await _permissionManager.SetToRoleAsync(permissions, roleName, isGranted: true, AbortToken);
        await _permissionManager.SetToRoleAsync(permissions, roleName, isGranted: false, AbortToken);
        await _permissionManager.GrantToRoleAsync(permissions, roleName, AbortToken);
        await _permissionManager.RevokeFromRoleAsync(permissions, roleName, AbortToken);
        await _permissionManager.UnsetForRoleAsync(permissions, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(2)
            .SetAsync(permissions, PermissionGrantProviderNames.Role, roleName, isGranted: true, AbortToken);
        await _permissionManager
            .Received(2)
            .SetAsync(permissions, PermissionGrantProviderNames.Role, roleName, isGranted: false, AbortToken);
        await _permissionManager
            .Received(1)
            .UnsetAsync(permissions, PermissionGrantProviderNames.Role, roleName, AbortToken);
    }
}
