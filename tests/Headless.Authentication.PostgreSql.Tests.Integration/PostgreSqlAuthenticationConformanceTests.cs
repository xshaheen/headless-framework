// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<PostgreSqlAuthenticationFixture>]
public sealed class PostgreSqlAuthenticationConformanceTests(PostgreSqlAuthenticationFixture fixture)
    : AuthenticationConformanceTests<PostgreSqlAuthenticationFixture>(fixture)
{
    [Fact]
    public async Task should_provision_and_verify_schema_idempotently()
    {
        await using var host = await CreateHostAsync();
        var runner = new SchemaRunner(host.Services.GetServices<SchemaContribution>());

        // Re-running ApplyAsync must be idempotent and VerifyAsync must report no issues.
        await runner.ApplyAsync(AbortToken);
        var issues = await runner.VerifyAsync(AbortToken);
        issues.Should().BeEmpty();
    }
}
