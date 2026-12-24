using Demo.Controllers;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.ConfigureMessaging(messaging => messaging.Message<Person>("test-message", MessageLanes.Queue));

builder.Services.AddHeadlessMessaging(setup =>
{
    setup.AddModule<Headless.Messaging.Redis.SqlServer.Demo.MessagingModule>();

    setup.UseRedis(redis =>
    {
        redis.Configuration = ConfigurationOptions.Parse("redis-node-0:6379,password=headless");
        redis.OnConsumeError = context => throw new InvalidOperationException("Redis consume error", context.Exception);
    });

    setup.UseSqlServer("Server=db;Database=master;User=sa;Password=P@ssw0rd;Encrypt=False");
});

// The Messaging module of the Headless dashboard, at /headless/messaging. No auth: a local demo only.
builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessaging());

// The host start only verifies its tables and queues, so this demo creates them as it starts; a deployed app runs
// `dotnet <app>.dll resources provision` instead.
builder.Services.AddDeployStepsOnStartup();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.MapHeadlessDashboard();

await app.RunAsync();
