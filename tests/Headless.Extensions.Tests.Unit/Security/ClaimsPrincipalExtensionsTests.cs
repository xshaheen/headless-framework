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
        var identity = new ClaimsIdentity(
            [
                new Claim(UserClaimTypes.Roles, "admin"), // "role"
                new Claim("ROLE", "manager"), // case-differing type, previously dropped with Ordinal
            ],
            "TestAuth"
        );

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
        var identity = new ClaimsIdentity(
            [new Claim(UserClaimTypes.Roles, "Admin"), new Claim(UserClaimTypes.Roles, "admin")],
            "TestAuth"
        );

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
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(UserClaimTypes.AccountType, "user")], "TestAuth")
        );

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
            new ClaimsIdentity([new Claim(UserClaimTypes.Roles, "admin")], "Auth1"),
            new ClaimsIdentity(
                [new Claim(UserClaimTypes.Roles, "auditor"), new Claim(UserClaimTypes.Roles, "admin")],
                "Auth2"
            ),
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
        var identity = new ClaimsIdentity(claims, "TestAuth");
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
        var identity = new ClaimsIdentity(claims, "TestAuth");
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
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);

        // when
        var result = principal.GetUserId();

        // then
        result.Should().Be(firstUserId);
    }

    private sealed class UnauthenticatedNamedIdentity(string authenticationType) : ClaimsIdentity(authenticationType)
    {
        public override bool IsAuthenticated => false;
    }

    private sealed class ExternalClaimIdentity(Claim externalClaim) : ClaimsIdentity("TestAuth")
    {
        public override IEnumerable<Claim> Claims => base.Claims.Append(externalClaim);
    }

    [Fact]
    public void should_return_false_or_throw_for_unauthenticated_identities_when_is_signed_in()
    {
        // given
        var unauthenticatedDefault = new ClaimsPrincipal(new ClaimsIdentity());
        var unauthenticatedEmpty = new ClaimsPrincipal(new ClaimsIdentity(authenticationType: ""));
        var unauthenticatedCustom = new ClaimsPrincipal(new UnauthenticatedNamedIdentity("Bearer"));
        var authenticated = new ClaimsPrincipal(new ClaimsIdentity("Bearer"));

        // when / then
        FluentActions.Invoking(() => unauthenticatedDefault.IsSignedIn(null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => unauthenticatedEmpty.IsSignedIn("")).Should().Throw<ArgumentException>();
        unauthenticatedCustom.IsSignedIn("Bearer").Should().BeFalse();
        authenticated.IsSignedIn("Bearer").Should().BeTrue();
        authenticated.IsSignedIn("Cookies").Should().BeFalse();
    }

    [Fact]
    public void should_add_unauthenticated_identity_and_guard_null_when_add_identity_if_not_contains()
    {
        // given
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var added = new ClaimsIdentity([new Claim("k", "v")]);

        // when
        principal.AddIdentityIfNotContains(added);

        // then
        principal.Identities.Should().Contain(added);
        FluentActions.Invoking(() => principal.AddIdentityIfNotContains(null!)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_guard_null_claim_when_add_if_not_contains()
    {
        // given
        var identity = new ClaimsIdentity("TestAuth");

        // when / then
        FluentActions.Invoking(() => identity.AddIfNotContains(null!)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_skip_external_claims_without_throwing_when_add_or_replace_and_remove_all()
    {
        // given
        var externalClaim = new Claim("custom", "external");
        var identity = new ExternalClaimIdentity(externalClaim);
        identity.AddClaim(new Claim("custom", "owned"));

        // when
        identity.AddOrReplace(new Claim("custom", "replacement"));

        // then
        identity.FindAll("custom").Select(c => c.Value).Should().BeEquivalentTo(["replacement", "external"]);

        // when
        identity.RemoveAll("custom");

        // then
        identity.FindAll("custom").Select(c => c.Value).Should().Equal("external");
    }

    [Fact]
    public void should_ignore_unauthenticated_identities_when_reading_claims()
    {
        // given
        var unauthenticatedFirst = new ClaimsIdentity([
            new Claim(UserClaimTypes.UserId, "attacker"),
            new Claim(UserClaimTypes.AccountId, "acc-attacker"),
            new Claim(UserClaimTypes.AccountType, "spoofed"),
            new Claim(UserClaimTypes.TenantId, "tenant-attacker"),
            new Claim(UserClaimTypes.EditionId, "edition-attacker"),
            new Claim(JwtClaimTypes.SessionId, "sid-attacker"),
            new Claim(UserClaimTypes.Roles, "superadmin"),
        ]);
        var authenticatedSecond = new ClaimsIdentity(
            [
                new Claim(UserClaimTypes.UserId, "alice"),
                new Claim(UserClaimTypes.TenantId, "tenant-real"),
                new Claim(UserClaimTypes.Roles, "viewer"),
            ],
            "Bearer"
        );
        var principal = new ClaimsPrincipal([unauthenticatedFirst, authenticatedSecond]);

        // when / then
        principal.GetUserId().Should().Be(new UserId("alice"));
        principal.GetTenantId().Should().Be("tenant-real");
        principal.GetAccountId().Should().BeNull();
        principal.GetAccountType().Should().BeNull();
        principal.GetEditionId().Should().BeNull();
        principal.GetSessionId().Should().BeNull();
        principal.GetRoles().Should().BeEquivalentTo(["viewer"]);
    }

    [Fact]
    public void should_return_empty_and_null_for_fully_unauthenticated_principal_when_reading_claims()
    {
        // given
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity([
                new Claim(UserClaimTypes.UserId, "ghost"),
                new Claim(UserClaimTypes.TenantId, "tenant-ghost"),
                new Claim(UserClaimTypes.EditionId, "edition-ghost"),
                new Claim(UserClaimTypes.Roles, "admin"),
            ])
        );

        // when / then
        principal.GetUserId().Should().BeNull();
        principal.GetTenantId().Should().BeNull();
        principal.GetEditionId().Should().BeNull();
        principal.GetRoles().Should().BeEmpty();
    }

    [Fact]
    public void should_require_authenticated_identity_for_identity_claim_extensions()
    {
        // given
        Claim[] claims =
        [
            new(UserClaimTypes.UserId, "user-1"),
            new(UserClaimTypes.AccountId, "acc-1"),
            new(UserClaimTypes.TenantId, "tenant-1"),
            new(UserClaimTypes.EditionId, "edition-1"),
            new(JwtClaimTypes.SessionId, "sid-1"),
        ];
        System.Security.Principal.IIdentity unauthenticated = new ClaimsIdentity(claims);
        System.Security.Principal.IIdentity authenticated = new ClaimsIdentity(claims, "Bearer");

        // when / then - unauthenticated identity returns null / throws on required
        unauthenticated.GetUserId().Should().BeNull();
        unauthenticated.GetAccountId().Should().BeNull();
        unauthenticated.GetTenantId().Should().BeNull();
        unauthenticated.GetEditionId().Should().BeNull();
        unauthenticated.GetSessionId().Should().BeNull();
        FluentActions.Invoking(() => unauthenticated.GetRequiredUserId()).Should().Throw<InvalidOperationException>();
        FluentActions
            .Invoking(() => unauthenticated.GetRequiredAccountId())
            .Should()
            .Throw<InvalidOperationException>();

        // when / then - authenticated identity returns parsed values
        authenticated.GetUserId().Should().Be(new UserId("user-1"));
        authenticated.GetRequiredUserId().Should().Be(new UserId("user-1"));
        authenticated.GetAccountId().Should().Be(new Headless.Primitives.AccountId("acc-1"));
        authenticated.GetRequiredAccountId().Should().Be(new Headless.Primitives.AccountId("acc-1"));
        authenticated.GetTenantId().Should().Be("tenant-1");
        authenticated.GetEditionId().Should().Be("edition-1");
        authenticated.GetSessionId().Should().Be("sid-1");
    }
}
