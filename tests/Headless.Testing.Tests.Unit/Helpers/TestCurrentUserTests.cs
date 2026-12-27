// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Primitives;
using Headless.Security;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Helpers;

public sealed class TestCurrentUserTests : TestBase
{
    [Fact]
    public void should_hide_identity_and_roles_when_not_authenticated()
    {
        var user = new TestCurrentUser
        {
            IsAuthenticated = false,
            UserId = new UserId("user-1"),
            AccountId = new AccountId("acct-1"),
            AccountType = "user",
            WritableRoles = { "Admin" },
        };

        user.IsAuthenticated.Should().BeFalse();
        user.UserId.Should().BeNull();
        user.AccountId.Should().BeNull();
        user.AccountType.Should().BeNull();
        user.Roles.Should().BeEmpty();
        (user.Principal.Identity?.IsAuthenticated ?? false).Should().BeFalse();
    }

    [Fact]
    public void should_expose_matching_principal_claims_when_configured_via_properties()
    {
        ICurrentUser user = new TestCurrentUser
        {
            IsAuthenticated = true,
            UserId = new UserId("user-42"),
            AccountId = new AccountId("acct-9"),
            AccountType = "service",
            WritableRoles = { "Admin", "Auditor" },
        };

        user.IsAuthenticated.Should().BeTrue();
        user.UserId.Should().Be(new UserId("user-42"));
        user.AccountId.Should().Be(new AccountId("acct-9"));
        user.AccountType.Should().Be("service");
        user.Roles.Should().BeEquivalentTo(["Admin", "Auditor"]);
        user.Principal.Should().NotBeNull();
        user.Principal!.Identity!.IsAuthenticated.Should().BeTrue();
        user.FindClaim(UserClaimTypes.UserId)!.Value.Should().Be("user-42");
        user.FindClaim(UserClaimTypes.AccountId)!.Value.Should().Be("acct-9");
        user.FindClaim(UserClaimTypes.AccountType)!.Value.Should().Be("service");
        user.FindClaims(UserClaimTypes.Roles).Select(c => c.Value).Should().BeEquivalentTo(["Admin", "Auditor"]);
    }

    [Fact]
    public void should_derive_authentication_and_identity_from_assigned_principal()
    {
        var principal = TenantWorld.CreatePrincipal("tenant-a", userId: "user-77");
        ICurrentUser user = new TestCurrentUser { Principal = principal };

        user.IsAuthenticated.Should().BeTrue();
        user.UserId.Should().Be(new UserId("user-77"));
        user.FindClaim(UserClaimTypes.TenantId)!.Value.Should().Be("tenant-a");
        user.FindClaim(UserClaimTypes.UserId)!.Value.Should().Be("user-77");
    }
}
