// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.ServiceDefaults;
using Headless.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpContextAccessor();

// Lets the composition validation tests run a real entry point that uses the service defaults.
var useHeadless = builder.Configuration.GetValue<bool>("UseHeadlessDefaults");

if (useHeadless)
{
    builder.AddHeadless();
}

var app = builder.Build();

if (useHeadless && !app.Configuration.GetValue<bool>("SkipUseHeadless"))
{
    app.UseHeadless();
    app.MapHeadlessEndpoints();
}

// Lets a test put the rate limiter where applications do: in the application's own pipeline.
if (app.Configuration.GetValue<bool>("UseRateLimiter"))
{
    app.UseRateLimiter();
}

app.MapGet("/", () => "ok");
app.MapGet("/remote-ip", (HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "");
app.MapGet("/time", (TimeProvider tp) => tp.GetUtcNow().ToString("O"));

// The composition tests also need the Headless run entry point, which reads hosted services before the start.
if (useHeadless)
{
    return await app.RunHeadlessAsync(args);
}

await app.RunAsync();

return 0;
