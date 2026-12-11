// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Asp.Versioning;
using ConformanceHost;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Http;
using Headless.Idempotency;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;

// A listening host a web client's conformance suite drives over HTTP. Preconditions, idempotency, problem documents,
// multipart handling, and the OpenAPI document a client generator reads are the framework's own; sign-in and refresh are a test-only reference protocol, because the
// framework issues no tokens. Nothing here is persisted: every store lives in this process.
var builder = WebApplication.CreateBuilder(args);
var settings = ConformanceSettings.Read(builder.Configuration);

builder
    .AddHeadless(options =>
    {
        options.OpenTelemetry.Enabled = false;
    })
    .ConfigureHeadlessMinimalApi();

builder.Services.AddHeadlessMinimalApiEntityTagConcurrency();

// The framework's exposed headers omit WWW-Authenticate, and a browser hides any header CORS does not expose, so the
// client could not see the expired-token challenge without it.
builder.Services.AddHeadlessCors(options =>
{
    options.AllowedOrigins = [settings.AllowedOrigin];
    options.AllowCredentials = true;
    options.ExposedHeaders = [HttpHeaderNames.WwwAuthenticate];
});

// The client sends the version in a header, so the document declares Api-Version once as a header the client manages.
builder.Services.AddApiVersioning(options =>
{
    options.ApiVersionReader = new HeaderApiVersionReader(HttpHeaderNames.ApiVersion);
    options.AssumeDefaultVersionWhenUnspecified = true;
});

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<NoteStore>();
builder.Services.AddSingleton<FluentValidation.IValidator<ValidatedRequest>, ValidatedRequestValidator>();

builder
    .Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = TokenService.CreateValidationParameters();
    });

builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(options =>
{
    options.UseHeadlessProblemDetails();

    // One request per hour: the first call succeeds, every later one answers the framework's 429.
    options.AddFixedWindowLimiter(
        ProblemEndpoints.RateLimitPolicy,
        window =>
        {
            window.PermitLimit = 1;
            window.Window = TimeSpan.FromHours(1);
            window.QueueLimit = 0;
        }
    );
});

builder.Services.AddHeadlessIdempotency(setup => setup.UseInMemory());
builder.Services.AddHeadlessHttpIdempotency(options => options.InFlightLease = settings.IdempotencyInFlightLease);

var app = builder.Build();

app.UseHeadless();
app.UseRouting();
app.UseCors(HeadlessCorsConstants.RestrictedCors);
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseHeadlessHttpIdempotency();
app.MapHeadlessEndpoints();

app.MapAuthEndpoints();
app.MapNoteEndpoints();
app.MapOrderEndpoints();
app.MapUploadEndpoints();
app.MapProblemEndpoints();

await app.RunAsync();
