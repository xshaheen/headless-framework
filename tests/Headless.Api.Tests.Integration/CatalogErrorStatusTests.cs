// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json.Nodes;
using Headless;
using Headless.Api;
using Headless.Api.Identity;
using Headless.Context;
using Headless.Payments.Paymob;
using Headless.Payments.Paymob.CashIn;
using Headless.Primitives;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>
/// The answer a client gets for a framework catalog's error, however the error reaches the API: thrown by a lookup,
/// carried by a module's own exception, or held by a module's own result type.
/// </summary>
public sealed class CatalogErrorStatusTests : TestBase
{
    private const string _MissingUserId = "user-nobody-has";

    [Theory]
    [InlineData("/catalog-errors/minimal")]
    [InlineData("/catalog-errors/mvc")]
    public async Task should_answer_404_with_the_code_and_arabic_message_and_never_the_key_when_a_lookup_finds_nothing(
        string prefix
    )
    {
        // given
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var app = await _CreateAppAsync(connection);

        // when
        var (status, body) = await _GetAsync(app, $"{prefix}/users/{_MissingUserId}", "ar");

        // then
        status.Should().Be(HttpStatusCode.NotFound, body.ToJsonString());
        ((string?)body["title"]).Should().Be("entity-not-found");
        ((string?)body["error"]!["code"]).Should().Be(IdentityErrors.Codes.Auth.LoginNotFound);
        ((string?)body["error"]!["message"]).Should().Be("حساب تسجيل الدخول غير مرتبط بأي مستخدم.");
        ((string?)body["detail"]).Should().Be((string?)body["error"]!["message"]);
        body["error"]!["params"].Should().BeNull();

        // The path of the request names the key; nothing the server adds may repeat it.
        body.AsObject().Remove("instance");
        body.ToJsonString().Should().NotContain(_MissingUserId);
    }

    [Theory]
    [InlineData("minimal", "upload", 400, "g:tabular_unsupported_format")]
    [InlineData("mvc", "upload", 400, "g:tabular_unsupported_format")]
    [InlineData("minimal", "payment", 409, "cash_in:outcome_unknown")]
    [InlineData("mvc", "payment", 409, "cash_in:outcome_unknown")]
    public async Task should_answer_the_status_of_the_kind_when_a_module_carries_the_error(
        string stack,
        string carrier,
        int expectedStatus,
        string expectedCode
    )
    {
        // given
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var app = await _CreateAppAsync(connection);

        // when
        var (status, body) = await _GetAsync(app, $"/catalog-errors/{stack}/{carrier}", "en");

        // then
        ((int)status).Should().Be(expectedStatus, body.ToJsonString());
        ((string?)body["error"]!["code"]).Should().Be(expectedCode);
        ((string?)body["detail"]).Should().Be((string?)body["error"]!["message"]);
    }

    private static async Task<(HttpStatusCode Status, JsonNode Body)> _GetAsync(
        WebApplication app,
        string path,
        string language
    )
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        using var response = await client.GetAsync(path, AbortToken);
        var raw = await response.Content.ReadAsStringAsync(AbortToken);

        return (response.StatusCode, JsonNode.Parse(raw)!);
    }

    private static async Task<WebApplication> _CreateAppAsync(SqliteConnection connection)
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
        builder.Services.AddControllers().AddApplicationPart(typeof(CatalogErrorsController).Assembly);

        var app = builder.Build();
        app.UseRequestLocalization(options =>
            options.AddSupportedCultures("en", "ar").AddSupportedUICultures("en", "ar")
        );
        app.UseExceptionHandler();
        app.MapControllers();

        var minimal = app.MapGroup("/catalog-errors/minimal");
        minimal.MapGet(
            "/users/{id}",
            (string id, IdentityDbContext<IdentityUser> db, CancellationToken cancellationToken) =>
                CatalogErrorsController.FindUserAsync(db, id, cancellationToken)
        );
        minimal.MapGet("/upload", string () => throw CatalogErrorsController.RefuseUpload());
        minimal.MapGet("/payment", () => CatalogErrorsController.StartPayment().ToHttpResult());

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext<IdentityUser>>();
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        await app.StartAsync(AbortToken);

        return app;
    }
}

[ApiController]
[Route("catalog-errors/mvc")]
public sealed class CatalogErrorsController(IProblemDetailsCreator creator) : ControllerBase
{
    [HttpGet("users/{id}")]
    public async Task<string?> GetUserAsync(
        string id,
        [FromServices] IdentityDbContext<IdentityUser> db,
        CancellationToken cancellationToken
    )
    {
        return await FindUserAsync(db, id, cancellationToken);
    }

    [HttpGet("upload")]
    public string Upload() => throw RefuseUpload();

    [HttpGet("payment")]
    public ApiActionResult Payment() => StartPayment().ToActionResult(this, creator);

    internal static async Task<string?> FindUserAsync(
        IdentityDbContext<IdentityUser> db,
        string id,
        CancellationToken cancellationToken
    )
    {
        var user = await db
            .Users.Where(user => user.Id == id)
            .FirstOrNotFoundAsync(IdentityErrors.Auth.LoginNotFound(), cancellationToken);

        return user.UserName;
    }

    internal static TabularException RefuseUpload() => new(TabularErrors.TabularUnsupportedFormat("doc"));

    internal static Result StartPayment()
    {
        var payment = CashInResult.Unknown<string>(PaymobErrors.CashIn.OutcomeUnknown(), orderId: "42");

        return payment.Error is { } error ? error : Result.Success;
    }
}
