// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Context;
using Headless.Security;
using UserId = Headless.Primitives.UserId;

namespace Tests;

public sealed class PrincipalCurrentUserTests
{
    [Fact]
    public void should_be_true_for_an_authenticated_identity_when_is_authenticated()
    {
        // given — a non-null authentication type makes ClaimsIdentity.IsAuthenticated true
        var principal = new ClaimsPrincipal(new ClaimsIdentity(authenticationType: "TestAuth"));
        var sut = new PrincipalCurrentUser(principal);

        // then
        sut.IsAuthenticated.Should().BeTrue();
    }

    [Fact]
    public void should_be_false_for_an_unauthenticated_identity_when_is_authenticated()
    {
        // given — no authentication type => ClaimsIdentity.IsAuthenticated is false
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var sut = new PrincipalCurrentUser(principal);

        // then
        sut.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void should_be_false_for_a_null_principal_when_is_authenticated()
    {
        // given
        var sut = new PrincipalCurrentUser(null);

        // then
        sut.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void should_not_expose_user_id_or_roles_when_unauthenticated_principal()
    {
        // given
        var userId = new UserId("user-123");

        var principal = new ClaimsPrincipal(
            new ClaimsIdentity([
                new Claim(UserClaimTypes.UserId, userId.ToString()),
                new Claim(UserClaimTypes.Roles, "admin"),
            ])
        );

        var sut = new PrincipalCurrentUser(principal);

        // then
        sut.IsAuthenticated.Should().BeFalse();
        sut.UserId.Should().BeNull();
        sut.Roles.Should().BeEmpty();
    }

    [Fact]
    public void should_return_the_same_identity_values_when_read_repeatedly()
    {
        // given
        var userId = new UserId("user-123");
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(
                [
                    new Claim(UserClaimTypes.UserId, userId.ToString()),
                    new Claim(UserClaimTypes.AccountId, "account-9"),
                    new Claim(UserClaimTypes.Roles, "admin"),
                ],
                "TestAuth"
            )
        );
        var sut = new PrincipalCurrentUser(principal);

        // when
        var firstRoles = sut.Roles;
        var firstUserId = sut.UserId;
        var firstAccountId = sut.AccountId;

        // then
        firstUserId.Should().Be(userId);
        firstRoles.Should().BeEquivalentTo("admin");
        sut.Roles.Should().BeSameAs(firstRoles);
        sut.UserId.Should().BeSameAs(firstUserId);
        firstAccountId.Should().NotBeNull();
        firstAccountId!.ToString().Should().Be("account-9");
        sut.AccountId.Should().BeSameAs(firstAccountId);
    }

    [Fact]
    public void should_return_all_matching_claims_when_find_claims()
    {
        // given
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(
                [new Claim("role", "admin"), new Claim("role", "editor"), new Claim("other", "x")],
                "TestAuth"
            )
        );
        ICurrentUser sut = new PrincipalCurrentUser(principal);

        // when
        var claims = sut.FindClaims("role");

        // then
        claims.Should().HaveCount(2);
        claims.Select(c => c.Value).Should().BeEquivalentTo(["admin", "editor"]);
    }

    [Fact]
    public void should_return_empty_for_a_null_principal_when_find_claims()
    {
        // given
        ICurrentUser sut = new PrincipalCurrentUser(null);

        // then
        sut.FindClaims("role").Should().BeEmpty();
    }

    [Fact]
    public void should_treat_principal_with_authenticated_secondary_identity_as_authenticated()
    {
        // given - unauthenticated primary identity followed by an authenticated secondary identity
        var userId = new UserId("user-multi");
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(UserClaimTypes.UserId, "spoofed"), new Claim(UserClaimTypes.Roles, "fake")]),
            new ClaimsIdentity(
                [
                    new Claim(UserClaimTypes.UserId, userId.ToString()),
                    new Claim(UserClaimTypes.AccountId, "acc-multi"),
                    new Claim(UserClaimTypes.AccountType, "service"),
                    new Claim(UserClaimTypes.Roles, "admin"),
                ],
                "TestAuth"
            ),
        ]);
        var sut = new PrincipalCurrentUser(principal);

        // then - authenticated state and claims come from authenticated identities only
        sut.IsAuthenticated.Should().BeTrue();
        sut.UserId.Should().Be(userId);
        sut.AccountId.Should().Be(new Headless.Primitives.AccountId("acc-multi"));
        sut.AccountType.Should().Be("service");
        sut.Roles.Should().BeEquivalentTo(["admin"]);
    }
}
