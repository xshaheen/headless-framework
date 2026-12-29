// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Security;
using Headless.Testing.Tests;

namespace Tests.Abstractions;

public sealed class HttpCurrentUserTests : TestBase
{
    [Fact]
    public void should_return_principal_from_accessor()
    {
        // given
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.Principal;

        // then
        result.Should().BeSameAs(principal);
    }

    [Fact]
    public void should_return_is_authenticated_true_when_identity_authenticated()
    {
        // given — a non-null authentication type makes ClaimsIdentity.IsAuthenticated true
        var claims = new[] { new Claim(UserClaimTypes.UserId, "user-123") };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.IsAuthenticated;

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_is_authenticated_true_when_identity_authenticated_without_user_id()
    {
        // given — authenticated identity (non-null auth type) but no UserId claim
        var identity = new ClaimsIdentity([], "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.IsAuthenticated;

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public void should_return_is_authenticated_false_when_identity_not_authenticated()
    {
        // given — no authentication type => ClaimsIdentity.IsAuthenticated is false even with a UserId claim
        var identity = new ClaimsIdentity([new Claim(UserClaimTypes.UserId, "user-123")]);
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.IsAuthenticated;

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_authenticated_user_when_secondary_identity_is_authenticated()
    {
        // given: unauthenticated primary identity followed by an authenticated secondary identity
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity(),
            new ClaimsIdentity([new Claim(UserClaimTypes.UserId, "user-multi")], "TestAuth"),
        ]);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // then
        sut.IsAuthenticated.Should().BeTrue();
        sut.UserId.Should().Be(new UserId("user-multi"));
    }

    [Fact]
    public void should_return_false_when_principal_null()
    {
        // given
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.IsAuthenticated;

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public void should_return_user_id_from_claims()
    {
        // given
        var claims = new[] { new Claim(UserClaimTypes.UserId, "user-456") };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.UserId;

        // then
        result.Should().NotBeNull();
        result.Should().Be(new UserId("user-456"));
    }

    [Fact]
    public void should_return_null_user_id_when_missing()
    {
        // given
        var identity = new ClaimsIdentity([], "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.UserId;

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_return_null_user_id_when_identity_not_authenticated()
    {
        // given
        var identity = new ClaimsIdentity([new Claim(UserClaimTypes.UserId, "user-456")]);
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.UserId;

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_return_account_type_from_claims()
    {
        // given
        var claims = new[] { new Claim(UserClaimTypes.AccountType, "premium") };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.AccountType;

        // then
        result.Should().Be("premium");
    }

    [Fact]
    public void should_return_account_id_from_claims()
    {
        // given
        var claims = new[] { new Claim(UserClaimTypes.AccountId, "acc-789") };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.AccountId;

        // then
        result.Should().NotBeNull();
        result.Should().Be(new AccountId("acc-789"));
    }

    [Fact]
    public void should_return_roles_from_claims()
    {
        // given
        var claims = new[]
        {
            new Claim(UserClaimTypes.Roles, "admin"),
            new Claim(UserClaimTypes.Roles, "editor"),
            new Claim(UserClaimTypes.Roles, "viewer"),
        };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.Roles;

        // then
        result.Should().BeEquivalentTo(["admin", "editor", "viewer"]);
    }

    [Fact]
    public void should_return_empty_roles_when_none()
    {
        // given
        var identity = new ClaimsIdentity([], "TestAuth");
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.Roles;

        // then
        result.Should().BeEmpty();
    }

    [Fact]
    public void should_return_empty_roles_when_identity_not_authenticated()
    {
        // given
        var identity = new ClaimsIdentity([
            new Claim(UserClaimTypes.Roles, "admin"),
            new Claim(UserClaimTypes.Roles, "editor"),
        ]);
        var principal = new ClaimsPrincipal(identity);
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns(principal);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.Roles;

        // then
        result.Should().BeEmpty();
    }

    [Fact]
    public void should_return_empty_roles_when_principal_null()
    {
        // given
        var accessor = Substitute.For<ICurrentPrincipalAccessor>();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var sut = new HttpCurrentUser(accessor);

        // when
        var result = sut.Roles;

        // then
        result.Should().BeEmpty();
    }
}
