// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
        var states = new Dictionary<string, bool?>(StringComparer.Ordinal) { ["Users.Create"] = null };

        // when
        await permissions.SetAsync(Permission.FromRuntimeName("Users.Update"), "Role", "admin", true, AbortToken);
        await permissions.SetAsync([.. names.Select(Permission.FromRuntimeName)], "Role", "admin", false, AbortToken);
        await permissions.UnsetAsync(Permission.FromRuntimeName("Users.Update"), "Role", "admin", AbortToken);
        await permissions.UnsetAsync([.. names.Select(Permission.FromRuntimeName)], "Role", "admin", AbortToken);
        await permissions.SetVersionedAsync(states, "Role", "admin", "v1", AbortToken);
        await permissions.DeleteAsync("Role", "admin", AbortToken);
        await permissions.GrantToUserAsync(Permission.FromRuntimeName("Users.Create"), "u1", AbortToken);
        await permissions.RevokeFromUserAsync(Permission.FromRuntimeName("Users.Create"), "u1", AbortToken);
        await permissions.UnsetForUserAsync(Permission.FromRuntimeName("Users.Create"), "u1", AbortToken);
        await permissions.GrantToRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        await permissions.RevokeFromRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);
        await permissions.UnsetForRoleAsync(Permission.FromRuntimeName("Users.Create"), "admin", AbortToken);

        // then
        await _feature.Received(1).SetAsync(_unit, "Users.Update", "Role", "admin", true, AbortToken);
        await _feature
            .Received(1)
            .SetAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<string>>(x => x.SequenceEqual(names)),
                "Role",
                "admin",
                false,
                AbortToken
            );
        await _feature.Received(1).UnsetAsync(_unit, "Users.Update", "Role", "admin", AbortToken);
        await _feature
            .Received(1)
            .UnsetAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<string>>(x => x.SequenceEqual(names)),
                "Role",
                "admin",
                AbortToken
            );
        await _feature.Received(1).SetVersionedAsync(_unit, states, "Role", "admin", "v1", AbortToken);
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
    public async Task should_complete_unset_without_effect_on_the_always_allow_manager()
    {
        var alwaysAllow = new AlwaysAllowPermissionManager(Substitute.For<IPermissionDefinitionManager>());

        var single = () =>
            alwaysAllow.UnsetAndCommitAsync(Permission.FromRuntimeName("Users.Create"), "Role", "admin", AbortToken);
        var batch = () =>
            alwaysAllow.UnsetAndCommitAsync([Permission.FromRuntimeName("Users.Create")], "Role", "admin", AbortToken);

        await single.Should().NotThrowAsync();
        await batch.Should().NotThrowAsync();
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
