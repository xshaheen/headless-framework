// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Testing.Tests;

namespace Tests.Grants;

public sealed class PermissionGrantCacheItemTests : TestBase
{
    [Fact]
    public void should_calculate_cache_key_format()
    {
        // given
        const string name = "Users.Create";
        const string providerName = "RoleProvider";
        const string providerKey = "admin";

        // when
        var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey);

        // then
        PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(cacheKey).Should().Be(name);
    }

    [Fact]
    public void should_extract_permission_name_from_key()
    {
        // given
        var cacheKey = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "RoleProvider", "admin");

        // when
        var permissionName = PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(cacheKey);

        // then
        permissionName.Should().Be("Users.Create");
    }

    [Fact]
    public void should_distinguish_null_empty_and_delimiter_bearing_cache_keys()
    {
        // when
        var nullKey = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", null);
        var emptyKey = PermissionGrantCacheItem.CalculateCacheKey("Users.Create", "Role", "");
        var first = PermissionGrantCacheItem.CalculateCacheKey("Y", "Role", "r1,name:X");
        var second = PermissionGrantCacheItem.CalculateCacheKey("X,name:Y", "Role", "r1");

        // then
        nullKey.Should().NotBe(emptyKey);
        first.Should().NotBe(second);
        PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(nullKey).Should().Be("Users.Create");
        PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(emptyKey).Should().Be("Users.Create");
        PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(first).Should().Be("Y");
        PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(second).Should().Be("X,name:Y");
    }

    [Fact]
    public void should_return_null_for_invalid_key()
    {
        // given
        const string invalidKey = "invalid:cache:key:format";

        // when
        var permissionName = PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(invalidKey);

        // then
        permissionName.Should().BeNull();
        PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault("permissions:p-:k-,n3:foo").Should().BeNull();
    }
}
