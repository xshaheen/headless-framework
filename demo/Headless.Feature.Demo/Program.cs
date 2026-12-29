// Copyright (c) Mahmoud Shaheen. All rights reserved.

#region host
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Caching;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Security;
using Headless.Settings;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);

builder.AddHeadless().ConfigureHeadlessMinimalApi();

// One line for each project with features. Shop.Orders declares `public sealed partial class OrdersModule : IModule;`,
// and the build registers everything in that project through it.
builder.Services.AddModule<Shop.Orders.OrdersModule>();

builder
    .Services.AddHeadlessDbContext<ShopDbContext>(
        (services, options) =>
            options.UseSqlite(services.GetRequiredService<IConfiguration>().GetConnectionString("Shop"))
    )
    .AddDomainEvents();
builder.Services.AddEntityFrameworkUnitOfWork();
builder.Services.AddSqliteSql(services => services.GetRequiredService<IConfiguration>().GetConnectionString("Shop")!);

builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
builder.Services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
builder.Services.AddHeadlessPermissions(setup => setup.UseSqlite());
builder.Services.AddHeadlessSettings(setup => setup.UseSqlite());

builder.Services.AddHeadlessCoordination(setup => setup.UseSqlite());
builder.Services.AddHeadlessJobs(jobs =>
    jobs.UseEntityFramework(ef =>
        ef.UsePortableClaims(SqliteDialect.Instance)
            .UseApplicationDbContext<ShopDbContext>(ConfigurationType.UseModelCustomizer)
    )
);

builder.Services.AddHeadlessMessaging(setup =>
{
    setup.UseInMemory();
    setup.UseInMemoryStorage();
    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
});

builder.AddHeadlessTenancy(tenancy =>
    tenancy
        .Http(http => http.ResolveFromClaims())
        .Authorization(authorization => authorization.RequireTenant())
        .EntityFramework(ef => ef.GuardTenantWrites())
        .Messaging(messaging => messaging.PropagateTenant().RequireTenantOnPublish())
        .Jobs(jobs => jobs.PropagateTenant().RequireTenantOnEnqueue())
);

builder.Services.AddAuthentication().AddJwtBearer(options => options.MapInboundClaims = false);

var tenantUser = new AuthorizationPolicyBuilder()
    .RequireAuthenticatedUser()
    .AddRequirements(new TenantRequirement())
    .Build();
builder.Services.AddAuthorizationBuilder().SetDefaultPolicy(tenantUser).SetFallbackPolicy(tenantUser);

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddDeployStepsOnStartup();
}

var app = builder.Build();

#endregion

#region development-tables
if (app.Environment.IsDevelopmentOrTest())
{
    // The database file is disposable, so its tables come from the current model. An application calls
    // AddDbContextMigrations<ShopDbContext>() instead, and its deploy step applies the migrations.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ShopDbContext>().Database.EnsureCreatedAsync();
}

#endregion

#region pipeline
app.UseHeadless();
app.UseRequestLocalization("en", "ar"); // one language for each catalog
app.UseAuthentication();
app.UseHeadlessTenancy();
app.UseAuthorization();
app.MapHeadlessEndpoints();
app.MapEndpoints();

return await app.RunHeadlessAsync(args);

#endregion
