using Dapper;
using Demo;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Configure services
//docker run -e "ACCEPT_EULA=Y" -e "MSSQL_SA_PASSWORD=yourStrong(!)Password" -e "MSSQL_PID=Evaluation" -p 1433:1433 \
// --name sqlpreview --hostname sqlpreview -d mcr.microsoft.com/mssql/server:2022-preview-ubuntu-22.04
// Plain AddDbContext — no AddInterceptors needed: because messaging uses the EF storage path
// (setup.UseSqlServerEntityFramework<AppDbContext>() below), the transactional outbox is ON BY DEFAULT and the
// commit-coordination interceptor is auto-attached to this context's options.
builder.Services.AddDbContext<AppDbContext>(opt => opt.UseSqlServer(AppDbContext.ConnectionString));

//builder.Services
//    .AddSingleton<IConsumerServiceSelector, TypedConsumerServiceSelector>()
//    .AddQueueHandlers(typeof(Program).Assembly);

// Initialize database schema
await using (var connection = new SqlConnection(AppDbContext.ConnectionString))
{
    await connection.ExecuteAsync(
        """
        IF EXISTS (SELECT * FROM sys.all_objects WHERE object_id = OBJECT_ID(N'[dbo].[Persons]') AND type IN ('U'))
        	DROP TABLE [dbo].[Persons]

        CREATE TABLE [dbo].[Persons] (
          [Id] int  IDENTITY(1,1) NOT NULL,
          [Name] varchar(255) COLLATE SQL_Latin1_General_CP1_CI_AS  NULL,
          [Age] int  NULL,
          [CreateTime] datetime2(7) DEFAULT getdate() NULL
        )
        """
    );
}

builder.Services.AddModule<Headless.Messaging.RabbitMq.SqlServer.Demo.AppModule>();
builder.Services.AddHeadlessMessaging(setup =>
{
    setup.UseSqlServerEntityFramework<AppDbContext>();
    // docker run -d --name rabbitmq -p 5672:5672 -e RABBITMQ_DEFAULT_USER=demo -e RABBITMQ_DEFAULT_PASS=demo-only rabbitmq:4
    // Binds Headless:Messaging:RabbitMq. The options refuse the broker's guest account, so appsettings.json names the
    // local demo user that the command above creates.
    setup.UseRabbitMq();

    //setup.Options.EnablePublishParallelSend = true;
    // (commit-coordination registration follows AddHeadlessMessaging, below)

    //setup.Options.RetryPolicy.OnTerminal = (terminal, ct) =>
    //{
    //    var logger = terminal.ServiceProvider.GetRequiredService<ILogger<Program>>();
    //    logger.LogError($@"A {terminal.MessageType} message ended with {terminal.Reason} for tenant '{terminal.TenantId}',
    //        requiring manual troubleshooting. Message name: {terminal.Message.GetName()}");
    //    return Task.CompletedTask;
    //};
    //setup.Options.JsonSerializerOptions.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
});

// The Messaging module of the Headless dashboard, at /headless/messaging. No auth: a local demo only.
builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessaging());

// The EF-storage path (setup.UseSqlServerEntityFramework<AppDbContext>() above) already enlists the transactional outbox
// through the scoped IUnitOfWorkFactory that AddHeadlessMessaging registers, so the /coordinated/ef,
// /coordinated/rollback, and /coordinated/delay endpoints need no extra wiring. These two calls declare the
// providers this demo enlists through: the EF Core helpers (RunAsync(db, …)) and the SqlServer ADO helpers
// (RunAsync(connection, …), Enlist(connection, transaction)) used by /coordinated/adonet.
builder.Services.AddEntityFrameworkUnitOfWork();
builder.Services.AddUnitOfWork();

builder.Services.AddControllers();

// The host start only verifies its tables and queues, so this demo creates them as it starts; a deployed app runs
// `dotnet <app>.dll resources provision` instead.
builder.Services.AddDeployStepsOnStartup();

var app = builder.Build();

// Configure middleware pipeline
app.UseRouting();
app.MapControllers();
app.MapHeadlessDashboard();

await app.RunAsync();
