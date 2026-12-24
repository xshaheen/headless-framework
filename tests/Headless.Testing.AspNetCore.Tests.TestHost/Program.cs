// Copyright (c) Mahmoud Shaheen. All rights reserved.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpContextAccessor();

var app = builder.Build();

// Lets a test put the rate limiter where applications do: in the application's own pipeline.
if (app.Configuration.GetValue<bool>("UseRateLimiter"))
{
    app.UseRateLimiter();
}

app.MapGet("/", () => "ok");
app.MapGet("/remote-ip", (HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "");
app.MapGet("/time", (TimeProvider tp) => tp.GetUtcNow().ToString("O"));

await app.RunAsync();
