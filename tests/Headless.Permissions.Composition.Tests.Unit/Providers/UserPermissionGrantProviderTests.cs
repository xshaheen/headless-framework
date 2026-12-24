// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Permissions;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests.Providers;

public sealed class UserPermissionGrantProviderTests : TestBase
{
    private readonly IPermissionGrantStore _grantStore;
    private readonly UserPermissionGrantProvider _sut;

    public UserPermissionGrantProviderTests()
    {
        _grantStore = Substitute.For<IPermissionGrantStore>();
        _sut = new UserPermissionGrantProvider(_grantStore);
    }

    [Fact]
    public async Task should_check_permission_by_user_id()
    {
        // given
        var userId = new UserId("test-user-123");
        var permission = _CreatePermission("Users.Create");
        var currentUser = _CreateCurrentUser(userId);

        _grantStore
            .IsGrantedAsync(
                Arg.Any<IReadOnlyList<string>>(),
                PermissionGrantProviderNames.User,
                userId.ToString(),
                AbortToken
            )
            .Returns(
                new Dictionary<string, PermissionGrantStatus>(StringComparer.Ordinal)
                {
                    ["Users.Create"] = PermissionGrantStatus.Granted,
                }
            );

        // when
        var result = await _sut.CheckAsync([permission], currentUser, AbortToken);

        // then
        result["Users.Create"].Status.Should().Be(PermissionGrantStatus.Granted);
        result["Users.Create"].ProviderKeys.Should().Contain(userId.ToString());
    }

    [Theory]
    [InlineData("test-user-123")]
    [InlineData(null)]
    public async Task should_return_one_status_per_name_when_permissions_repeat(string? userId)
    {
        // given
        var permission = _CreatePermission("Users.Create");
        var currentUser = _CreateCurrentUser(userId is null ? null : new UserId(userId));
        _grantStore
            .IsGrantedAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), AbortToken)
            .Returns(new Dictionary<string, PermissionGrantStatus>(StringComparer.Ordinal));

        // when
        var result = await _sut.CheckAsync([permission, permission], currentUser, AbortToken);

        // then
        result.Statuses.Should().ContainSingle().Which.Key.Should().Be("Users.Create");
    }

    [Fact]
    public async Task should_return_undefined_for_unauthenticated_user()
    {
        // given
        var permission = _CreatePermission("Users.Create");
        var currentUser = _CreateCurrentUser(userId: null);

        // when
        var result = await _sut.CheckAsync([permission], currentUser, AbortToken);

        // then
        result["Users.Create"].Status.Should().Be(PermissionGrantStatus.Undefined);
    }

    [Fact]
    public async Task should_return_grant_status_from_store()
    {
        // given
        var userId = new UserId("test-user-123");
        var permission1 = _CreatePermission("Users.Create");
        var permission2 = _CreatePermission("Users.Delete");
        var currentUser = _CreateCurrentUser(userId);

        _grantStore
            .IsGrantedAsync(
                Arg.Any<IReadOnlyList<string>>(),
                PermissionGrantProviderNames.User,
                userId.ToString(),
                AbortToken
            )
            .Returns(
                new Dictionary<string, PermissionGrantStatus>(StringComparer.Ordinal)
                {
                    ["Users.Create"] = PermissionGrantStatus.Granted,
                    ["Users.Delete"] = PermissionGrantStatus.Prohibited,
                }
            );

        // when
        var result = await _sut.CheckAsync([permission1, permission2], currentUser, AbortToken);

        // then
        result["Users.Create"].Status.Should().Be(PermissionGrantStatus.Granted);
        result["Users.Delete"].Status.Should().Be(PermissionGrantStatus.Prohibited);
    }

    [Fact]
    public async Task should_return_undefined_when_permission_not_in_store()
    {
        // given
        var userId = new UserId("test-user-123");
        var permission = _CreatePermission("Users.Create");
        var currentUser = _CreateCurrentUser(userId);

        _grantStore
            .IsGrantedAsync(
                Arg.Any<IReadOnlyList<string>>(),
                PermissionGrantProviderNames.User,
                userId.ToString(),
                AbortToken
            )
            .Returns(new Dictionary<string, PermissionGrantStatus>(StringComparer.Ordinal));

        // when
        var result = await _sut.CheckAsync([permission], currentUser, AbortToken);

        // then
        result["Users.Create"].Status.Should().Be(PermissionGrantStatus.Undefined);
    }

    private static PermissionDefinition _CreatePermission(string name)
    {
        var group = new PermissionGroupDefinition("TestGroup");
        return group.AddChild(name);
    }

    private static ICurrentUser _CreateCurrentUser(UserId? userId)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        user.Roles.Returns(new HashSet<string>(StringComparer.Ordinal));
        return user;
    }
}
