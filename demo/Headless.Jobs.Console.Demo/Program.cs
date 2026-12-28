using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Console.Demo;
using Headless.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Run a local Postgres first:
// docker run --name postgres -p 5432:5432 -e POSTGRES_PASSWORD=mysecretpassword -d postgres
const string connectionString =
    "User ID=postgres;Password=mysecretpassword;Host=127.0.0.1;Port=5432;Database=headless_jobs_console_demo;";

var host = Host.CreateDefaultBuilder(args)
    .ConfigureServices(
        (_, services) =>
        {
            // The durable operational store coordinates membership through Headless.Coordination, so a coordination
            // provider must be registered before AddHeadlessJobs (the durable path fails fast otherwise).
            services.AddHeadlessCoordination(setup => setup.UsePostgreSql(connectionString));

            // Registers everything this project declares, its [Job] classes included; add one line per project that
            // declares any.
            services.AddModule<Headless.Jobs.Console.Demo.AppModule>();

            // Configure Jobs with a PostgreSQL operational store.
            services.AddHeadlessJobs(options =>
            {
                options.UseEntityFramework(efOptions =>
                {
                    efOptions
                        .UsePortableClaims(PostgreSqlDialect.Instance)
                        .UseJobsDbContext<JobsDbContext>(dbOptions =>
                            dbOptions.UseNpgsql(connectionString, npgsql =>
                                npgsql.MigrationsAssembly("Headless.Jobs.Console.Demo")
                            )
                        );
                });
            });

            services.AddHostedService<SampleScheduler>();

            // The host start only verifies its tables, so this demo creates them as it starts; a deployed app runs
            // `dotnet <app>.dll resources provision` instead.
            services.AddDeployStepsOnStartup();
        }
    )
    .Build();

// Apply the Jobs operational store migrations. The coordination tables are set up as the host starts.
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
    await db.Database.MigrateAsync();
}

await host.RunAsync();
