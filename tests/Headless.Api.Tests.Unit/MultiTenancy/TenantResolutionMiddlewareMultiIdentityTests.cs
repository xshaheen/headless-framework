// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Api;
using Headless.MultiTenancy;
using Headless.Security;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests.MultiTenancy;

public sealed class TenantResolutionMiddlewareMultiIdentityTests : TestBase
{
    [Fact]
    public async Task should_resolve_tenant_claim_when_secondary_identity_is_authenticated()
    {
        // given: unauthenticated primary identity followed by an authenticated secondary identity carrying tenant_id
        string? observedTenantId = null;
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);
        var middleware = new TenantResolutionMiddleware(
            next: _ =>
            {
                observedTenantId = currentTenant.Id;
                return Task.CompletedTask;
            },
            options: Options.Create(new HttpTenantResolutionOptions()),
            telemetryOptions: Options.Create(new TenantTelemetryOptions()),
            logger: NullLogger<TenantResolutionMiddleware>.Instance
        );
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal([
                new ClaimsIdentity(),
                new ClaimsIdentity([new Claim(UserClaimTypes.TenantId, "tenant-multi")], "TestAuth"),
            ]),
        };

        // when
        await middleware.InvokeAsync(context, currentTenant);

        // then
        observedTenantId.Should().Be("tenant-multi");
    }

    [Fact]
    public void should_ignore_unauthenticated_identities_for_custom_tenant_claim_type()
    {
        // given - an unauthenticated primary identity carrying a spoofed custom claim and an authenticated secondary identity
        var options = new HttpTenantResolutionOptions { ClaimType = "org_id" };
        var mixedPrincipal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim("org_id", "spoofed-tenant")]),
            new ClaimsIdentity([new Claim("org_id", "real-tenant")], "TestAuth"),
        ]);
        var anonymousWithClaim = new ClaimsPrincipal(new ClaimsIdentity([new Claim("org_id", "spoofed-tenant")]));

        // when / then
        TenantClaimReader.GetTenantId(mixedPrincipal, options).Should().Be("real-tenant");
        TenantClaimReader.GetTenantId(anonymousWithClaim, options).Should().BeNull();
        TenantIdentifierIntegrityChecker.IsMismatch(anonymousWithClaim, "real-tenant", options).Should().BeFalse();
        TenantIdentifierIntegrityChecker.IsMismatch(mixedPrincipal, "real-tenant", options).Should().BeFalse();
        TenantIdentifierIntegrityChecker.IsMismatch(mixedPrincipal, "other-tenant", options).Should().BeTrue();
    }
}
