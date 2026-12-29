using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Dashboard.Jwt.Demo;
using Headless.Jobs.Dashboard.Jwt.Demo.Data;
using Headless.Reliability;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();

var key = Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!);
builder
    .Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.RequireHttpsMetadata = false; // DEMO ONLY — require HTTPS in production
        options.SaveToken = true;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(key),
#pragma warning disable CA5404 // Demo only: the app validates its own locally signed tokens; production must validate issuer and audience.
            ValidateIssuer = false, // DEMO ONLY — validate issuer in production
            ValidateAudience = false, // DEMO ONLY — validate audience in production
#pragma warning restore CA5404
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero,
        };
    });

const string dashboardPolicy = "DashboardPolicy";

builder.Services.AddAuthorizationBuilder().AddPolicy(dashboardPolicy, policy => policy.RequireAuthenticatedUser());

builder.Services.AddHttpClient();

// Jobs setup — no durable provider (UsePostgreSql / UseSqlServer / UseSqlite) means in-memory persistence by default
// Some demo jobs fail at random, so the host default keeps each failure on the dashboard instead of retrying it.
builder.Services.AddHeadlessJobs(options => options.DefaultFailurePolicy<NoRetryFailurePolicy>());

// Registers everything this project declares, its [Job] classes included.
builder.Services.AddModule<DemoModule>();

// The Headless dashboard, with the Jobs module at /headless/jobs, signs operators in through the app's JWT.
builder.Services.AddHeadlessDashboard(dashboard =>
    dashboard.WithHostAuthentication(host => host.ViewPolicy = dashboardPolicy).AddJobs()
);

builder.Services.AddHostedService<DemoJobSeeder>();

// Nothing seeds on its own, so this demo seeds as it starts; a deployed app runs `dotnet <app>.dll seed` instead.
builder.Services.AddDeployStepsOnStartup(o => o.Resources = ResourceStartupAction.None);

var app = builder.Build();

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

app.MapGet("/", () => Results.LocalRedirect("/index.html", permanent: true));

app.MapPost("/security/createToken", [AllowAnonymous] (User user) =>
{
    if (user is { UserName: "bob", Password: "bob" })
    {
        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim("Id", Guid.NewGuid().ToString()),
                new Claim(JwtRegisteredClaimNames.Sub, user.UserName),
                new Claim(JwtRegisteredClaimNames.Email, user.UserName),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            ]),
            Expires = DateTime.UtcNow.AddMinutes(60),
            Issuer = "Test",
            Audience = "Test",
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha512Signature
            ),
        };
        var tokenHandler = new JwtSecurityTokenHandler();
        var token = tokenHandler.CreateToken(tokenDescriptor);
        var stringToken = tokenHandler.WriteToken(token);
        return Results.Ok(stringToken);
    }

    return Results.Unauthorized();
});

app.UseAuthentication();
app.UseAuthorization();

app.MapHeadlessDashboard();

await app.RunAsync();
