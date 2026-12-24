// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Security;
using UserId = Headless.Primitives.UserId;

namespace Tests.Security;

public sealed class ClaimsPrincipalExtensionsTests
{
    [Fact]
    public void should_match_role_claim_type_case_insensitively_when_get_roles()
    {
        // given a principal whose role claims use differently-cased claim types
        var identity = new ClaimsIdentity([
            new Claim(UserClaimTypes.Roles, "admin"), // "role"
            new Claim("ROLE", "manager"), // case-differing type, previously dropped with Ordinal
        ]);

        var principal = new ClaimsPrincipal(identity);

        // when
        var roles = principal.GetRoles();

        // then both role values are returned (matching FindFirst's OrdinalIgnoreCase semantics)
        roles.Should().BeEquivalentTo("admin", "manager");
    }

    [Fact]
    public void should_preserve_value_case_sensitivity_when_get_roles()
    {
        // given two role values differing only by case
        var identity = new ClaimsIdentity([
            new Claim(UserClaimTypes.Roles, "Admin"),
            new Claim(UserClaimTypes.Roles, "admin"),
        ]);

        var principal = new ClaimsPrincipal(identity);

        // when
        var roles = principal.GetRoles();

        // then both distinct (case-sensitive) values are retained
        roles.Should().BeEquivalentTo("Admin", "admin");
    }

    [Fact]
    public void should_return_empty_ordinal_set_when_principal_has_no_role_claims()
    {
        // given
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(UserClaimTypes.AccountType, "user")]));

        // when
        var roles = principal.GetRoles();

        // then
        roles.Should().BeEmpty();
        roles.KeyComparer.Should().BeSameAs(StringComparer.Ordinal);
    }

    [Fact]
    public void should_collect_roles_across_identities_when_get_roles()
    {
        // given
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(UserClaimTypes.Roles, "admin")]),
            new ClaimsIdentity([new Claim(UserClaimTypes.Roles, "auditor"), new Claim(UserClaimTypes.Roles, "admin")]),
        ]);

        // when
        var roles = principal.GetRoles();

        // then
        roles.Should().BeEquivalentTo("admin", "auditor");
        roles.KeyComparer.Should().BeSameAs(StringComparer.Ordinal);
    }

    [Fact]
    public void should_return_empty_for_null_principal_when_get_roles()
    {
        // given
        ClaimsPrincipal? principal = null;

        // when / then
        principal.GetRoles().Should().BeEmpty();
    }

    [Fact]
    public void should_extract_claim_value()
    {
        // given
        var userId = new UserId("user-123");
        var claims = new[] { new Claim(UserClaimTypes.UserId, userId.ToString()) };
        var identity = new ClaimsIdentity(claims);
        var principal = new ClaimsPrincipal(identity);

        // when
        var result = principal.GetUserId();

        // then
        result.Should().Be(userId);
    }

    [Fact]
    public void should_return_null_when_claim_not_found()
    {
        // given
        var claims = new[] { new Claim("other_claim", "value") };
        var identity = new ClaimsIdentity(claims);
        var principal = new ClaimsPrincipal(identity);

        // when
        var result = principal.GetUserId();

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_return_null_for_null_principal()
    {
        // given
        ClaimsPrincipal? principal = null;

        // when
        var result = principal.GetUserId();

        // then
        result.Should().BeNull();
    }

    [Fact]
    public void should_extract_first_claim_when_multiple_exist()
    {
        // given
        var firstUserId = new UserId("user-first");
        var secondUserId = new UserId("user-second");
        var claims = new[]
        {
            new Claim(UserClaimTypes.UserId, firstUserId.ToString()),
            new Claim(UserClaimTypes.UserId, secondUserId.ToString()),
        };
        var identity = new ClaimsIdentity(claims);
        var principal = new ClaimsPrincipal(identity);

        // when
        var result = principal.GetUserId();

        // then
        result.Should().Be(firstUserId);
    }
}
