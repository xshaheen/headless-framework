// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;

namespace Tests;

public sealed class CurrentTenantGetRequiredIdTests
{
    [Fact]
    public void should_return_the_id_of_the_current_tenant()
    {
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);
        using var ambient = currentTenant.Change("tenant-a");

        currentTenant.GetRequiredId().Should().Be("tenant-a");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void should_refuse_when_no_tenant_is_set(string? id)
    {
        var currentTenant = new CurrentTenant(AsyncLocalCurrentTenantAccessor.Instance);
        using var ambient = currentTenant.Change(id);

        var act = () => currentTenant.GetRequiredId();

        act.Should().Throw<MissingTenantContextException>();
    }
}
