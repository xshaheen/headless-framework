// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Permissions;
using Headless.Permissions.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Grants;

public sealed class UnitOfWorkPermissionsTests : TestBase
{
    private readonly IUnitOfWorkPermissions _feature = Substitute.For<IUnitOfWorkPermissions>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();

    public UnitOfWorkPermissionsTests()
    {
        _unit
            .GetOrAdd(
                Arg.Any<IUnitOfWorkPermissions>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkPermissions, UnitOfWorkPermissions>>()
            )
            .Returns(call =>
                call.Arg<Func<IUnitOfWork, IUnitOfWorkPermissions, UnitOfWorkPermissions>>()(
                    _unit,
                    call.Arg<IUnitOfWorkPermissions>()
                )
            );
    }

    [Fact]
    public async Task should_bind_every_write_to_the_unit_it_was_read_from()
    {
        // given
        _unit.GetFeature<IUnitOfWorkPermissions>().Returns(_feature);
        var permissions = _unit.Permissions;
        string[] names = ["Users.Create", "Users.Delete"];

        // when
        await permissions.SetAsync("Users.Update", "Role", "admin", true, AbortToken);
        await permissions.SetAsync(names, "Role", "admin", false, AbortToken);
        await permissions.UnsetAsync("Users.Update", "Role", "admin", AbortToken);
        await permissions.UnsetAsync(names, "Role", "admin", AbortToken);
        await permissions.DeleteAsync("Role", "admin", AbortToken);
        await permissions.GrantToUserAsync("Users.Create", "u1", AbortToken);
        await permissions.RevokeFromUserAsync("Users.Create", "u1", AbortToken);
        await permissions.UnsetForUserAsync("Users.Create", "u1", AbortToken);
        await permissions.GrantToRoleAsync("Users.Create", "admin", AbortToken);
        await permissions.RevokeFromRoleAsync("Users.Create", "admin", AbortToken);
        await permissions.UnsetForRoleAsync("Users.Create", "admin", AbortToken);

        // then
        await _feature.Received(1).SetAsync(_unit, "Users.Update", "Role", "admin", true, AbortToken);
        await _feature.Received(1).SetAsync(_unit, names, "Role", "admin", false, AbortToken);
        await _feature.Received(1).UnsetAsync(_unit, "Users.Update", "Role", "admin", AbortToken);
        await _feature.Received(1).UnsetAsync(_unit, names, "Role", "admin", AbortToken);
        await _feature.Received(1).DeleteAsync(_unit, "Role", "admin", AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, "Users.Create", PermissionGrantProviderNames.User, "u1", true, AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, "Users.Create", PermissionGrantProviderNames.User, "u1", false, AbortToken);
        await _feature
            .Received(1)
            .UnsetAsync(_unit, "Users.Create", PermissionGrantProviderNames.User, "u1", AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, "Users.Create", PermissionGrantProviderNames.Role, "admin", true, AbortToken);
        await _feature
            .Received(1)
            .SetAsync(_unit, "Users.Create", PermissionGrantProviderNames.Role, "admin", false, AbortToken);
        await _feature
            .Received(1)
            .UnsetAsync(_unit, "Users.Create", PermissionGrantProviderNames.Role, "admin", AbortToken);
    }

    [Fact]
    public async Task should_throw_not_supported_from_default_unset_interface_members()
    {
        IUnitOfWorkPermissions uowPermissions = new MinimalUnitOfWorkPermissions();
        IPermissionManager manager = new MinimalPermissionManager();
        var alwaysAllow = new AlwaysAllowPermissionManager(Substitute.For<IPermissionDefinitionManager>());

        var uowSingle = () => uowPermissions.UnsetAsync(_unit, "Users.Create", "Role", "admin", AbortToken);
        var uowBatch = () => uowPermissions.UnsetAsync(_unit, ["Users.Create"], "Role", "admin", AbortToken);
        var mgrSingle = () => manager.UnsetAsync("Users.Create", "Role", "admin", AbortToken);
        var mgrBatch = () => manager.UnsetAsync(["Users.Create"], "Role", "admin", AbortToken);

        await uowSingle.Should().ThrowAsync<NotSupportedException>();
        await uowBatch.Should().ThrowAsync<NotSupportedException>();
        await mgrSingle.Should().ThrowAsync<NotSupportedException>();
        await mgrBatch.Should().ThrowAsync<NotSupportedException>();

        await alwaysAllow.UnsetAsync("Users.Create", "Role", "admin", AbortToken);
        await alwaysAllow.UnsetAsync(["Users.Create"], "Role", "admin", AbortToken);
    }

    private sealed class MinimalUnitOfWorkPermissions : IUnitOfWorkPermissions
    {
        public Task SetAsync(
            IUnitOfWork unitOfWork,
            string permissionName,
            string providerName,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task SetAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyCollection<string> permissionNames,
            string providerName,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task DeleteAsync(
            IUnitOfWork unitOfWork,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;
    }

    private sealed class MinimalPermissionManager : IPermissionManager
    {
        public Task<GrantedPermissionResult> GetAsync(
            string permissionName,
            ICurrentUser currentUser,
            string? providerName = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
            ICurrentUser currentUser,
            string? providerName = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
            IReadOnlyCollection<string> permissionNames,
            ICurrentUser currentUser,
            string? providerName = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<VersionedPermissionGrants> GetVersionedAsync(
            IReadOnlyCollection<string> permissionNames,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<string> SetVersionedAsync(
            IReadOnlyDictionary<string, bool?> grants,
            string providerName,
            string providerKey,
            string version,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task SetAsync(
            string permissionName,
            string providerName,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task SetAsync(
            IReadOnlyCollection<string> permissionNames,
            string providerName,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task DeleteAsync(
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;
    }

    [Fact]
    public void should_name_the_registration_when_permissions_are_not_registered()
    {
        // given
        _unit.GetFeature<IUnitOfWorkPermissions>().Returns((IUnitOfWorkPermissions?)null);

        // when
        var act = () => _unit.Permissions;

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*AddHeadlessPermissions*");
    }
}
