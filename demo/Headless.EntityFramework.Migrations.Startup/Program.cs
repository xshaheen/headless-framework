// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api.ServiceDefaults;
using Headless.AuditLog;
using Headless.EntityFramework.Migrations.Startup;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;

// To add a migration use:
// dotnet ef migrations add InitialMigration -p .\demo\Headless.EntityFramework.Migrations.Startup --context AuditLogMigrationDbContext

// To generate the script use:
// dotnet ef migrations script --idempotent -s .\demo\Headless.EntityFramework.Migrations.Startup -o .\postgre-init.sql --context AuditLogMigrationDbContext

// To generate the bundler use:
// dotnet ef migrations bundle --idempotent -p .\demo\Headless.EntityFramework.Migrations.Startup -o .\postgre-init.exe --context AuditLogMigrationDbContext

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseDefaultServiceProvider(
    (_, options) =>
    {
        options.ValidateOnBuild = true;
        options.ValidateScopes = true;
    }
);

builder.AddHeadless();

const string connectionString = "Host=localhost;Database=Headless;Username=postgres;Password=postgres";

builder.Services.AddDbContextFactory<AuditLogMigrationDbContext>(options =>
    options.UseNpgsql(connectionString, b => b.MigrationsAssembly(Assembly.GetExecutingAssembly().FullName))
);

builder.Services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditLogMigrationDbContext>());

// Nothing seeds on its own, so this demo seeds as it starts; a deployed app runs `dotnet <app>.dll seed` instead.
builder.Services.AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.None);

var app = builder.Build();

await app.RunAsync();
