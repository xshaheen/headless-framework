// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using Headless;
using Headless.Api.ServiceDefaults;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// One naming set once on a host built with <c>AddHeadless</c> decides the text of an enum in a body, a parameter of
/// either API style, the OpenAPI document, and a column.
/// </summary>
public sealed class EnumNamingHostTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_spell_an_enum_one_way_everywhere_when_the_host_sets_one_naming(bool onServices)
    {
        // given
        await using var connection = await _OpenAsync();
        await using var app = await _CreateAppAsync(
            connection,
            options =>
            {
                if (!onServices)
                {
                    options.UseEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
                }
            },
            services =>
            {
                if (onServices)
                {
                    services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy);
                }
            }
        );
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // when, then
        using var posted = await client.PostAsJsonAsync("/tickets", new { status = "in_progress" }, AbortToken);
        (await posted.Content.ReadAsStringAsync(AbortToken)).Should().Be("""{"status":"in_progress"}""");
        (await _ReadColumnAsync(connection)).Should().Be("in_progress");
        (await client.GetStringAsync("/tickets/count?status=in_progress", AbortToken)).Should().Be("1");
        (await client.GetStringAsync("/tickets-mvc?status=in_progress", AbortToken)).Should().Be("InProgress");
        (await _DocumentedNamesAsync(client)).Should().Equal("not_started", "in_progress");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("bogus")]
    public async Task should_refuse_an_unknown_or_numeric_value_in_a_body_and_a_parameter(string value)
    {
        // given
        await using var connection = await _OpenAsync();
        await using var app = await _CreateAppAsync(connection, options =>
            options.UseEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy)
        );
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // when
        using var query = await client.GetAsync($"/tickets/count?status={value}", AbortToken);
        using var mvcQuery = await client.GetAsync($"/tickets-mvc?status={value}", AbortToken);
        using var body = await client.PostAsJsonAsync("/tickets", new { status = value }, AbortToken);
        using var number = await client.PostAsJsonAsync("/tickets", new { status = 1 }, AbortToken);

        // then
        HttpResponseMessage[] responses = [query, mvcQuery, body, number];
        responses.Should().OnlyContain(x => x.StatusCode == HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_keep_every_spelling_when_the_host_sets_no_naming()
    {
        // given
        await using var connection = await _OpenAsync();
        await using var app = await _CreateAppAsync(connection);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // when, then
        using var posted = await client.PostAsJsonAsync("/tickets", new { status = "InProgress" }, AbortToken);
        (await posted.Content.ReadAsStringAsync(AbortToken)).Should().Be("""{"status":"InProgress"}""");
        (await _ReadColumnAsync(connection)).Should().Be("InProgress");
        (await client.GetStringAsync("/tickets/count?status=InProgress", AbortToken)).Should().Be("1");
        (await client.GetStringAsync("/tickets-mvc?status=InProgress", AbortToken)).Should().Be("InProgress");
        (await _DocumentedNamesAsync(client)).Should().Equal("NotStarted", "InProgress");
    }

    [Fact]
    public async Task should_fail_registration_when_the_option_and_the_services_disagree()
    {
        await using var connection = await _OpenAsync();
        var create = async () =>
            await _CreateAppAsync(
                connection,
                options => options.UseEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.SamePolicy),
                services =>
                    services.AddHeadlessEnumNaming(JsonNamingPolicy.KebabCaseLower, EnumStorageNaming.SamePolicy)
            );

        await create.Should().ThrowAsync<InvalidOperationException>();
    }

    private static async Task<SqliteConnection> _OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static async Task<object?> _ReadColumnAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "Status" FROM "Ticket" """;

        return await command.ExecuteScalarAsync(AbortToken);
    }

    private static async Task<string[]> _DocumentedNamesAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", AbortToken));

        return
        [
            .. document
                .RootElement.GetProperty("components")
                .GetProperty("schemas")
                .GetProperty(nameof(TicketStatus))
                .GetProperty("enum")
                .EnumerateArray()
                .Select(x => x.GetString()!),
        ];
    }

    private static async Task<WebApplication> _CreateAppAsync(
        SqliteConnection connection,
        Action<HeadlessServiceDefaultsOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
            configure?.Invoke(options);
        });
        builder.Services.AddAuthentication();
        builder.Services.AddControllers().AddApplicationPart(typeof(TicketsController).Assembly);
        builder.Services.AddHeadlessDbContext<TicketDbContext>(options => options.UseSqlite(connection));
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });
        app.MapHeadlessEndpoints();
        app.MapControllers();
        app.MapPost("/tickets", async (TicketBody body, TicketDbContext db, CancellationToken cancellationToken) =>
        {
            db.Add(new Ticket { Id = Guid.NewGuid(), Status = body.Status });
            await db.SaveChangesAsync(cancellationToken);

            return TypedResults.Ok(body);
        });
        app.MapGet("/tickets/count", (TicketStatus status, TicketDbContext db, CancellationToken cancellationToken) =>
            db.Set<Ticket>().CountAsync(x => x.Status == status, cancellationToken)
        );

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TicketDbContext>().Database.EnsureCreatedAsync(AbortToken);
        }

        await app.StartAsync(AbortToken);

        return app;
    }
}

public enum TicketStatus
{
    NotStarted = 0,
    InProgress = 1,
}

public sealed record TicketBody(TicketStatus Status);

public sealed class Ticket : Entity<Guid>
{
    public TicketStatus Status { get; set; }
}

public sealed class TicketDbContext(DbContextOptions<TicketDbContext> options) : HeadlessDbContext(options)
{
    public override string DefaultSchema => "";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Ticket>();
    }
}

[ApiController]
[Route("tickets-mvc")]
public sealed class TicketsController : ControllerBase
{
    [HttpGet]
    public string Get([FromQuery] TicketStatus status) => status.ToString();
}
