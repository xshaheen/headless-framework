// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Reliability;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerCoordinationConnectionTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    // Membership and Jobs each open their own connections, so both providers must take the registered connection.
    [Fact]
    public async Task coordination_and_jobs_register_through_the_shared_connection()
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSqlServerSql(fixture.ConnectionString);
        builder.Services.AddHeadlessCoordination(coordination =>
        {
            coordination.ConfigureOptions(options => options.ClusterName = "shared-connection");
            coordination.UseSqlServer();
        });
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>();
            jobs.UseSqlServer();
        });

        builder.Services.AddDeployStepsOnStartup();
        using var host = builder.Build();
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, AbortToken);
        await host.StartAsync(AbortToken);

        try
        {
            host.Services.GetRequiredService<INodeMembership>().Identity.Should().NotBeNull();
        }
        finally
        {
            await host.StopAsync(AbortToken);
        }
    }
}
