// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;

namespace Tests.Grants;

public sealed class PermissionManagerExtensionsTests : TestBase
{
    private readonly IPermissionManager _permissionManager = Substitute.For<IPermissionManager>();

    [Fact]
    public async Task should_grant_to_role()
    {
        // given
        const string permissionName = "TestPermission";
        const string roleName = "Admin";

        // when
        await _permissionManager.GrantToRoleAsync(permissionName, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(permissionName, PermissionGrantProviderNames.Role, roleName, isGranted: true, AbortToken);
    }

    [Fact]
    public async Task should_revoke_from_role()
    {
        // given
        const string permissionName = "TestPermission";
        const string roleName = "Admin";

        // when
        await _permissionManager.RevokeFromRoleAsync(permissionName, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(permissionName, PermissionGrantProviderNames.Role, roleName, isGranted: false, AbortToken);
    }

    [Fact]
    public async Task should_grant_to_user()
    {
        // given
        const string permissionName = "TestPermission";
        const string userId = "user-123";

        // when
        await _permissionManager.GrantToUserAsync(permissionName, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(permissionName, PermissionGrantProviderNames.User, userId, isGranted: true, AbortToken);
    }

    [Fact]
    public async Task should_revoke_from_user()
    {
        // given
        const string permissionName = "TestPermission";
        const string userId = "user-123";

        // when
        await _permissionManager.RevokeFromUserAsync(permissionName, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .SetAsync(permissionName, PermissionGrantProviderNames.User, userId, isGranted: false, AbortToken);
    }

    [Fact]
    public async Task should_unset_for_user()
    {
        // given
        const string permissionName = "TestPermission";
        const string userId = "user-123";

        // when
        await _permissionManager.UnsetForUserAsync(permissionName, userId, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .UnsetAsync(permissionName, PermissionGrantProviderNames.User, userId, AbortToken);
    }

    [Fact]
    public async Task should_unset_for_role()
    {
        // given
        const string permissionName = "TestPermission";
        const string roleName = "Admin";

        // when
        await _permissionManager.UnsetForRoleAsync(permissionName, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .UnsetAsync(permissionName, PermissionGrantProviderNames.Role, roleName, AbortToken);
    }

    [Fact]
    public async Task should_set_grant_revoke_and_unset_batch_for_user()
    {
        // given
        string[] permissionNames = ["Orders.View", "Orders.Edit"];
        const string userId = "user-123";

        // when
        await _permissionManager.SetToUserAsync(permissionNames, userId, isGranted: true, AbortToken);
        await _permissionManager.SetToUserAsync(permissionNames, userId, isGranted: false, AbortToken);
        await _permissionManager.GrantToUserAsync(permissionNames, userId, AbortToken);
        await _permissionManager.RevokeFromUserAsync(permissionNames, userId, AbortToken);
        await _permissionManager.UnsetForUserAsync(permissionNames, userId, AbortToken);

        // then
        await _permissionManager
            .Received(2)
            .SetAsync(permissionNames, PermissionGrantProviderNames.User, userId, isGranted: true, AbortToken);
        await _permissionManager
            .Received(2)
            .SetAsync(permissionNames, PermissionGrantProviderNames.User, userId, isGranted: false, AbortToken);
        await _permissionManager
            .Received(1)
            .UnsetAsync(permissionNames, PermissionGrantProviderNames.User, userId, AbortToken);
    }

    [Fact]
    public async Task should_set_grant_revoke_and_unset_batch_for_role()
    {
        // given
        string[] permissionNames = ["Orders.View", "Orders.Edit"];
        const string roleName = "Admin";

        // when
        await _permissionManager.SetToRoleAsync(permissionNames, roleName, isGranted: true, AbortToken);
        await _permissionManager.SetToRoleAsync(permissionNames, roleName, isGranted: false, AbortToken);
        await _permissionManager.GrantToRoleAsync(permissionNames, roleName, AbortToken);
        await _permissionManager.RevokeFromRoleAsync(permissionNames, roleName, AbortToken);
        await _permissionManager.UnsetForRoleAsync(permissionNames, roleName, AbortToken);

        // then
        await _permissionManager
            .Received(2)
            .SetAsync(permissionNames, PermissionGrantProviderNames.Role, roleName, isGranted: true, AbortToken);
        await _permissionManager
            .Received(2)
            .SetAsync(permissionNames, PermissionGrantProviderNames.Role, roleName, isGranted: false, AbortToken);
        await _permissionManager
            .Received(1)
            .UnsetAsync(permissionNames, PermissionGrantProviderNames.Role, roleName, AbortToken);
    }
}
