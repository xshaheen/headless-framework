using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Console.Demo;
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
            services.AddModule<DemoModule>();

            // Configure Jobs with a PostgreSQL operational store.
            services.AddHeadlessJobs(options => options.UsePostgreSql(connectionString));

            services.AddHostedService<SampleScheduler>();

            // The host start only verifies its tables, so this demo creates them as it starts; a deployed app runs
            // `dotnet <app>.dll resources provision` instead.
            services.AddDeployStepsOnStartup();
        }
    )
    .Build();

await host.RunAsync();
