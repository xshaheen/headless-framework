// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Permissions.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Grants;

public sealed class UnitOfWorkPermissionsTests : TestBase
{
    private static readonly Permission _Create = new("Users.Create");
    private static readonly Permission _Update = new("Users.Update");
    private static readonly Permission _Delete = new("Users.Delete");
    private static readonly Permission[] _Both = [_Create, _Delete];

    private static readonly (string Provider, string Key)[] _Subjects =
    [
        (PermissionGrantProviderNames.User, "u1"),
        (PermissionGrantProviderNames.Role, "admin"),
    ];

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
        var states = new Dictionary<string, bool?>(StringComparer.Ordinal) { ["Users.Create"] = null };

        // when
        await permissions.SetAsync(_Update, "Role", "admin", true, AbortToken);
        await permissions.SetAsync(_Both, "Role", "admin", false, AbortToken);
        await permissions.UnsetAsync(_Update, "Role", "admin", AbortToken);
        await permissions.UnsetAsync(_Both, "Role", "admin", AbortToken);
        await permissions.SetVersionedAsync(states, "Role", "admin", "v1", AbortToken);
        await permissions.DeleteAsync("Role", "admin", AbortToken);

        // then
        await _feature.Received(1).SetAsync(_unit, _Update, "Role", "admin", true, AbortToken);
        await _feature.Received(1).SetAsync(_unit, _Both, "Role", "admin", false, AbortToken);
        await _feature.Received(1).UnsetAsync(_unit, _Update, "Role", "admin", AbortToken);
        await _feature.Received(1).UnsetAsync(_unit, _Both, "Role", "admin", AbortToken);
        await _feature.Received(1).SetVersionedAsync(_unit, states, "Role", "admin", "v1", AbortToken);
        await _feature.Received(1).DeleteAsync(_unit, "Role", "admin", AbortToken);
    }

    [Fact]
    public async Task should_write_one_and_several_permissions_for_a_user_and_a_role()
    {
        // given
        _unit.GetFeature<IUnitOfWorkPermissions>().Returns(_feature);
        var permissions = _unit.Permissions;

        // when
        await permissions.GrantToUserAsync(_Create, "u1", AbortToken);
        await permissions.GrantToUserAsync(_Both, "u1", AbortToken);
        await permissions.RevokeFromUserAsync(_Create, "u1", AbortToken);
        await permissions.RevokeFromUserAsync(_Both, "u1", AbortToken);
        await permissions.UnsetForUserAsync(_Create, "u1", AbortToken);
        await permissions.UnsetForUserAsync(_Both, "u1", AbortToken);
        await permissions.GrantToRoleAsync(_Create, "admin", AbortToken);
        await permissions.GrantToRoleAsync(_Both, "admin", AbortToken);
        await permissions.RevokeFromRoleAsync(_Create, "admin", AbortToken);
        await permissions.RevokeFromRoleAsync(_Both, "admin", AbortToken);
        await permissions.UnsetForRoleAsync(_Create, "admin", AbortToken);
        await permissions.UnsetForRoleAsync(_Both, "admin", AbortToken);

        // then
        foreach (var (provider, key) in _Subjects)
        {
            await _feature.Received(1).SetAsync(_unit, _Create, provider, key, true, AbortToken);
            await _feature.Received(1).SetAsync(_unit, _Both, provider, key, true, AbortToken);
            await _feature.Received(1).SetAsync(_unit, _Create, provider, key, false, AbortToken);
            await _feature.Received(1).SetAsync(_unit, _Both, provider, key, false, AbortToken);
            await _feature.Received(1).UnsetAsync(_unit, _Create, provider, key, AbortToken);
            await _feature.Received(1).UnsetAsync(_unit, _Both, provider, key, AbortToken);
        }
    }

    [Fact]
    public async Task should_refuse_a_null_user_id_or_role_name()
    {
        // given
        _unit.GetFeature<IUnitOfWorkPermissions>().Returns(_feature);
        var permissions = _unit.Permissions;
        Func<Task>[] writes =
        [
            () => permissions.GrantToUserAsync(_Create, null!, AbortToken),
            () => permissions.GrantToUserAsync(_Both, null!, AbortToken),
            () => permissions.RevokeFromUserAsync(_Create, null!, AbortToken),
            () => permissions.RevokeFromUserAsync(_Both, null!, AbortToken),
            () => permissions.UnsetForUserAsync(_Create, null!, AbortToken),
            () => permissions.UnsetForUserAsync(_Both, null!, AbortToken),
            () => permissions.GrantToRoleAsync(_Create, null!, AbortToken),
            () => permissions.GrantToRoleAsync(_Both, null!, AbortToken),
            () => permissions.RevokeFromRoleAsync(_Create, null!, AbortToken),
            () => permissions.RevokeFromRoleAsync(_Both, null!, AbortToken),
            () => permissions.UnsetForRoleAsync(_Create, null!, AbortToken),
            () => permissions.UnsetForRoleAsync(_Both, null!, AbortToken),
        ];

        // when & then
        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<ArgumentNullException>();
        }

        _feature.ReceivedCalls().Should().BeEmpty();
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
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*AddHeadlessPermissions*UsePostgreSql, UseSqlServer, or UseSqlite.*")
            .Which.Message.Should()
            .NotContain("UseEntityFramework");
    }
}
