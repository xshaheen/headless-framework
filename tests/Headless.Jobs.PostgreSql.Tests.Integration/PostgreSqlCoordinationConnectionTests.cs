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
using Npgsql;

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlCoordinationConnectionTests(PostgreSqlJobsCoordinationFixture fixture) : TestBase
{
    // A data source leaves the password out of the connection string it exposes, so a provider that copied that
    // string instead of using the data source could not log in.
    [Fact]
    public async Task coordination_and_jobs_register_through_the_shared_data_source()
    {
        await fixture.ResetDatabaseAsync(AbortToken);
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddPostgreSqlSql(dataSource);
        builder.Services.AddHeadlessCoordination(coordination =>
        {
            coordination.ConfigureOptions(options => options.ClusterName = "shared-data-source");
            coordination.UsePostgreSql();
        });
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DefaultFailurePolicy<NoRetryFailurePolicy>().AddModule<CoordinatedJobsModule>();
            jobs.UsePostgreSql();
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
