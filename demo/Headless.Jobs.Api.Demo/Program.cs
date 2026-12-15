using Headless.Coordination;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Api.Demo;
using Headless.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;

// Run a local Postgres first:
// docker run --name postgres -p 5432:5432 -e POSTGRES_PASSWORD=mysecretpassword -d postgres
const string connectionString =
    "User ID=postgres;Password=mysecretpassword;Host=127.0.0.1;Port=5432;Database=headless_jobs_api_demo;";

var builder = WebApplication.CreateBuilder(args);

// The durable operational store now coordinates node membership through Headless.Coordination, so a coordination
// provider must be registered BEFORE AddHeadlessJobs (the durable path fails fast otherwise).
builder.Services.AddHeadlessCoordination(setup => setup.UsePostgreSql(connectionString));

// Jobs setup with a PostgreSQL operational store.
builder.Services.AddHeadlessJobs(options =>
{
    // Registers this project's [Job] classes; add one module per assembly that declares jobs.
    options.AddModule<Headless.Jobs.Api.Demo.JobsModule>();
    options.UseEntityFramework(efOptions =>
    {
        efOptions
            .UsePortableClaims(PostgreSqlDialect.Instance)
            .UseJobsDbContext<JobsDbContext>(dbOptions =>
                dbOptions.UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly("Headless.Jobs.Api.Demo"))
            );
    });
});

// The Jobs module of the Headless dashboard, at /headless/jobs. No auth: a local demo only.
builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddJobs());

// The host start only verifies its tables and queues, so this demo creates them as it starts; a deployed app runs
// `dotnet <app>.dll resources provision` instead.
builder.Services.AddDeployStepsOnStartup();

// Nothing seeds on its own, so this demo seeds as it starts; a deployed app runs `dotnet <app>.dll seed` instead.

var app = builder.Build();

// Apply the Jobs operational store migrations. The coordination tables are set up as the host starts.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
    await db.Database.MigrateAsync();
}

// Minimal endpoint to schedule the typed sample job by its argument type.
app.MapPost(
    "/schedule-sample",
    async (IJobScheduler scheduler, CancellationToken cancellationToken) =>
    {
        try
        {
            var jobId = await scheduler.EnqueueAsync(
                new WebApiHelloRequest("Hello from the API demo"),
                new JobOptions { Description = "Sample API demo job" },
                cancellationToken
            );

            return Results.Ok(new { Id = jobId });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Results.Problem(e.Message);
        }
    }
);
app.MapHeadlessDashboard();

await app.RunAsync();
