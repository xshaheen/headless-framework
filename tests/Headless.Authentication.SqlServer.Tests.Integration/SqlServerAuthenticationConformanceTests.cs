// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerAuthenticationFixture>]
public sealed class SqlServerAuthenticationConformanceTests(SqlServerAuthenticationFixture fixture)
    : AuthenticationConformanceTests<SqlServerAuthenticationFixture>(fixture)
{
    [Fact]
    public async Task should_provision_and_verify_schema_idempotently()
    {
        await using var host = await CreateHostAsync();
        var runner = new SchemaRunner(host.Services.GetServices<SchemaContribution>());

        await runner.ApplyAsync(AbortToken);
        var issues = await runner.VerifyAsync(AbortToken);
        issues.Should().BeEmpty();
    }
}
