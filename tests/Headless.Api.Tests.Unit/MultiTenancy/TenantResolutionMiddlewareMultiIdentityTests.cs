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
}
