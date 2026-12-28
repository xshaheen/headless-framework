// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Headless;
using Headless.Api;
using Headless.Api.Identity;
using Headless.Context;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>
/// The answers a sign-up endpoint gives for what a real <see cref="UserManager{TUser}"/> over a real store reports, so
/// a code Identity raises that the mapping does not know shows up here.
/// </summary>
public sealed class IdentityFailureStatusTests : TestBase
{
    private const string _StrongPassword = "Str0ng!Passw0rd";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_answer_422_under_the_password_field_when_the_password_is_weak(bool headlessDescriber)
    {
        // given
        await using var connection = await _OpenDatabaseAsync();
        await using var app = await _CreateAppAsync(connection, headlessDescriber);
        using var client = _CreateClient(app);

        // when
        var (status, body) = await _SignUpAsync(client, "sara", "sara@example.com", "weak");

        // then
        status.Should().Be(HttpStatusCode.UnprocessableEntity, body.ToJsonString());
        var errors = body["errors"]!.AsObject();
        errors.Select(x => x.Key).Should().Equal("password");
        errors["password"]!.AsArray().Should().HaveCount(4, "too short, and no symbol, digit, or uppercase letter");
        body["error"].Should().BeNull();
    }

    [Theory]
    [InlineData(true, "user:duplicate_username")]
    [InlineData(false, nameof(IdentityErrorDescriber.DuplicateUserName))]
    public async Task should_answer_409_with_the_same_first_error_when_the_name_and_the_email_are_taken(
        bool headlessDescriber,
        string expectedCode
    )
    {
        // given
        await using var connection = await _OpenDatabaseAsync();
        await using var app = await _CreateAppAsync(connection, headlessDescriber);
        using var client = _CreateClient(app);
        var (created, _) = await _SignUpAsync(client, "sara", "sara@example.com", _StrongPassword);
        created.Should().Be(HttpStatusCode.NoContent);

        // when
        var (firstStatus, first) = await _SignUpAsync(client, "sara", "sara@example.com", _StrongPassword);
        var (secondStatus, second) = await _SignUpAsync(client, "sara", "sara@example.com", _StrongPassword);

        // then
        firstStatus.Should().Be(HttpStatusCode.Conflict, first.ToJsonString());
        secondStatus.Should().Be(HttpStatusCode.Conflict);
        ((string?)first["error"]!["code"]).Should().Be(expectedCode);
        first["errors"].Should().BeNull();
        JsonNode.DeepEquals(first["error"], second["error"]).Should().BeTrue("the same request gets the same answer");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_answer_422_under_each_field_when_the_name_and_the_email_are_malformed(
        bool headlessDescriber
    )
    {
        // given
        await using var connection = await _OpenDatabaseAsync();
        await using var app = await _CreateAppAsync(connection, headlessDescriber);
        using var client = _CreateClient(app);

        // when
        var (status, body) = await _SignUpAsync(client, "sa ra", "not-an-email", _StrongPassword);

        // then
        status.Should().Be(HttpStatusCode.UnprocessableEntity, body.ToJsonString());
        body["errors"]!.AsObject().Select(x => x.Key).Should().Equal("userName", "email");
    }

    [Fact]
    public async Task should_answer_in_arabic_with_the_same_codes_when_the_request_asks_for_arabic()
    {
        // given
        await using var connection = await _OpenDatabaseAsync();
        await using var app = await _CreateAppAsync(connection, headlessDescriber: true);
        using var english = _CreateClient(app);
        using var arabic = _CreateClient(app);
        arabic.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ar");
        await _SignUpAsync(english, "sara", "sara@example.com", _StrongPassword);

        // when
        var (_, conflict) = await _SignUpAsync(english, "sara", "sara@example.com", _StrongPassword);
        var (_, arabicConflict) = await _SignUpAsync(arabic, "sara", "sara@example.com", _StrongPassword);
        var (_, arabicWeak) = await _SignUpAsync(arabic, "omar", "omar@example.com", "weak");

        // then
        ((string?)arabicConflict["error"]!["code"]).Should().Be((string?)conflict["error"]!["code"]);
        ((string?)arabicConflict["error"]!["message"]).Should().MatchRegex(@"\p{IsArabic}");
        ((string?)arabicConflict["detail"]).Should().Be((string?)arabicConflict["error"]!["message"]);
        arabicWeak["errors"]!["password"]!
            .AsArray()
            .Should()
            .AllSatisfy(error => ((string?)error!["message"]).Should().MatchRegex(@"\p{IsArabic}"));
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> _SignUpAsync(
        HttpClient client,
        string userName,
        string email,
        string password
    )
    {
        using var response = await client.PostAsJsonAsync("/users", new SignUp(userName, email, password), AbortToken);
        var raw = await response.Content.ReadAsStringAsync(AbortToken);

        return (response.StatusCode, raw.Length == 0 ? new JsonObject() : JsonNode.Parse(raw)!);
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    // An in-memory SQLite database lives as long as its connection, so the test owns it.
    private static async Task<SqliteConnection> _OpenDatabaseAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static async Task<WebApplication> _CreateAppAsync(SqliteConnection connection, bool headlessDescriber)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddDbContext<IdentityDbContext<IdentityUser>>(options => options.UseSqlite(connection));
        var identity = builder
            .Services.AddIdentityCore<IdentityUser>(options => options.User.RequireUniqueEmail = true)
            .AddEntityFrameworkStores<IdentityDbContext<IdentityUser>>();

        if (headlessDescriber)
        {
            identity.AddErrorDescriber<HeadlessIdentityErrorDescriber>();
        }

        var app = builder.Build();
        app.UseRequestLocalization(options =>
            options.AddSupportedCultures("en", "ar").AddSupportedUICultures("en", "ar")
        );
        app.MapPost("/users", async (SignUp request, UserManager<IdentityUser> users) =>
        {
            var user = new IdentityUser { UserName = request.UserName, Email = request.Email };
            var result = await users.CreateAsync(user, request.Password);

            return result.ToResult().ToHttpResult();
        });

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext<IdentityUser>>();
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        await app.StartAsync(AbortToken);

        return app;
    }

    internal sealed record SignUp(string UserName, string Email, string Password);
}
